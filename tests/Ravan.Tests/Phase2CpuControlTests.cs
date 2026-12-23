using System.Diagnostics;
using System.Globalization;
using Ravan.Core.Control;
using Ravan.Core.Interop;
using Ravan.Core.Models;
using Ravan.Core.Sampling;
using Xunit;
using Xunit.Abstractions;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace Ravan.Tests;

public sealed class Phase2CpuControlTests
{
    private readonly ITestOutputHelper _output;

    public Phase2CpuControlTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string HelperExePath => Path.Combine(AppContext.BaseDirectory, "Ravan.WorkloadHelper.exe");

    [Fact]
    public void HysteresisTracker_RequiresSustainedStartAndSeparateRecoveryWindow()
    {
        var thresholds = new ContentionThresholds(
            SystemCpuStartPercent: 60.0,
            ProcessCpuStartPercent: 20.0,
            StartSustainedSeconds: 4,
            SystemCpuRecoveryPercent: 35.0,
            ProcessCpuRecoveryPercent: 10.0,
            RecoverySustainedSeconds: 3);

        var tracker = new ContentionHysteresisTracker(thresholds);
        var t0 = DateTimeOffset.UtcNow;

        // Short 2s spike followed by dip must NOT trigger contention
        Assert.False(tracker.Evaluate(75.0, 25.0, t0).IsActive);
        Assert.False(tracker.Evaluate(75.0, 25.0, t0.AddSeconds(2)).IsActive);
        Assert.False(tracker.Evaluate(45.0, 12.0, t0.AddSeconds(3)).IsActive);

        // Sustained 4s above start thresholds triggers contention
        Assert.False(tracker.Evaluate(70.0, 22.0, t0.AddSeconds(10)).IsActive);
        var activated = tracker.Evaluate(72.0, 24.0, t0.AddSeconds(14));
        Assert.True(activated.IsActive);
        Assert.True(activated.TransitionedToActive);

        // Dropping to 45% (between 60% start and 35% recovery) keeps contention active (hysteresis deadband)
        Assert.True(tracker.Evaluate(45.0, 15.0, t0.AddSeconds(18)).IsActive);

        // Dropping <= 35% for 3 sustained seconds recovers cleanly
        Assert.True(tracker.Evaluate(30.0, 15.0, t0.AddSeconds(20)).IsActive);
        var recovered = tracker.Evaluate(28.0, 12.0, t0.AddSeconds(23));
        Assert.False(recovered.IsActive);
        Assert.True(recovered.TransitionedToRecovered);
    }

    [Fact]
    public async Task PriorityEngine_OverlappingRules_ManualOverrideOwnership_AndCrashRestartRecovery()
    {
        var tempJournalPath = Path.Combine(Path.GetTempPath(), $"ravan-leases-{Guid.NewGuid():N}.json");
        using var worker = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "cpu --threads 1 --seconds 25",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await worker.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            var journal = new LeaseJournalStore(tempJournalPath);

            // --- Part 1: Apply, Overlapping Rules, Remove One Rule Preserves Remaining Rule ---
            var engine1 = new CpuControlEngine(journal);

            var r1 = engine1.ApplyPriorityRule(
                worker.Id,
                "Ravan.WorkloadHelper",
                HelperExePath,
                ruleId: "rule-below-normal",
                ruleLabel: "Rule A (Below Normal)",
                triggerDescription: "Test Rule A",
                explicitTargetPriority: PriorityLevel.BelowNormal,
                disallowForeground: false);

            Assert.True(r1.Succeeded, r1.Message);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

            // Overlapping second rule requesting Idle -> effective becomes Idle while preserving Original = Normal
            var r2 = engine1.ApplyPriorityRule(
                worker.Id,
                "Ravan.WorkloadHelper",
                HelperExePath,
                ruleId: "rule-idle",
                ruleLabel: "Rule B (Idle)",
                triggerDescription: "Test Rule B",
                explicitTargetPriority: PriorityLevel.Idle,
                disallowForeground: false);

            Assert.True(r2.Succeeded, r2.Message);
            Assert.Equal(PriorityLevel.Idle, ReadOsPriority(worker.Id));

            var identity = r2.ActiveView!.Identity;
            Assert.Equal(PriorityLevel.Normal, r2.ActiveView.OriginalPriority);

            // Remove Rule B (Idle) -> must preserve Rule A (BelowNormal)!
            var removeB = engine1.RemoveRuleFromProcess(identity, "rule-idle", "Removed Rule B only");
            Assert.True(removeB.Succeeded, removeB.Message);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

            // --- Part 2: Simulated Forced Optimizer Crash & Restart Recovery ---
            // Do NOT dispose engine1 (leaving active-leases.json on disk with BelowNormal active!)
            Assert.True(File.Exists(tempJournalPath));

            using var engineAfterCrash = new CpuControlEngine(new LeaseJournalStore(tempJournalPath));
            var recoveredCount = engineAfterCrash.RecoverOrphanedLeasesOnStartup();
            Assert.Equal(1, recoveredCount);
            Assert.Equal(PriorityLevel.Normal, ReadOsPriority(worker.Id));

            // --- Part 3: Manual Override Preservation ---
            var r3 = engineAfterCrash.ApplyPriorityRule(
                worker.Id,
                "Ravan.WorkloadHelper",
                HelperExePath,
                ruleId: "rule-manual-test",
                ruleLabel: "Rule C",
                triggerDescription: "Test manual override",
                explicitTargetPriority: PriorityLevel.BelowNormal,
                disallowForeground: false);
            Assert.True(r3.Succeeded);
            Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

            // External user/tool changes priority to AboveNormal
            SetOsPriorityExternal(worker.Id, NativeMethods.ABOVE_NORMAL_PRIORITY_CLASS);
            Assert.Equal(PriorityLevel.AboveNormal, ReadOsPriority(worker.Id));

            // Undo must detect manual change and preserve AboveNormal rather than overwriting with Normal!
            var undoRes = engineAfterCrash.UndoAllForProcess(identity, "Undo after external override");
            Assert.True(undoRes.Succeeded);
            Assert.Equal(PriorityLevel.AboveNormal, ReadOsPriority(worker.Id));
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit(2000);
            }
            if (File.Exists(tempJournalPath))
            {
                File.Delete(tempJournalPath);
            }
        }
    }

    [Fact]
    public async Task JobObjectCpuCap_LaunchModifyRemove_AndNormalExitLeavesTargetAlive()
    {
        var jobCtrl = new JobObjectCpuCapController();
        // Launch 6-thread burner (50% demand on 12 logical cores) with a 15% hard Job Object ceiling
        var launch = jobCtrl.LaunchWithCpuCap(
            HelperExePath,
            "cpu --threads 6 --seconds 20",
            workingDirectory: null,
            capPercent: 15);

        Assert.True(launch.Succeeded, launch.Message);
        Assert.NotNull(launch.CapInfo);
        var targetPid = launch.CapInfo!.Identity.Pid;

        try
        {
            await Task.Delay(1200); // Allow child CLR startup under 15% cap to reach steady-state compute loop
            var provider = new Win32TelemetryProvider();
            _ = provider.CaptureSnapshot();
            await Task.Delay(1200);
            var cappedSnap = provider.CaptureSnapshot();
            var cappedProc = cappedSnap.Processes.First(p => p.Pid == targetPid);
            Assert.NotNull(cappedProc.CpuPercent);
            var cpuAt15 = cappedProc.CpuPercent!.Value;
            _output.WriteLine($"[JobCap 15% cycle quota] Measured wall-time CPU on 6-thread (50% demand) burner: {cpuAt15:F2}%");
            // Note: JobObject CpuRate caps processor cycles; at lower P-states wall-clock GetProcessTimes can read ~1.0x-1.6x cycle quota, still well below 50% uncapped demand
            Assert.InRange(cpuAt15, 8.0, 28.0);

            // Live update cap from 15% -> 35% while running
            var upd = jobCtrl.UpdateCpuCap(launch.CapInfo.Identity, 35);
            Assert.True(upd.Succeeded, upd.Message);
            _ = provider.CaptureSnapshot();
            await Task.Delay(1200);
            var updatedSnap = provider.CaptureSnapshot();
            var updatedProc = updatedSnap.Processes.First(p => p.Pid == targetPid);
            var cpuAt35 = updatedProc.CpuPercent!.Value;
            _output.WriteLine($"[JobCap 35% cycle quota] Measured wall-time CPU after live cap change: {cpuAt35:F2}%");
            Assert.True(cpuAt35 > cpuAt15 + 5.0, $"Expected 35% cap ({cpuAt35:F1}%) to exceed 15% cap ({cpuAt15:F1}%).");

            // Live remove cap while running -> rises toward uncapped 50% demand (6/12 threads)
            var rem = jobCtrl.RemoveCpuCap(launch.CapInfo.Identity);
            Assert.True(rem.Succeeded, rem.Message);
            _ = provider.CaptureSnapshot();
            await Task.Delay(1000);
            var uncappedSnap = provider.CaptureSnapshot();
            var uncappedProc = uncappedSnap.Processes.First(p => p.Pid == targetPid);
            _output.WriteLine($"[JobCap Removed] Measured wall-time CPU uncapped (6/12 threads): {uncappedProc.CpuPercent:F2}%");
            Assert.InRange(uncappedProc.CpuPercent!.Value, 38.0, 62.0);

            // Re-attach cap to running process and verify Dispose (normal optimizer exit) leaves target alive
            var reattach = jobCtrl.AttachCpuCapToRunningProcess(targetPid, "Ravan.WorkloadHelper", HelperExePath, 20);
            Assert.True(reattach.Succeeded, reattach.Message);

            jobCtrl.Dispose();
            await Task.Delay(400);
            using var stillRunning = Process.GetProcessById(targetPid);
            Assert.False(stillRunning.HasExited);
        }
        finally
        {
            try
            {
                using var p = Process.GetProcessById(targetPid);
                if (!p.HasExited)
                {
                    p.Kill(entireProcessTree: true);
                    p.WaitForExit(2000);
                }
            }
            catch
            {
                // Already exited
            }
            jobCtrl.Dispose();
        }
    }

    [Fact]
    public async Task Phase2ExitGate_CompareBaselineLowerPriorityAndExplicitCap_UnderContention()
    {
        var cores = Environment.ProcessorCount;
        // Fixed work per thread sized to run ~1.3-2.0s baseline and ~2.5-3.8s under 25% cap in Release builds
        const long iterationsPerThread = 85_000_000L;

        async Task<(double CompletionMs, double AvgTargetCpu, double ForegroundP95JitterMs)> RunScenarioAsync(string mode)
        {
            using var jobCtrl = new JobObjectCpuCapController();
            using var engine = new CpuControlEngine(
                new LeaseJournalStore(Path.Combine(Path.GetTempPath(), $"ravan-bench-{Guid.NewGuid():N}.json")),
                jobCtrl);

            Process? bgProc = null;
            int bgPid;

            // Start a foreground-priority responsiveness probe measuring 15ms timer wakeup jitter + quick compute bursts
            using var probeCts = new CancellationTokenSource();
            var probeTask = Task.Factory.StartNew(() =>
            {
                var jitters = new List<double>(256);
                var sw = Stopwatch.StartNew();
                while (!probeCts.IsCancellationRequested)
                {
                    var t0 = sw.Elapsed.TotalMilliseconds;
                    Thread.Sleep(15);
                    // Simulate interactive UI thread burst work
                    double acc = 1.0;
                    for (var k = 0; k < 150_000; k++)
                    {
                        acc = Math.Sqrt(acc + 1.01);
                    }
                    GC.KeepAlive(acc);
                    var elapsed = sw.Elapsed.TotalMilliseconds - t0;
                    jitters.Add(Math.Max(0.0, elapsed - 15.0));
                }
                return jitters;
            }, TaskCreationOptions.LongRunning);

            var args = string.Create(CultureInfo.InvariantCulture, $"cpu-work --threads {cores} --iterations {iterationsPerThread}");
            var wallSw = Stopwatch.StartNew();

            if (mode == "cap25")
            {
                var res = jobCtrl.LaunchWithCpuCap(HelperExePath, args, null, capPercent: 25);
                Assert.True(res.Succeeded, res.Message);
                bgPid = res.CapInfo!.Identity.Pid;
                bgProc = Process.GetProcessById(bgPid);
            }
            else
            {
                bgProc = Process.Start(new ProcessStartInfo
                {
                    FileName = HelperExePath,
                    Arguments = args,
                    UseShellExecute = false,
                    CreateNoWindow = true
                })!;
                bgPid = bgProc.Id;

                if (mode == "lower-priority")
                {
                    var prioRes = engine.ApplyPriorityRule(
                        bgPid,
                        "Ravan.WorkloadHelper",
                        HelperExePath,
                        "bench-low",
                        "Bench BelowNormal",
                        "Contention test",
                        explicitTargetPriority: PriorityLevel.BelowNormal,
                        disallowForeground: false);
                    Assert.True(prioRes.Succeeded, prioRes.Message);
                }
            }

            var provider = new Win32TelemetryProvider();
            var cpuSamples = new List<double>();
            _ = provider.CaptureSnapshot();

            while (!bgProc.HasExited)
            {
                await Task.Delay(350);
                var snap = provider.CaptureSnapshot();
                var p = snap.Processes.FirstOrDefault(x => x.Pid == bgPid);
                if (p?.CpuPercent is > 1.0)
                {
                    cpuSamples.Add(p.CpuPercent.Value);
                }
            }

            wallSw.Stop();
            probeCts.Cancel();
            var jittersList = await probeTask;
            bgProc.Dispose();

            jittersList.Sort();
            var p95 = jittersList.Count > 0
                ? jittersList[(int)Math.Min(jittersList.Count - 1, jittersList.Count * 0.95)]
                : 0.0;
            var avgCpu = cpuSamples.Count > 0 ? cpuSamples.Average() : 0.0;
            return (wallSw.Elapsed.TotalMilliseconds, avgCpu, p95);
        }

        var baseline = await RunScenarioAsync("baseline");
        var lowered = await RunScenarioAsync("lower-priority");
        var capped = await RunScenarioAsync("cap25");

        _output.WriteLine($"[Phase2 Exit Gate - {cores} threads fixed work]");
        _output.WriteLine($"  Baseline (Normal)      : TargetCPU={baseline.AvgTargetCpu:F1}% | Completion={baseline.CompletionMs:F0} ms | Foreground P95 Latency={baseline.ForegroundP95JitterMs:F2} ms");
        _output.WriteLine($"  Lower Priority (Below) : TargetCPU={lowered.AvgTargetCpu:F1}% | Completion={lowered.CompletionMs:F0} ms | Foreground P95 Latency={lowered.ForegroundP95JitterMs:F2} ms");
        _output.WriteLine($"  Explicit 25% Job Cap   : TargetCPU={capped.AvgTargetCpu:F1}% | Completion={capped.CompletionMs:F0} ms | Foreground P95 Latency={capped.ForegroundP95JitterMs:F2} ms");

        // Explicit 25% cycle cap must throttle CPU far below 100% saturation (wall-clock residency ~25%-55% depending on Intel P-state downclocking)
        // and significantly increase background task completion time compared to baseline.
        Assert.InRange(capped.AvgTargetCpu, 15.0, 58.0);
        Assert.True(capped.AvgTargetCpu < baseline.AvgTargetCpu * 0.65, "Expected 25% hard cap to reduce CPU share well below baseline.");
        Assert.True(capped.CompletionMs > baseline.CompletionMs * 1.4, "Expected 25% hard cap to increase background task completion time.");
    }

    private static PriorityLevel ReadOsPriority(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            return PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(h));
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }

    private static void SetOsPriorityExternal(int pid, uint win32Priority)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_SET_INFORMATION, false, (uint)pid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            Assert.True(NativeMethods.SetPriorityClass(h, win32Priority));
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }
}
