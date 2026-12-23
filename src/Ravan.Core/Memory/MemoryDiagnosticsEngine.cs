using System.Globalization;
using Ravan.Core.Models;

namespace Ravan.Core.Memory;

public enum MemoryPressureState
{
    HealthyHeadroom = 0,
    LargeAppFootprintNoSystemPressure = 1,
    SustainedPhysicalMemoryPressure = 2,
    SustainedCommitPressure = 3,
    CombinedPhysicalAndCommitPressure = 4
}

public enum ProcessMemoryTrendClassification
{
    InsufficientHistory = 0,
    StableOrFluctuating = 1,
    ShortUpwardTrendInsufficientForLeak = 2,
    CandidateForInvestigationSustainedGrowth = 3
}

public sealed record ProcessMemoryTrendReport(
    ProcessIdentity Identity,
    string ProcessName,
    int SampleCount,
    TimeSpan ObservedSpan,
    long InitialPrivateBytes,
    long LatestPrivateBytes,
    long NetPrivateDeltaBytes,
    double PositiveIntervalRatio,
    ProcessMemoryTrendClassification Classification,
    string Explanation);

public sealed record MemoryDiagnosisResult(
    DateTimeOffset EvaluatedAtUtc,
    int WindowSampleCount,
    TimeSpan WindowDuration,
    MemoryPressureState State,
    string Headline,
    string Explanation,
    IReadOnlyList<string> TriggeringSignals,
    ProcessSample? LargestFootprintProcess);

public sealed record MemorySnapshotPoint(
    DateTimeOffset CapturedAtUtc,
    string Label,
    SystemMemorySnapshot SystemMemory,
    IReadOnlyList<ProcessSample> Processes);

public sealed record ProcessSnapshotDeltaRow(
    int Pid,
    string ProcessName,
    long? BeforePrivateBytes,
    long? AfterPrivateBytes,
    long? PrivateBytesDelta,
    long? BeforeWorkingSetBytes,
    long? AfterWorkingSetBytes,
    long? WorkingSetDelta,
    string StatusNote);

public sealed record MemorySnapshotComparison(
    MemorySnapshotPoint Baseline,
    MemorySnapshotPoint Current,
    TimeSpan Elapsed,
    long? AvailablePhysicalDeltaBytes,
    long? CommitChargeDeltaBytes,
    IReadOnlyList<ProcessSnapshotDeltaRow> ProcessDeltas);

/// <summary>
/// Distinguishes system-wide memory/commit pressure from an individual application's memory footprint,
/// tracks bounded per-process memory series, classifies sustained growth conservatively, and compares snapshots.
/// </summary>
public sealed class MemoryDiagnosticsEngine
{
    private const int SystemWindowCapacity = 60;
    private const int PerProcessHistoryCapacity = 120;
    private const long LowAvailablePhysicalThresholdBytes = 1536L * 1024 * 1024; // 1.5 GB
    private const double LowAvailablePhysicalRatioThreshold = 0.12;
    private const double HighCommitRatioThreshold = 0.85;
    private const long NotableSingleAppPrivateBytes = 600L * 1024 * 1024; // 600 MB

    private readonly record struct ProcessMemoryPoint(DateTimeOffset TimestampUtc, long PrivateBytes, long WorkingSetBytes);

    private readonly BoundedRingBuffer<SystemTelemetrySnapshot> _recentSnapshots = new(SystemWindowCapacity);
    private readonly Dictionary<ProcessIdentity, BoundedRingBuffer<ProcessMemoryPoint>> _processSeries = new();
    private readonly object _gate = new();

    private MemorySnapshotPoint? _savedBaselineSnapshot;

    public MemorySnapshotPoint? SavedBaselineSnapshot
    {
        get
        {
            lock (_gate)
            {
                return _savedBaselineSnapshot;
            }
        }
    }

    public void RecordTelemetryTick(SystemTelemetrySnapshot snapshot)
    {
        lock (_gate)
        {
            _recentSnapshots.Add(snapshot);

            var aliveIds = new HashSet<ProcessIdentity>();
            foreach (var proc in snapshot.Processes)
            {
                if (proc.Identity is not { IsValid: true } id ||
                    !proc.PrivateBytes.HasValue ||
                    !proc.WorkingSetBytes.HasValue)
                {
                    continue;
                }

                aliveIds.Add(id);
                if (!_processSeries.TryGetValue(id, out var series))
                {
                    series = new BoundedRingBuffer<ProcessMemoryPoint>(PerProcessHistoryCapacity);
                    _processSeries[id] = series;
                }

                series.Add(new ProcessMemoryPoint(
                    snapshot.TimestampUtc,
                    proc.PrivateBytes.Value,
                    proc.WorkingSetBytes.Value));
            }

            // Prune exited process histories to keep memory strictly bounded
            if (_processSeries.Count > aliveIds.Count + 32)
            {
                var toRemove = _processSeries.Keys.Where(k => !aliveIds.Contains(k)).ToList();
                foreach (var dead in toRemove)
                {
                    _processSeries.Remove(dead);
                }
            }
        }
    }

    public MemoryDiagnosisResult EvaluateCurrentWindow(
        long? customLowAvailBytes = null,
        double? customHighCommitRatio = null)
    {
        IReadOnlyList<SystemTelemetrySnapshot> window;
        lock (_gate)
        {
            window = _recentSnapshots.ToArray();
        }

        if (window.Count == 0)
        {
            return new MemoryDiagnosisResult(
                DateTimeOffset.UtcNow,
                0,
                TimeSpan.Zero,
                MemoryPressureState.HealthyHeadroom,
                "Waiting for memory observation window.",
                "Collect at least a few seconds of samples to evaluate sustained system memory signals.",
                Array.Empty<string>(),
                null);
        }

        var latest = window[^1];
        var span = latest.TimestampUtc - window[0].TimestampUtc;
        var lowBytesLimit = customLowAvailBytes ?? LowAvailablePhysicalThresholdBytes;
        var highCommitLimit = customHighCommitRatio ?? HighCommitRatioThreshold;

        var lowPhysCount = 0;
        var validPhysCount = 0;
        var highCommitCount = 0;
        var validCommitCount = 0;

        foreach (var s in window)
        {
            if (s.Memory.AvailablePhysicalBytes.HasValue && s.Memory.TotalPhysicalBytes is > 0)
            {
                validPhysCount++;
                var avail = s.Memory.AvailablePhysicalBytes.Value;
                var ratio = (double)avail / s.Memory.TotalPhysicalBytes.Value;
                if (avail < lowBytesLimit || ratio < LowAvailablePhysicalRatioThreshold)
                {
                    lowPhysCount++;
                }
            }

            if (s.Memory.CommitTotalBytes.HasValue && s.Memory.CommitLimitBytes is > 0)
            {
                validCommitCount++;
                var cRatio = (double)s.Memory.CommitTotalBytes.Value / s.Memory.CommitLimitBytes.Value;
                if (cRatio >= highCommitLimit)
                {
                    highCommitCount++;
                }
            }
        }

        var sustainedLowPhys = validPhysCount >= 3 && ((double)lowPhysCount / validPhysCount) >= 0.75;
        var sustainedHighCommit = validCommitCount >= 3 && ((double)highCommitCount / validCommitCount) >= 0.75;

        var largestApp = latest.Processes
            .Where(p => !p.IsProtectedOrCritical && p.Pid != Environment.ProcessId && p.PrivateBytes.HasValue)
            .OrderByDescending(p => p.PrivateBytes!.Value)
            .FirstOrDefault();

        var signals = new List<string>();
        var availDisplay = FormattingHelpers.FormatBytesOrUnavailable(latest.Memory.AvailablePhysicalBytes);
        var totalDisplay = FormattingHelpers.FormatBytesOrUnavailable(latest.Memory.TotalPhysicalBytes);
        var commitDisplay = FormattingHelpers.FormatBytesOrUnavailable(latest.Memory.CommitTotalBytes);
        var limitDisplay = FormattingHelpers.FormatBytesOrUnavailable(latest.Memory.CommitLimitBytes);
        var commitPct = latest.Memory.CommitPercent ?? 0.0;

        signals.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"Available Physical RAM: {availDisplay} of {totalDisplay} ({lowPhysCount}/{Math.Max(1, validPhysCount)} window samples below threshold)"));
        signals.Add(string.Create(
            CultureInfo.InvariantCulture,
            $"System Commit Charge: {commitDisplay} of {limitDisplay} ({commitPct:F1}%; {highCommitCount}/{Math.Max(1, validCommitCount)} samples >= {highCommitLimit * 100:F0}%)"));

        if (largestApp is not null)
        {
            signals.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"Largest user-app footprint: {largestApp.ProcessName} (PID {largestApp.Pid}) — Private Bytes {largestApp.PrivateBytesDisplay}, Working Set {largestApp.WorkingSetDisplay}"));
        }

        if (sustainedLowPhys && sustainedHighCommit)
        {
            return new MemoryDiagnosisResult(
                latest.TimestampUtc,
                window.Count,
                span,
                MemoryPressureState.CombinedPhysicalAndCommitPressure,
                "Sustained system RAM and commit charge pressure.",
                $"Both physical RAM headroom ({availDisplay} free) and system commit capacity ({commitPct:F1}% of {limitDisplay}) remained constrained across the observation window. Closing an unused high-commit application gracefully can prevent paging stalls and out-of-memory failures.",
                signals,
                largestApp);
        }

        if (sustainedLowPhys)
        {
            return new MemoryDiagnosisResult(
                latest.TimestampUtc,
                window.Count,
                span,
                MemoryPressureState.SustainedPhysicalMemoryPressure,
                "Sustained low available physical memory.",
                $"Available physical RAM stayed low ({availDisplay} free of {totalDisplay}) across the observation window, increasing hard page-fault risk when switching apps. System commit is {commitDisplay} / {limitDisplay}.",
                signals,
                largestApp);
        }

        if (sustainedHighCommit)
        {
            return new MemoryDiagnosisResult(
                latest.TimestampUtc,
                window.Count,
                span,
                MemoryPressureState.SustainedCommitPressure,
                "Sustained high system commit charge.",
                $"System commit charge reached {commitDisplay} of {limitDisplay} ({commitPct:F1}%), approaching the virtual memory commit ceiling even though {availDisplay} physical RAM is available.",
                signals,
                largestApp);
        }

        if (largestApp?.PrivateBytes >= NotableSingleAppPrivateBytes)
        {
            return new MemoryDiagnosisResult(
                latest.TimestampUtc,
                window.Count,
                span,
                MemoryPressureState.LargeAppFootprintNoSystemPressure,
                $"Healthy system memory headroom ({largestApp.ProcessName} has a large footprint, not causing pressure).",
                $"'{largestApp.ProcessName}' (PID {largestApp.Pid}) holds {largestApp.PrivateBytesDisplay} private bytes ({largestApp.WorkingSetDisplay} working set), but the system still has {availDisplay} available physical RAM and comfortable commit headroom ({commitPct:F1}%). Unused RAM is not wasted; you only need to close it if you are finished using it.",
                signals,
                largestApp);
        }

        return new MemoryDiagnosisResult(
            latest.TimestampUtc,
            window.Count,
            span,
            MemoryPressureState.HealthyHeadroom,
            "Healthy system memory and commit headroom.",
            $"Available physical RAM ({availDisplay} of {totalDisplay}) and system commit ({commitDisplay} of {limitDisplay}) are well within safe operating margins.",
            signals,
            largestApp);
    }

    /// <summary>
    /// Evaluates per-process memory trend conservatively: a short upward trend is never called a memory leak.
    /// Requires sustained multi-window observation and persistent monotonic growth before flagging as an investigation candidate.
    /// </summary>
    public ProcessMemoryTrendReport EvaluateProcessTrend(
        ProcessIdentity identity,
        string processName,
        TimeSpan? minimumInvestigationSpan = null,
        long minimumInvestigationDeltaBytes = 48L * 1024 * 1024)
    {
        var minSpan = minimumInvestigationSpan ?? TimeSpan.FromSeconds(60);
        IReadOnlyList<ProcessMemoryPoint> points;
        lock (_gate)
        {
            points = _processSeries.TryGetValue(identity, out var buf)
                ? buf.ToArray()
                : Array.Empty<ProcessMemoryPoint>();
        }

        if (points.Count < 4)
        {
            var latest = points.Count > 0 ? points[^1].PrivateBytes : 0L;
            return new ProcessMemoryTrendReport(
                identity,
                processName,
                points.Count,
                points.Count >= 2 ? points[^1].TimestampUtc - points[0].TimestampUtc : TimeSpan.Zero,
                latest,
                latest,
                0,
                0,
                ProcessMemoryTrendClassification.InsufficientHistory,
                "Fewer than 4 samples collected for this process instance; keep observing to establish a trend.");
        }

        var first = points[0];
        var last = points[^1];
        var span = last.TimestampUtc - first.TimestampUtc;
        var netDelta = last.PrivateBytes - first.PrivateBytes;

        var nonZeroIntervals = 0;
        var growingIntervals = 0;
        for (var i = 1; i < points.Count; i++)
        {
            var step = points[i].PrivateBytes - points[i - 1].PrivateBytes;
            if (Math.Abs(step) >= 64 * 1024) // ignore <64 KB allocator noise
            {
                nonZeroIntervals++;
                if (step > 0)
                {
                    growingIntervals++;
                }
            }
        }

        var positiveRatio = nonZeroIntervals > 0 ? (double)growingIntervals / nonZeroIntervals : 0.0;

        if (netDelta >= minimumInvestigationDeltaBytes &&
            points.Count >= 10 &&
            span >= minSpan &&
            positiveRatio >= 0.75)
        {
            return new ProcessMemoryTrendReport(
                identity,
                processName,
                points.Count,
                span,
                first.PrivateBytes,
                last.PrivateBytes,
                netDelta,
                positiveRatio,
                ProcessMemoryTrendClassification.CandidateForInvestigationSustainedGrowth,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Candidate for investigation: Private Bytes grew persistently by {FormattingHelpers.FormatSignedBytesDelta(netDelta)} over {span.TotalSeconds:F0}s ({positiveRatio * 100:F0}% upward intervals) without plateauing. Inspect workload state or compare snapshots before concluding a leak."));
        }

        if (netDelta > 8L * 1024 * 1024 && positiveRatio >= 0.60)
        {
            return new ProcessMemoryTrendReport(
                identity,
                processName,
                points.Count,
                span,
                first.PrivateBytes,
                last.PrivateBytes,
                netDelta,
                positiveRatio,
                ProcessMemoryTrendClassification.ShortUpwardTrendInsufficientForLeak,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Short upward trend ({FormattingHelpers.FormatSignedBytesDelta(netDelta)} over {span.TotalSeconds:F0}s): insufficient evidence of a memory leak. Applications routinely expand caches, JIT heaps, and working buffers during active use."));
        }

        return new ProcessMemoryTrendReport(
            identity,
            processName,
            points.Count,
            span,
            first.PrivateBytes,
            last.PrivateBytes,
            netDelta,
            positiveRatio,
            ProcessMemoryTrendClassification.StableOrFluctuating,
            string.Create(
                CultureInfo.InvariantCulture,
                $"Stable / normal fluctuation ({FormattingHelpers.FormatSignedBytesDelta(netDelta)} net change over {span.TotalSeconds:F0}s)."));
    }

    public MemorySnapshotPoint CaptureBaselineSnapshot(SystemTelemetrySnapshot current, string label = "Baseline Snapshot")
    {
        var point = new MemorySnapshotPoint(
            current.TimestampUtc,
            label,
            current.Memory,
            current.Processes);

        lock (_gate)
        {
            _savedBaselineSnapshot = point;
        }

        return point;
    }

    public static MemorySnapshotComparison CompareSnapshots(MemorySnapshotPoint baseline, SystemTelemetrySnapshot current)
    {
        var currentPoint = new MemorySnapshotPoint(current.TimestampUtc, "Current", current.Memory, current.Processes);
        var elapsed = current.TimestampUtc - baseline.CapturedAtUtc;

        long? availDelta = baseline.SystemMemory.AvailablePhysicalBytes.HasValue && current.Memory.AvailablePhysicalBytes.HasValue
            ? current.Memory.AvailablePhysicalBytes.Value - baseline.SystemMemory.AvailablePhysicalBytes.Value
            : null;

        long? commitDelta = baseline.SystemMemory.CommitTotalBytes.HasValue && current.Memory.CommitTotalBytes.HasValue
            ? current.Memory.CommitTotalBytes.Value - baseline.SystemMemory.CommitTotalBytes.Value
            : null;

        var baseMap = baseline.Processes
            .Where(p => p.Identity is { IsValid: true })
            .ToDictionary(p => p.Identity!.Value);

        var currMap = current.Processes
            .Where(p => p.Identity is { IsValid: true })
            .ToDictionary(p => p.Identity!.Value);

        var allKeys = baseMap.Keys.Union(currMap.Keys).ToList();
        var rows = new List<ProcessSnapshotDeltaRow>(allKeys.Count);

        foreach (var id in allKeys)
        {
            var hasBase = baseMap.TryGetValue(id, out var b);
            var hasCurr = currMap.TryGetValue(id, out var c);

            if (hasBase && hasCurr)
            {
                long? privDelta = b!.PrivateBytes.HasValue && c!.PrivateBytes.HasValue
                    ? c.PrivateBytes.Value - b.PrivateBytes.Value
                    : null;
                long? wsDelta = b.WorkingSetBytes.HasValue && c!.WorkingSetBytes.HasValue
                    ? c.WorkingSetBytes.Value - b.WorkingSetBytes.Value
                    : null;

                rows.Add(new ProcessSnapshotDeltaRow(
                    id.Pid,
                    c!.ProcessName,
                    b.PrivateBytes,
                    c.PrivateBytes,
                    privDelta,
                    b.WorkingSetBytes,
                    c.WorkingSetBytes,
                    wsDelta,
                    "Running"));
            }
            else if (hasCurr)
            {
                rows.Add(new ProcessSnapshotDeltaRow(
                    id.Pid,
                    c!.ProcessName,
                    null,
                    c.PrivateBytes,
                    c.PrivateBytes,
                    null,
                    c.WorkingSetBytes,
                    c.WorkingSetBytes,
                    "Started since baseline"));
            }
            else if (hasBase)
            {
                rows.Add(new ProcessSnapshotDeltaRow(
                    id.Pid,
                    b!.ProcessName,
                    b.PrivateBytes,
                    0,
                    b.PrivateBytes.HasValue ? -b.PrivateBytes.Value : null,
                    b.WorkingSetBytes,
                    0,
                    b.WorkingSetBytes.HasValue ? -b.WorkingSetBytes.Value : null,
                    "Exited since baseline"));
            }
        }

        rows.Sort(static (a, b) =>
            Math.Abs(b.PrivateBytesDelta ?? 0L).CompareTo(Math.Abs(a.PrivateBytesDelta ?? 0L)));

        return new MemorySnapshotComparison(
            baseline,
            currentPoint,
            elapsed,
            availDelta,
            commitDelta,
            rows.Take(60).ToList());
    }
}
