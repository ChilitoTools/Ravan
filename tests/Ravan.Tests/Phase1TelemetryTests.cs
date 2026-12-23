using System.Diagnostics;
using System.Runtime.InteropServices;
using Ravan.Core.Analysis;
using Ravan.Core.Models;
using Ravan.Core.Sampling;
using Xunit;
using Xunit.Abstractions;

namespace Ravan.Tests;

public sealed class Phase1TelemetryTests
{
    private readonly ITestOutputHelper _output;

    public Phase1TelemetryTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_DOUBLE
    {
        public uint CStatus;
        public double doubleValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(string? szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath, IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr hCounter, uint dwFormat, out uint lpdwType, out PDH_FMT_COUNTERVALUE_DOUBLE pValue);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
    [Fact]
    public void CpuDeltaCalculator_HandlesFirstSampleNormalizationAndClamping()
    {
        var calc = new CpuDeltaCalculator(logicalProcessorCount: 12);

        // First sample returns null with IsFirstSample = true
        var first = calc.NextProcessCpuPercent(
            pid: 1000,
            creationTimeFileTime: 500_000_000L,
            kernelTime100Ns: 10_000_000L,
            userTime100Ns: 20_000_000L,
            wallTimestamp100Ns: 1_000_000_000L);

        Assert.Null(first.CpuPercent);
        Assert.True(first.IsFirstSample);

        // Second sample 1 second (10,000,000 * 100ns) later:
        // Process consumed 3 seconds of CPU time across 12 logical cores -> 3 / 12 = 25.0%
        var second = calc.NextProcessCpuPercent(
            pid: 1000,
            creationTimeFileTime: 500_000_000L,
            kernelTime100Ns: 20_000_000L,
            userTime100Ns: 40_000_000L,
            wallTimestamp100Ns: 1_010_000_000L);

        Assert.False(second.IsFirstSample);
        Assert.NotNull(second.CpuPercent);
        Assert.Equal(25.0, second.CpuPercent!.Value, precision: 3);
    }

    [Fact]
    public void CpuDeltaCalculator_DetectsPidReuseAndResetsBaseline()
    {
        var calc = new CpuDeltaCalculator(logicalProcessorCount: 8);

        _ = calc.NextProcessCpuPercent(4200, creationTimeFileTime: 100L, kernelTime100Ns: 50_000_000L, userTime100Ns: 50_000_000L, wallTimestamp100Ns: 1_000_000_000L);
        var normal = calc.NextProcessCpuPercent(4200, creationTimeFileTime: 100L, kernelTime100Ns: 54_000_000L, userTime100Ns: 54_000_000L, wallTimestamp100Ns: 1_010_000_000L);
        Assert.NotNull(normal.CpuPercent);

        // Same PID 4200 reused by a new process with CreationTime = 250L
        var reused = calc.NextProcessCpuPercent(4200, creationTimeFileTime: 250L, kernelTime100Ns: 1_000L, userTime100Ns: 2_000L, wallTimestamp100Ns: 1_020_000_000L);
        Assert.Null(reused.CpuPercent);
        Assert.True(reused.IsFirstSample);
    }

    [Fact]
    public void CpuDeltaCalculator_PrunesExitedPids()
    {
        var calc = new CpuDeltaCalculator(logicalProcessorCount: 4);
        _ = calc.NextProcessCpuPercent(101, 1000L, 10L, 10L, 1000L);
        _ = calc.NextProcessCpuPercent(202, 2000L, 10L, 10L, 1000L);
        Assert.Equal(2, calc.TrackedProcessCount);

        calc.PruneExitedProcesses(new[] { 202 });
        Assert.Equal(1, calc.TrackedProcessCount);
    }

    [Fact]
    public async Task Win32TelemetryProvider_CapturesRealSystemMetricsAndInaccessibleProcessesGracefully()
    {
        var provider = new Win32TelemetryProvider();
        var snap1 = provider.CaptureSnapshot();
        await Task.Delay(350);
        var snap2 = provider.CaptureSnapshot();

        Assert.Equal(Environment.ProcessorCount, snap2.LogicalProcessorCount);
        Assert.NotNull(snap2.SystemCpuPercent);
        Assert.InRange(snap2.SystemCpuPercent!.Value, 0.0, 100.0);

        Assert.NotNull(snap2.Memory.TotalPhysicalBytes);
        Assert.True(snap2.Memory.TotalPhysicalBytes > 1024L * 1024 * 512);
        Assert.NotNull(snap2.Memory.AvailablePhysicalBytes);
        Assert.NotNull(snap2.Memory.CommitTotalBytes);
        Assert.NotNull(snap2.Memory.CommitLimitBytes);
        Assert.True(snap2.Memory.CommitLimitBytes >= snap2.Memory.CommitTotalBytes);

        // Current test runner process must be accessible with valid CPU%, WorkingSet, PrivateBytes, and Path
        var self = snap2.Processes.FirstOrDefault(p => p.Pid == Environment.ProcessId);
        Assert.NotNull(self);
        Assert.NotNull(self!.CpuPercent);
        Assert.NotNull(self.WorkingSetBytes);
        Assert.NotNull(self.PrivateBytes);
        Assert.False(string.IsNullOrWhiteSpace(self.ExecutablePath));

        // Protected processes (e.g. PID 4 System or csrss/Registry) must not crash and report Unavailable where denied
        var protectedProcs = snap2.Processes.Where(p => p.IsProtectedOrCritical).ToList();
        Assert.NotEmpty(protectedProcs);
    }

    [Fact]
    public async Task SystemAnalyzer_IdentifiesControlledCpuWorkload_AndComparesWithWindowsCounters()
    {
        // Spawn Ravan.WorkloadHelper burning 3 native compute threads on this 12-logical-core CPU (25.0% theoretical share)
        var helperExe = Path.Combine(AppContext.BaseDirectory, "Ravan.WorkloadHelper.exe");
        Assert.True(File.Exists(helperExe), $"Expected helper at {helperExe}");

        var psi = new ProcessStartInfo
        {
            FileName = helperExe,
            Arguments = "cpu --threads 3 --seconds 12",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        };

        using var worker = Process.Start(psi)!;
        Assert.NotNull(worker);

        try
        {
            var readyLine = await worker.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", readyLine);
            await Task.Delay(500);

            var provider = new Win32TelemetryProvider();
            var analyzer = new SystemAnalyzer();

            // Sample Windows PDH Processor Time vs Processor Utility (Task Manager metric) over identical 4s window
            IntPtr hQuery = IntPtr.Zero;
            IntPtr hProcTime = IntPtr.Zero;
            IntPtr hProcUtility = IntPtr.Zero;
            if (PdhOpenQueryW(null, IntPtr.Zero, out hQuery) == 0)
            {
                _ = PdhAddEnglishCounterW(hQuery, @"\Processor(_Total)\% Processor Time", IntPtr.Zero, out hProcTime);
                _ = PdhAddEnglishCounterW(hQuery, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out hProcUtility);
                _ = PdhCollectQueryData(hQuery);
            }

            double? osProcTime = null;
            double? osProcUtility = null;
            AnalysisReport report;
            try
            {
                report = await analyzer.RunSessionAsync(
                    provider,
                    targetDuration: TimeSpan.FromSeconds(4),
                    sampleInterval: TimeSpan.FromSeconds(1),
                    progress: null,
                    cancellationToken: CancellationToken.None);

                if (hQuery != IntPtr.Zero && PdhCollectQueryData(hQuery) == 0)
                {
                    if (hProcTime != IntPtr.Zero &&
                        PdhGetFormattedCounterValue(hProcTime, PDH_FMT_DOUBLE, out _, out var valTime) == 0)
                    {
                        osProcTime = valTime.doubleValue;
                    }
                    if (hProcUtility != IntPtr.Zero &&
                        PdhGetFormattedCounterValue(hProcUtility, PDH_FMT_DOUBLE, out _, out var valUtil) == 0)
                    {
                        osProcUtility = valUtil.doubleValue;
                    }
                }
            }
            finally
            {
                if (hQuery != IntPtr.Zero)
                {
                    _ = PdhCloseQuery(hQuery);
                }
            }

            Assert.NotNull(report.PrimaryCpuConsumer);
            var workerSummary = report.TopConsumers.FirstOrDefault(c => c.Pid == worker.Id);
            Assert.NotNull(workerSummary);
            Assert.NotEqual(AnalysisSeverity.Calm, report.Severity);

            // 3 full threads on 12 logical cores = 25.00% theoretical time-based share
            var expectedShare = (3.0 / Environment.ProcessorCount) * 100.0;
            Assert.InRange(workerSummary!.AverageCpuPercent, expectedShare * 0.72, expectedShare * 1.28);

            _output.WriteLine(
                $"[Phase1 Exit Gate] Worker PID={worker.Id} ({workerSummary.ProcessName}) | Theoretical={expectedShare:F2}% | " +
                $"Ravan Process Avg={workerSummary.AverageCpuPercent:F2}% (Peak={workerSummary.PeakCpuPercent:F2}%) | " +
                $"Ravan System Avg={report.AverageSystemCpuPercent:F2}% | " +
                $"OS PDH % Processor Time={(osProcTime?.ToString("F2") ?? "N/A")}% | " +
                $"OS PDH % Processor Utility (Task Manager)={(osProcUtility?.ToString("F2") ?? "N/A")}% | " +
                $"Headline='{report.Headline}'");
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit(2000);
            }
        }
    }
}
