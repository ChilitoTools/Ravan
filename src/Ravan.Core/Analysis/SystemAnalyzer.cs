using System.Globalization;
using Ravan.Core.Models;
using Ravan.Core.Sampling;

namespace Ravan.Core.Analysis;

public enum AnalysisSeverity
{
    Calm = 0,
    SingleConsumerWithoutSystemContention = 1,
    SustainedCpuContention = 2,
    SustainedMemoryPressure = 3,
    CombinedCpuAndMemoryPressure = 4,
    InsufficientData = 5
}

public sealed record ProcessAnalysisSummary(
    int Pid,
    long? CreationTimeFileTime,
    string ProcessName,
    string? ExecutablePath,
    double AverageCpuPercent,
    double PeakCpuPercent,
    long? LatestWorkingSetBytes,
    long? LatestPrivateBytes,
    long? PrivateBytesDelta,
    bool WasEverForeground,
    bool IsEligibleForUserAction,
    PriorityLevel LatestPriority,
    int SampleCount);

public sealed record AnalysisReport(
    DateTimeOffset StartedAtUtc,
    DateTimeOffset CompletedAtUtc,
    TimeSpan ActualDuration,
    int SampleCount,
    int LogicalProcessorCount,
    AnalysisSeverity Severity,
    double AverageSystemCpuPercent,
    double PeakSystemCpuPercent,
    long? AverageAvailablePhysicalBytes,
    long? TotalPhysicalBytes,
    long? LatestCommitTotalBytes,
    long? LatestCommitLimitBytes,
    string Headline,
    string PlainLanguageSummary,
    string EvidenceDetails,
    ProcessAnalysisSummary? PrimaryCpuConsumer,
    ProcessAnalysisSummary? PrimaryMemoryConsumer,
    IReadOnlyList<ProcessAnalysisSummary> TopConsumers);

/// <summary>
/// Runs a cancellable multi-sample diagnostic session and produces plain-language findings
/// strictly backed by sustained measurements.
/// </summary>
public sealed class SystemAnalyzer
{
    private const double SystemCpuContentionThreshold = 65.0;
    private const double ProcessSustainedCpuThreshold = 15.0;
    private const double LowAvailableMemoryRatio = 0.12;
    private const long LowAvailableMemoryAbsoluteBytes = 1536L * 1024 * 1024; // 1.5 GB
    private const double HighCommitRatio = 0.85;

    private sealed class ProcessAccumulator
    {
        public int Pid { get; init; }
        public long? CreationTimeFileTime { get; init; }
        public string ProcessName { get; set; } = "";
        public string? ExecutablePath { get; set; }
        public double CpuSum { get; set; }
        public double CpuPeak { get; set; }
        public int CpuSampleCount { get; set; }
        public long? FirstPrivateBytes { get; set; }
        public long? LatestPrivateBytes { get; set; }
        public long? LatestWorkingSetBytes { get; set; }
        public bool WasEverForeground { get; set; }
        public bool IsProtectedOrCritical { get; set; }
        public PriorityLevel LatestPriority { get; set; }
    }

    public async Task<AnalysisReport> RunSessionAsync(
        ITelemetryProvider provider,
        TimeSpan targetDuration,
        TimeSpan sampleInterval,
        IProgress<(TimeSpan Elapsed, TimeSpan Target, SystemTelemetrySnapshot Latest)>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(provider);
        if (targetDuration < TimeSpan.FromSeconds(3))
        {
            targetDuration = TimeSpan.FromSeconds(3);
        }

        var startedAt = DateTimeOffset.UtcNow;
        var snapshots = new List<SystemTelemetrySnapshot>();

        // Capture initial baseline snapshot so delta CPU counters warm up immediately
        var initial = await Task.Run(provider.CaptureSnapshot, cancellationToken).ConfigureAwait(false);
        snapshots.Add(initial);
        progress?.Report((TimeSpan.Zero, targetDuration, initial));

        using var timer = new PeriodicTimer(sampleInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            var snap = await Task.Run(provider.CaptureSnapshot, cancellationToken).ConfigureAwait(false);
            snapshots.Add(snap);

            var elapsed = DateTimeOffset.UtcNow - startedAt;
            progress?.Report((elapsed > targetDuration ? targetDuration : elapsed, targetDuration, snap));

            if (elapsed >= targetDuration)
            {
                break;
            }
        }

        return EvaluateSnapshots(snapshots, startedAt, DateTimeOffset.UtcNow);
    }

    public static AnalysisReport EvaluateSnapshots(
        IReadOnlyList<SystemTelemetrySnapshot> snapshots,
        DateTimeOffset startedAtUtc,
        DateTimeOffset completedAtUtc)
    {
        var duration = completedAtUtc - startedAtUtc;
        var logicalCores = snapshots.Count > 0 ? snapshots[0].LogicalProcessorCount : Environment.ProcessorCount;

        var validSystemCpus = snapshots
            .Where(s => s.SystemCpuPercent.HasValue)
            .Select(s => s.SystemCpuPercent!.Value)
            .ToList();

        if (snapshots.Count < 3 || validSystemCpus.Count < 2)
        {
            return new AnalysisReport(
                startedAtUtc,
                completedAtUtc,
                duration,
                snapshots.Count,
                logicalCores,
                AnalysisSeverity.InsufficientData,
                0,
                0,
                null,
                null,
                null,
                null,
                Headline: "Insufficient sampling data collected.",
                PlainLanguageSummary: "The analysis window had too few samples to verify sustained resource pressure. Run the analysis for at least 5–15 seconds. System was left unchanged.",
                EvidenceDetails: string.Create(CultureInfo.InvariantCulture, $"Collected {snapshots.Count} sample(s) over {duration.TotalSeconds:F1}s."),
                PrimaryCpuConsumer: null,
                PrimaryMemoryConsumer: null,
                TopConsumers: Array.Empty<ProcessAnalysisSummary>());
        }

        var avgSysCpu = validSystemCpus.Average();
        var peakSysCpu = validSystemCpus.Max();

        var availMemSamples = snapshots
            .Where(s => s.Memory.AvailablePhysicalBytes.HasValue)
            .Select(s => s.Memory.AvailablePhysicalBytes!.Value)
            .ToList();
        long? avgAvailPhys = availMemSamples.Count > 0 ? (long)availMemSamples.Average() : null;

        var latestMem = snapshots[^1].Memory;
        var selfPid = Environment.ProcessId;

        // Aggregate per-process across the window keyed by (PID, CreationTime)
        var accumulators = new Dictionary<(int Pid, long Creation), ProcessAccumulator>();
        foreach (var snap in snapshots)
        {
            foreach (var p in snap.Processes)
            {
                if (p.Pid == selfPid)
                {
                    continue;
                }

                var key = (p.Pid, p.CreationTimeFileTime ?? 0L);
                if (!accumulators.TryGetValue(key, out var acc))
                {
                    acc = new ProcessAccumulator
                    {
                        Pid = p.Pid,
                        CreationTimeFileTime = p.CreationTimeFileTime,
                        ProcessName = p.ProcessName,
                        ExecutablePath = p.ExecutablePath,
                        FirstPrivateBytes = p.PrivateBytes,
                        IsProtectedOrCritical = p.IsProtectedOrCritical,
                        LatestPriority = p.Priority
                    };
                    accumulators[key] = acc;
                }

                if (!string.IsNullOrWhiteSpace(p.ExecutablePath))
                {
                    acc.ExecutablePath = p.ExecutablePath;
                }

                if (p.CpuPercent.HasValue)
                {
                    acc.CpuSum += p.CpuPercent.Value;
                    if (p.CpuPercent.Value > acc.CpuPeak)
                    {
                        acc.CpuPeak = p.CpuPercent.Value;
                    }
                    acc.CpuSampleCount++;
                }

                if (p.PrivateBytes.HasValue)
                {
                    acc.FirstPrivateBytes ??= p.PrivateBytes;
                    acc.LatestPrivateBytes = p.PrivateBytes;
                }

                if (p.WorkingSetBytes.HasValue)
                {
                    acc.LatestWorkingSetBytes = p.WorkingSetBytes;
                }

                if (p.IsForeground)
                {
                    acc.WasEverForeground = true;
                }

                acc.IsProtectedOrCritical |= p.IsProtectedOrCritical;
                acc.LatestPriority = p.Priority;
            }
        }

        var summaries = accumulators.Values
            .Select(a => new ProcessAnalysisSummary(
                Pid: a.Pid,
                CreationTimeFileTime: a.CreationTimeFileTime,
                ProcessName: a.ProcessName,
                ExecutablePath: a.ExecutablePath,
                AverageCpuPercent: a.CpuSampleCount > 0 ? a.CpuSum / a.CpuSampleCount : 0.0,
                PeakCpuPercent: a.CpuPeak,
                LatestWorkingSetBytes: a.LatestWorkingSetBytes,
                LatestPrivateBytes: a.LatestPrivateBytes,
                PrivateBytesDelta: a.FirstPrivateBytes.HasValue && a.LatestPrivateBytes.HasValue
                    ? a.LatestPrivateBytes.Value - a.FirstPrivateBytes.Value
                    : null,
                WasEverForeground: a.WasEverForeground,
                IsEligibleForUserAction: !a.IsProtectedOrCritical && a.CreationTimeFileTime is > 0,
                LatestPriority: a.LatestPriority,
                SampleCount: a.CpuSampleCount))
            .OrderByDescending(s => s.AverageCpuPercent)
            .ThenByDescending(s => s.LatestPrivateBytes ?? s.LatestWorkingSetBytes ?? 0)
            .ToList();

        var topCpu = summaries.FirstOrDefault(s => s.SampleCount >= 2 && s.AverageCpuPercent >= 1.0);
        var topBackgroundCpu = summaries.FirstOrDefault(s =>
            s.SampleCount >= 2 &&
            !s.WasEverForeground &&
            s.AverageCpuPercent >= ProcessSustainedCpuThreshold);

        var topMem = summaries
            .OrderByDescending(s => s.LatestPrivateBytes ?? s.LatestWorkingSetBytes ?? 0)
            .FirstOrDefault();

        // Evaluate memory pressure signals
        var isLowPhysical = avgAvailPhys.HasValue && latestMem.TotalPhysicalBytes is > 0 &&
                            (avgAvailPhys.Value < LowAvailableMemoryAbsoluteBytes ||
                             (double)avgAvailPhys.Value / latestMem.TotalPhysicalBytes.Value < LowAvailableMemoryRatio);

        var isHighCommit = latestMem.CommitTotalBytes.HasValue && latestMem.CommitLimitBytes is > 0 &&
                           (double)latestMem.CommitTotalBytes.Value / latestMem.CommitLimitBytes.Value >= HighCommitRatio;

        var hasMemoryPressure = isLowPhysical || isHighCommit;
        var hasSystemCpuContention = avgSysCpu >= SystemCpuContentionThreshold ||
                                     (topBackgroundCpu is not null && avgSysCpu >= 40.0);
        var hasHeavySingleCpu = topCpu is not null && topCpu.AverageCpuPercent >= ProcessSustainedCpuThreshold;

        var secs = Math.Max(1.0, duration.TotalSeconds);
        var availStr = FormattingHelpers.FormatBytesOrUnavailable(avgAvailPhys);
        var commitStr = latestMem.CommitTotalBytes.HasValue && latestMem.CommitLimitBytes.HasValue
            ? $"{FormattingHelpers.FormatBytesOrUnavailable(latestMem.CommitTotalBytes)} / {FormattingHelpers.FormatBytesOrUnavailable(latestMem.CommitLimitBytes)}"
            : "Unavailable";

        string evidence = string.Create(
            CultureInfo.InvariantCulture,
            $"Window: {secs:F0}s ({snapshots.Count} samples) | Avg System CPU: {avgSysCpu:F1}% (Peak {peakSysCpu:F1}% across {logicalCores} logical processors) | Avg Available RAM: {availStr} | Commit Charge: {commitStr}");

        if (hasSystemCpuContention && hasMemoryPressure)
        {
            var consumer = topBackgroundCpu ?? topCpu;
            var consumerDesc = consumer is not null
                ? string.Create(CultureInfo.InvariantCulture, $"Top CPU consumer: {consumer.ProcessName} (PID {consumer.Pid}) at {consumer.AverageCpuPercent:F1}% avg CPU.")
                : "";
            return new AnalysisReport(
                startedAtUtc,
                completedAtUtc,
                duration,
                snapshots.Count,
                logicalCores,
                AnalysisSeverity.CombinedCpuAndMemoryPressure,
                avgSysCpu,
                peakSysCpu,
                avgAvailPhys,
                latestMem.TotalPhysicalBytes,
                latestMem.CommitTotalBytes,
                latestMem.CommitLimitBytes,
                Headline: "Sustained CPU contention and system memory pressure detected.",
                PlainLanguageSummary: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Over {secs:F0} seconds, total CPU averaged {avgSysCpu:F1}% while available physical memory averaged {availStr} (commit {commitStr}). {consumerDesc} Both processor scheduling and memory headroom are constrained."),
                EvidenceDetails: evidence,
                PrimaryCpuConsumer: consumer,
                PrimaryMemoryConsumer: topMem,
                TopConsumers: summaries.Take(8).ToList());
        }

        if (hasSystemCpuContention)
        {
            var target = topBackgroundCpu ?? topCpu;
            var summary = target is not null && !target.WasEverForeground
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"This background task ({target.ProcessName}, PID {target.Pid}) averaged {target.AverageCpuPercent:F1}% of total CPU over {secs:F0} seconds while overall CPU averaged {avgSysCpu:F1}%. Lowering its priority may help the active application respond faster while both are busy.")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"System CPU averaged {avgSysCpu:F1}% over {secs:F0} seconds. The primary consumer is {(target?.ProcessName ?? "spread across multiple processes")} ({(target?.AverageCpuPercent ?? 0):F1}% avg), which was active in the foreground.");

            return new AnalysisReport(
                startedAtUtc,
                completedAtUtc,
                duration,
                snapshots.Count,
                logicalCores,
                AnalysisSeverity.SustainedCpuContention,
                avgSysCpu,
                peakSysCpu,
                avgAvailPhys,
                latestMem.TotalPhysicalBytes,
                latestMem.CommitTotalBytes,
                latestMem.CommitLimitBytes,
                Headline: "Sustained CPU contention detected.",
                PlainLanguageSummary: summary,
                EvidenceDetails: evidence,
                PrimaryCpuConsumer: target,
                PrimaryMemoryConsumer: topMem,
                TopConsumers: summaries.Take(8).ToList());
        }

        if (hasMemoryPressure)
        {
            var memAppDesc = topMem is not null
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"Largest private memory footprint: {topMem.ProcessName} (PID {topMem.Pid}) using {FormattingHelpers.FormatBytesOrUnavailable(topMem.LatestPrivateBytes)} private bytes ({FormattingHelpers.FormatBytesOrUnavailable(topMem.LatestWorkingSetBytes)} working set).")
                : "";
            return new AnalysisReport(
                startedAtUtc,
                completedAtUtc,
                duration,
                snapshots.Count,
                logicalCores,
                AnalysisSeverity.SustainedMemoryPressure,
                avgSysCpu,
                peakSysCpu,
                avgAvailPhys,
                latestMem.TotalPhysicalBytes,
                latestMem.CommitTotalBytes,
                latestMem.CommitLimitBytes,
                Headline: "Sustained system memory pressure detected.",
                PlainLanguageSummary: string.Create(
                    CultureInfo.InvariantCulture,
                    $"Available physical memory averaged {availStr} over {secs:F0} seconds with system commit at {commitStr}. {memAppDesc} Closing unused heavy applications gracefully can reduce paging pressure."),
                EvidenceDetails: evidence,
                PrimaryCpuConsumer: topCpu,
                PrimaryMemoryConsumer: topMem,
                TopConsumers: summaries.Take(8).ToList());
        }

        if (hasHeavySingleCpu && topCpu is not null)
        {
            var role = topCpu.WasEverForeground ? "foreground application" : "background task";
            var summary = !topCpu.WasEverForeground
                ? string.Create(
                    CultureInfo.InvariantCulture,
                    $"This background task ({topCpu.ProcessName}, PID {topCpu.Pid}) averaged {topCpu.AverageCpuPercent:F1}% of total CPU over {secs:F0} seconds, while overall system CPU remained moderate ({avgSysCpu:F1}%) with spare logical cores free. It is consuming resources right now, and lowering its priority can prevent stutter if foreground load spikes.")
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"The {role} {topCpu.ProcessName} (PID {topCpu.Pid}) averaged {topCpu.AverageCpuPercent:F1}% of total CPU over {secs:F0} seconds, while overall CPU averaged {avgSysCpu:F1}% with plenty of spare capacity. No contention problem is occurring; the system was left unchanged.");

            return new AnalysisReport(
                startedAtUtc,
                completedAtUtc,
                duration,
                snapshots.Count,
                logicalCores,
                AnalysisSeverity.SingleConsumerWithoutSystemContention,
                avgSysCpu,
                peakSysCpu,
                avgAvailPhys,
                latestMem.TotalPhysicalBytes,
                latestMem.CommitTotalBytes,
                latestMem.CommitLimitBytes,
                Headline: $"Active CPU consumer identified ({topCpu.ProcessName}) without full-system saturation.",
                PlainLanguageSummary: summary,
                EvidenceDetails: evidence,
                PrimaryCpuConsumer: topCpu,
                PrimaryMemoryConsumer: topMem,
                TopConsumers: summaries.Take(8).ToList());
        }

        return new AnalysisReport(
            startedAtUtc,
            completedAtUtc,
            duration,
            snapshots.Count,
            logicalCores,
            AnalysisSeverity.Calm,
            avgSysCpu,
            peakSysCpu,
            avgAvailPhys,
            latestMem.TotalPhysicalBytes,
            latestMem.CommitTotalBytes,
            latestMem.CommitLimitBytes,
            Headline: "No sustained resource pressure detected.",
            PlainLanguageSummary: string.Create(
                CultureInfo.InvariantCulture,
                $"Over {secs:F0} seconds, total CPU averaged {avgSysCpu:F1}% and available physical memory averaged {availStr} (commit {commitStr}). No application is causing sustained contention. The system was left unchanged."),
            EvidenceDetails: evidence,
            PrimaryCpuConsumer: topCpu,
            PrimaryMemoryConsumer: topMem,
            TopConsumers: summaries.Take(8).ToList());
    }
}
