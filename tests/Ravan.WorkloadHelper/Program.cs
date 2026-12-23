using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Ravan.Core.Control;
using Ravan.Core.Memory;
using Ravan.Core.Models;
using Ravan.Core.Sampling;

namespace Ravan.WorkloadHelper;

/// <summary>
/// Deterministic disposable Windows x64 workload process used by Ravan integration tests and Phase 6 benchmarks.
/// Modes:
///   cpu --threads 3 --seconds 6
///   cpu-work --threads 4 --iterations 80000000
///   memory --mb 128 --grow-mb 0 --seconds 10
///   window --seconds 15 [--decline-close]
/// </summary>
public static class Program
{
    public static int Main(string[] args)
    {
        var mode = args.Length > 0 ? args[0].ToLowerInvariant() : "cpu";
        int GetInt(string flag, int fallback)
        {
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                {
                    return v;
                }
            }
            return fallback;
        }

        long GetLong(string flag, long fallback)
        {
            for (var i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase) &&
                    long.TryParse(args[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                {
                    return v;
                }
            }
            return fallback;
        }

        bool HasFlag(string flag) => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

        switch (mode)
        {
            case "cpu":
            {
                var threads = Math.Clamp(GetInt("--threads", 2), 1, 64);
                var seconds = Math.Clamp(GetInt("--seconds", 6), 1, 300);
                return RunTimedCpuBurn(threads, TimeSpan.FromSeconds(seconds));
            }
            case "cpu-work":
            {
                var threads = Math.Clamp(GetInt("--threads", 4), 1, 64);
                var iterations = Math.Max(1_000_000L, GetLong("--iterations", 120_000_000L));
                return RunFixedWorkCpu(threads, iterations);
            }
            case "memory":
            {
                var initialMb = Math.Clamp(GetInt("--mb", 64), 4, 2048);
                var growMbPerSec = Math.Clamp(GetInt("--grow-mb", 0), 0, 128);
                var seconds = Math.Clamp(GetInt("--seconds", 10), 1, 300);
                return RunMemoryFootprint(initialMb, growMbPerSec, seconds, HasFlag("--with-window"), HasFlag("--decline-close"));
            }
            case "window":
            {
                var seconds = Math.Clamp(GetInt("--seconds", 15), 1, 300);
                return RunTopLevelWindow(seconds, HasFlag("--decline-close"), initialMb: GetInt("--mb", 0));
            }
            case "hold-lease":
            {
                var targetPid = GetInt("--target-pid", 0);
                var journalPath = "";
                for (var i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "--journal", StringComparison.OrdinalIgnoreCase))
                    {
                        journalPath = args[i + 1];
                    }
                }
                return RunHoldLeaseUntilKilled(targetPid, journalPath);
            }
            case "benchmark-suite":
            {
                var ravanExe = "";
                for (var i = 0; i < args.Length - 1; i++)
                {
                    if (string.Equals(args[i], "--ravan-exe", StringComparison.OrdinalIgnoreCase))
                    {
                        ravanExe = args[i + 1];
                    }
                }
                return RunPhase6BenchmarkSuiteAsync(ravanExe).GetAwaiter().GetResult();
            }
            default:
                Console.Error.WriteLine($"Unknown mode: {mode}");
                return 2;
        }
    }

    private static int RunTimedCpuBurn(int threadCount, TimeSpan duration)
    {
        using var cts = new CancellationTokenSource(duration);
        var ct = cts.Token;
        var tasks = new Task<long>[threadCount];

        Console.WriteLine($"READY PID={Environment.ProcessId} MODE=cpu THREADS={threadCount}");
        Console.Out.Flush();

        for (var t = 0; t < threadCount; t++)
        {
            var seed = t + 1;
            tasks[t] = Task.Factory.StartNew(() =>
            {
                double acc = seed;
                long ops = 0;
                while (!ct.IsCancellationRequested)
                {
                    for (var i = 0; i < 25_000; i++)
                    {
                        acc = Math.Sqrt(acc + 1.41421356) * 0.9999991 + 0.0001;
                    }
                    ops += 25_000;
                }
                GC.KeepAlive(acc);
                return ops;
            }, TaskCreationOptions.LongRunning);
        }

        Task.WaitAll(tasks);
        var totalOps = tasks.Sum(x => x.Result);
        Console.WriteLine($"DONE OPS={totalOps}");
        return 0;
    }

    private static int RunFixedWorkCpu(int threadCount, long iterationsPerThread)
    {
        var sw = Stopwatch.StartNew();
        var tasks = new Task<double>[threadCount];
        for (var t = 0; t < threadCount; t++)
        {
            var seed = t + 1;
            tasks[t] = Task.Factory.StartNew(() =>
            {
                double acc = seed;
                for (long i = 0; i < iterationsPerThread; i++)
                {
                    acc = Math.Sqrt(acc + 1.41421356) * 0.9999991 + 0.0001;
                }
                return acc;
            }, TaskCreationOptions.LongRunning);
        }

        Task.WaitAll(tasks);
        sw.Stop();
        Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"COMPLETED_MS={sw.Elapsed.TotalMilliseconds:F2} SUM={tasks.Sum(t => t.Result):F2}"));
        return 0;
    }

    private static List<byte[]> AllocateCommittedMegabytes(int megabytes)
    {
        var blocks = new List<byte[]>(Math.Max(1, megabytes));
        for (var m = 0; m < megabytes; m++)
        {
            var block = GC.AllocateUninitializedArray<byte>(1024 * 1024, pinned: false);
            // Touch every 4 KiB page so Windows commits and faults the private pages into working set
            for (var offset = 0; offset < block.Length; offset += 4096)
            {
                block[offset] = (byte)((m + offset) & 0xFF);
            }
            blocks.Add(block);
        }
        return blocks;
    }

    private static int RunMemoryFootprint(int initialMb, int growMbPerSec, int seconds, bool withWindow, bool declineClose)
    {
        if (withWindow)
        {
            return RunTopLevelWindow(seconds, declineClose, initialMb);
        }

        var blocks = AllocateCommittedMegabytes(initialMb);
        Console.WriteLine($"READY PID={Environment.ProcessId} MODE=memory MB={initialMb}");
        Console.Out.Flush();

        for (var s = 0; s < seconds; s++)
        {
            Thread.Sleep(1000);
            if (growMbPerSec > 0)
            {
                blocks.AddRange(AllocateCommittedMegabytes(growMbPerSec));
            }
        }

        GC.KeepAlive(blocks);
        return 0;
    }

    // Minimal Win32 window for deterministic WM_CLOSE graceful-close testing
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    private static WndProcDelegate? _pinnedWndProc;
    private static bool _declineCloseFlag;

    private const uint WM_CLOSE = 0x0010;
    private const uint WM_DESTROY = 0x0002;
    private const uint WM_TIMER = 0x0113;
    private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
    private const uint WS_VISIBLE = 0x10000000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int pt_x;
        public int pt_y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    private static extern nuint SetTimer(IntPtr hWnd, nuint nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    private static IntPtr CustomWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_CLOSE)
        {
            if (_declineCloseFlag)
            {
                Console.WriteLine("DECLINED_CLOSE");
                Console.Out.Flush();
                return IntPtr.Zero; // Simulate unsaved-work dialog cancelling close
            }
            DestroyWindow(hWnd);
            return IntPtr.Zero;
        }
        if (msg == WM_TIMER)
        {
            DestroyWindow(hWnd);
            return IntPtr.Zero;
        }
        if (msg == WM_DESTROY)
        {
            PostQuitMessage(0);
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static int RunTopLevelWindow(int seconds, bool declineClose, int initialMb)
    {
        List<byte[]>? blocks = initialMb > 0 ? AllocateCommittedMegabytes(initialMb) : null;
        _declineCloseFlag = declineClose;
        _pinnedWndProc = CustomWndProc;

        var hInstance = GetModuleHandleW(null);
        var className = $"RavanWorkloadWnd_{Environment.ProcessId}";
        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_pinnedWndProc),
            hInstance = hInstance,
            lpszClassName = className
        };
        RegisterClassExW(ref wc);

        var hwnd = CreateWindowExW(
            0,
            className,
            $"Ravan Disposable Test Window ({Environment.ProcessId})",
            WS_OVERLAPPEDWINDOW | WS_VISIBLE,
            100, 100, 360, 220,
            IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

        SetTimer(hwnd, 1, (uint)(seconds * 1000), IntPtr.Zero);
        Console.WriteLine($"READY PID={Environment.ProcessId} HWND={hwnd} MB={initialMb}");
        Console.Out.Flush();

        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        GC.KeepAlive(blocks);
        return 0;
    }

    private static int RunHoldLeaseUntilKilled(int targetPid, string journalPath)
    {
        var engine = new CpuControlEngine(new LeaseJournalStore(journalPath));
        var res = engine.ApplyPriorityRule(
            targetPid,
            "DisposableTarget",
            null,
            "external-optimizer-rule",
            "External Optimizer Lease",
            "Forced termination recovery test",
            explicitTargetPriority: PriorityLevel.BelowNormal,
            disallowForeground: false,
            isExplicitUserManualAction: true);

        if (!res.Succeeded)
        {
            Console.Error.WriteLine("APPLY_FAILED: " + res.Message);
            return 3;
        }

        Console.WriteLine($"LEASE_HELD PID={targetPid}");
        Console.Out.Flush();
        Thread.Sleep(TimeSpan.FromSeconds(60));
        return 0;
    }

    private static async Task<int> RunPhase6BenchmarkSuiteAsync(string ravanExePath)
    {
        var selfExe = Environment.ProcessPath!;
        Console.WriteLine("=== RAVAN PHASE 6 EMPIRICAL BENCHMARK SUITE ===");
        Console.WriteLine($"TimestampUtc: {DateTimeOffset.UtcNow:O}");
        Console.WriteLine($"OSVersion: {Environment.OSVersion}");
        Console.WriteLine($"LogicalProcessors: {Environment.ProcessorCount}");
        var sysMem = Win32TelemetryProvider.CaptureSystemMemory();
        Console.WriteLine($"TotalPhysicalRam: {FormattingHelpers.FormatBytesOrUnavailable(sysMem.TotalPhysicalBytes)}");
        Console.WriteLine($"CommitLimit: {FormattingHelpers.FormatBytesOrUnavailable(sysMem.CommitLimitBytes)}");
        Console.WriteLine();

        // 1. Benchmark 1: Idle Overhead (Dashboard Open vs Minimized/Hidden to Tray), N=3 runs x 4s steady state
        if (!string.IsNullOrWhiteSpace(ravanExePath) && File.Exists(ravanExePath))
        {
            Console.WriteLine("--- BENCHMARK 1: IDLE OVERHEAD (N=3 runs x 4s steady-state after 2.5s warmup) ---");
            foreach (var (label, cliArgs) in new[] { ("Dashboard_Open", ""), ("Hidden_To_Tray", "--start-hidden") })
            {
                var cpuRuns = new List<double>();
                var wsRunsMb = new List<double>();
                var privRunsMb = new List<double>();

                for (var run = 1; run <= 3; run++)
                {
                    using var app = Process.Start(new ProcessStartInfo
                    {
                        FileName = ravanExePath,
                        Arguments = cliArgs,
                        UseShellExecute = false
                    })!;

                    try
                    {
                        await Task.Delay(2500); // Warmup CLR + WPF first render
                        var provider = new Win32TelemetryProvider();
                        _ = provider.CaptureSnapshot();

                        var sampleCpus = new List<double>();
                        double lastWsMb = 0;
                        double lastPrivMb = 0;

                        for (var s = 0; s < 4; s++)
                        {
                            await Task.Delay(1000);
                            var snap = provider.CaptureSnapshot();
                            var row = snap.Processes.FirstOrDefault(p => p.Pid == app.Id);
                            if (row is not null)
                            {
                                if (row.CpuPercent.HasValue)
                                {
                                    sampleCpus.Add(row.CpuPercent.Value);
                                }
                                lastWsMb = (row.WorkingSetBytes ?? 0) / (1024.0 * 1024.0);
                                lastPrivMb = (row.PrivateBytes ?? 0) / (1024.0 * 1024.0);
                            }
                        }

                        var runCpu = sampleCpus.Count > 0 ? sampleCpus.Average() : 0.0;
                        cpuRuns.Add(runCpu);
                        wsRunsMb.Add(lastWsMb);
                        privRunsMb.Add(lastPrivMb);
                        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                            $"  [{label} Run {run}] CPU={runCpu:F3}% | WorkingSet={lastWsMb:F1} MB | PrivateBytes={lastPrivMb:F1} MB"));
                    }
                    finally
                    {
                        if (!app.HasExited)
                        {
                            app.Kill();
                            app.WaitForExit(2000);
                        }
                    }
                }

                PrintStats($"{label}_CPU_%", cpuRuns);
                PrintStats($"{label}_WorkingSet_MB", wsRunsMb);
                PrintStats($"{label}_PrivateBytes_MB", privRunsMb);
            }
            Console.WriteLine();
        }

        // 2. Benchmark 2: CPU Contention (N=3 runs x 3 modes: Baseline Normal, BelowNormal, Explicit 25% Job Cap)
        Console.WriteLine("--- BENCHMARK 2: CPU CONTENTION (N=3 runs per mode, 12-thread fixed compute workload) ---");
        var cores = Environment.ProcessorCount;
        const long iterationsPerThread = 65_000_000L;

        foreach (var mode in new[] { "Baseline_Normal", "LowerPriority_BelowNormal", "ExplicitCap_25Percent" })
        {
            var completionRuns = new List<double>();
            var cpuShareRuns = new List<double>();
            var fgMedianRuns = new List<double>();
            var fgP95Runs = new List<double>();
            var fgP99Runs = new List<double>();

            for (var run = 1; run <= 3; run++)
            {
                using var jobCtrl = new JobObjectCpuCapController();
                var tmpJournal = Path.Combine(Path.GetTempPath(), $"ravan-b2-{Guid.NewGuid():N}.json");
                using var engine = new CpuControlEngine(new LeaseJournalStore(tmpJournal), jobCtrl);

                using var probeCts = new CancellationTokenSource();
                var probeTask = Task.Factory.StartNew(() =>
                {
                    var jitters = new List<double>(512);
                    var sw = Stopwatch.StartNew();
                    while (!probeCts.IsCancellationRequested)
                    {
                        var t0 = sw.Elapsed.TotalMilliseconds;
                        Thread.Sleep(15);
                        double acc = 1.0;
                        for (var k = 0; k < 180_000; k++)
                        {
                            acc = Math.Sqrt(acc + 1.01);
                        }
                        GC.KeepAlive(acc);
                        var elapsed = sw.Elapsed.TotalMilliseconds - t0;
                        jitters.Add(Math.Max(0.0, elapsed - 15.0));
                    }
                    return jitters;
                }, TaskCreationOptions.LongRunning);

                var workArgs = string.Create(CultureInfo.InvariantCulture, $"cpu-work --threads {cores} --iterations {iterationsPerThread}");
                Process bgProc;
                int bgPid;
                var wallSw = Stopwatch.StartNew();

                if (mode == "ExplicitCap_25Percent")
                {
                    var res = jobCtrl.LaunchWithCpuCap(selfExe, workArgs, null, capPercent: 25);
                    bgPid = res.CapInfo!.Identity.Pid;
                    bgProc = Process.GetProcessById(bgPid);
                }
                else
                {
                    bgProc = Process.Start(new ProcessStartInfo
                    {
                        FileName = selfExe,
                        Arguments = workArgs,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    })!;
                    bgPid = bgProc.Id;

                    if (mode == "LowerPriority_BelowNormal")
                    {
                        _ = engine.ApplyPriorityRule(
                            bgPid,
                            "Ravan.WorkloadHelper",
                            selfExe,
                            "bench-prio",
                            "Bench BelowNormal",
                            "Phase 6 Benchmark",
                            explicitTargetPriority: PriorityLevel.BelowNormal,
                            disallowForeground: false,
                            isExplicitUserManualAction: true);
                    }
                }

                var provider = new Win32TelemetryProvider();
                var cpuSamples = new List<double>();
                _ = provider.CaptureSnapshot();

                while (!bgProc.HasExited)
                {
                    await Task.Delay(300);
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
                if (File.Exists(tmpJournal))
                {
                    File.Delete(tmpJournal);
                }

                jittersList.Sort();
                double Percentile(double q) =>
                    jittersList.Count == 0 ? 0.0 : jittersList[(int)Math.Min(jittersList.Count - 1, jittersList.Count * q)];

                var compMs = wallSw.Elapsed.TotalMilliseconds;
                var avgCpu = cpuSamples.Count > 0 ? cpuSamples.Average() : 0.0;
                var med = Percentile(0.50);
                var p95 = Percentile(0.95);
                var p99 = Percentile(0.99);

                completionRuns.Add(compMs);
                cpuShareRuns.Add(avgCpu);
                fgMedianRuns.Add(med);
                fgP95Runs.Add(p95);
                fgP99Runs.Add(p99);

                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"  [{mode} Run {run}] TargetCPU={avgCpu:F1}% | Completion={compMs:F0} ms | FG_Median={med:F2} ms | FG_P95={p95:F2} ms | FG_P99={p99:F2} ms"));
            }

            PrintStats($"{mode}_TargetCPU_%", cpuShareRuns);
            PrintStats($"{mode}_Completion_ms", completionRuns);
            PrintStats($"{mode}_FG_Median_ms", fgMedianRuns);
            PrintStats($"{mode}_FG_P95_ms", fgP95Runs);
            PrintStats($"{mode}_FG_P99_ms", fgP99Runs);
        }
        Console.WriteLine();

        // 3. Benchmark 3: Memory Before and After Targeted Graceful Close (N=3 runs, 200 MiB committed windowed workload)
        Console.WriteLine("--- BENCHMARK 3: MEMORY BEFORE & AFTER GRACEFUL CLOSE (N=3 runs, 200 MiB private commit) ---");
        var availDeltasMb = new List<double>();
        var commitDeltasMb = new List<double>();

        for (var run = 1; run <= 3; run++)
        {
            using var memWin = Process.Start(new ProcessStartInfo
            {
                FileName = selfExe,
                Arguments = "window --seconds 30 --mb 200",
                UseShellExecute = false,
                RedirectStandardOutput = true
            })!;

            _ = await memWin.StandardOutput.ReadLineAsync();
            await Task.Delay(300);

            var rep = await GracefulProcessCloser.RequestGracefulCloseAsync(
                memWin.Id,
                "Ravan.WorkloadHelper",
                selfExe,
                waitForExitTimeout: TimeSpan.FromSeconds(5),
                postExitSettleDelay: TimeSpan.FromMilliseconds(700));

            var availBeforeMb = (rep.BeforeMemory.AvailablePhysicalBytes ?? 0) / (1024.0 * 1024.0);
            var availAfterMb = (rep.AfterMemory.AvailablePhysicalBytes ?? 0) / (1024.0 * 1024.0);
            var availDeltaMb = (rep.AvailablePhysicalDeltaBytes ?? 0) / (1024.0 * 1024.0);

            var commitBeforeMb = (rep.BeforeMemory.CommitTotalBytes ?? 0) / (1024.0 * 1024.0);
            var commitAfterMb = (rep.AfterMemory.CommitTotalBytes ?? 0) / (1024.0 * 1024.0);
            var commitDeltaMb = (rep.CommitChargeDeltaBytes ?? 0) / (1024.0 * 1024.0);

            availDeltasMb.Add(availDeltaMb);
            commitDeltasMb.Add(commitDeltaMb);

            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"  [MemoryClose Run {run}] Outcome={rep.Outcome} | Interval={rep.SamplingInterval.TotalSeconds:F2}s | " +
                $"AvailRAM: {availBeforeMb:F1} -> {availAfterMb:F1} MB (Delta {availDeltaMb:+0.0;-0.0;0.0} MB) | " +
                $"Commit: {commitBeforeMb:F1} -> {commitAfterMb:F1} MB (Delta {commitDeltaMb:+0.0;-0.0;0.0} MB)"));
        }

        PrintStats("MemoryClose_AvailRAM_Delta_MB", availDeltasMb);
        PrintStats("MemoryClose_Commit_Delta_MB", commitDeltasMb);
        Console.WriteLine("=== BENCHMARK SUITE COMPLETE ===");
        return 0;
    }

    private static void PrintStats(string metric, IReadOnlyList<double> values)
    {
        if (values.Count == 0)
        {
            return;
        }

        var mean = values.Average();
        var min = values.Min();
        var max = values.Max();
        double sd = 0.0;
        if (values.Count > 1)
        {
            var sumSq = values.Sum(v => (v - mean) * (v - mean));
            sd = Math.Sqrt(sumSq / (values.Count - 1));
        }

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"  SUMMARY {metric}: Mean={mean:F2} | SD={sd:F2} | Min={min:F2} | Max={max:F2}"));
    }
}
