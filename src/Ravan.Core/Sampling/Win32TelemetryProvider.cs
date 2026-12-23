using System.Diagnostics;
using System.Runtime.InteropServices;
using Ravan.Core.Interop;
using Ravan.Core.Models;

namespace Ravan.Core.Sampling;

public interface ITelemetryProvider
{
    SystemTelemetrySnapshot CaptureSnapshot();
}

/// <summary>
/// Documented Win32 telemetry collector running completely off the UI thread.
/// Uses PROCESS_QUERY_LIMITED_INFORMATION so standard users can inspect all accessible processes
/// while gracefully reporting protected system processes as Unavailable.
/// </summary>
public sealed class Win32TelemetryProvider : ITelemetryProvider
{
    private static readonly HashSet<string> KnownProtectedSystemNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Idle",
        "System",
        "Registry",
        "Secure System",
        "Memory Compression",
        "smss",
        "csrss",
        "wininit",
        "winlogon",
        "services",
        "lsass",
        "lsaiso",
        "fontdrvhost",
        "dwm",
        "audiodg",
        "MsMpEng",
        "NisSrv",
        "SecurityHealthService"
    };

    private readonly CpuDeltaCalculator _cpuCalculator;
    private readonly uint _currentSessionId;
    private readonly object _sampleLock = new();
    private uint[] _pidBuffer = new uint[1024];
    private long _lastWallTimestamp100Ns;

    public Win32TelemetryProvider()
    {
        _cpuCalculator = new CpuDeltaCalculator(Environment.ProcessorCount);
        NativeMethods.ProcessIdToSessionId((uint)Environment.ProcessId, out _currentSessionId);
    }

    public SystemTelemetrySnapshot CaptureSnapshot()
    {
        lock (_sampleLock)
        {
            var timestampUtc = DateTimeOffset.UtcNow;
            var wall100Ns = GetMonotonic100Ns();
            var interval = _lastWallTimestamp100Ns > 0
                ? TimeSpan.FromTicks(Math.Max(1L, wall100Ns - _lastWallTimestamp100Ns))
                : TimeSpan.Zero;
            _lastWallTimestamp100Ns = wall100Ns;

            double? systemCpu = null;
            if (NativeMethods.GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            {
                systemCpu = _cpuCalculator.NextSystemCpuPercent(
                    idleFt.ToTicks(),
                    kernelFt.ToTicks(),
                    userFt.ToTicks());
            }

            var memory = CaptureSystemMemory();
            var foregroundPid = GetForegroundProcessId();

            // Enumerate all processes and their kernel image names in a single lightweight Toolhelp32 snapshot
            var entries = CaptureToolhelpProcesses();
            var samples = new List<ProcessSample>(entries.Count);
            var activePidInts = new int[entries.Count];

            var pathBuffer = new char[1024];

            for (var i = 0; i < entries.Count; i++)
            {
                var (rawPid, rawExeName) = entries[i];
                var pid = unchecked((int)rawPid);
                activePidInts[i] = pid;

                // Skip System Idle Process (PID 0) from actionable process table
                if (pid <= 0)
                {
                    continue;
                }

                samples.Add(SampleSingleProcess(
                    rawPid,
                    pid,
                    rawExeName,
                    wall100Ns,
                    foregroundPid,
                    timestampUtc,
                    pathBuffer));
            }

            _cpuCalculator.PruneExitedProcesses(activePidInts);

            // Default sort: highest CPU first, then highest Working Set
            samples.Sort(static (a, b) =>
            {
                var cpuCmp = Nullable.Compare(b.CpuPercent, a.CpuPercent);
                if (cpuCmp != 0)
                {
                    return cpuCmp;
                }

                return Nullable.Compare(b.WorkingSetBytes, a.WorkingSetBytes);
            });

            return new SystemTelemetrySnapshot(
                timestampUtc,
                systemCpu,
                _cpuCalculator.LogicalProcessorCount,
                interval,
                memory,
                foregroundPid,
                samples);
        }
    }

    private ProcessSample SampleSingleProcess(
        uint rawPid,
        int pid,
        string? toolhelpExeName,
        long wall100Ns,
        int foregroundPid,
        DateTimeOffset timestampUtc,
        char[] pathBuffer)
    {
        long? creationTicks = null;
        long? kernel100Ns = null;
        long? user100Ns = null;
        long? workingSet = null;
        long? privateBytes = null;
        string? exePath = null;
        var priority = PriorityLevel.Unavailable;
        var isCritical = pid == 4;

        var isSameSession = NativeMethods.ProcessIdToSessionId(rawPid, out var sessionId)
                            && sessionId == _currentSessionId
                            && sessionId != 0;

        var hProcess = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, rawPid);
        if (hProcess != IntPtr.Zero)
        {
            try
            {
                if (NativeMethods.GetProcessTimes(hProcess, out var createFt, out _, out var kernelFt, out var userFt))
                {
                    creationTicks = createFt.ToTicks();
                    kernel100Ns = kernelFt.ToTicks();
                    user100Ns = userFt.ToTicks();
                }

                var memSize = (uint)Marshal.SizeOf<NativeMethods.PROCESS_MEMORY_COUNTERS_EX>();
                if (NativeMethods.GetProcessMemoryInfo(hProcess, out var memCounters, memSize))
                {
                    workingSet = unchecked((long)memCounters.WorkingSetSize);
                    privateBytes = unchecked((long)memCounters.PrivateUsage);
                }

                var charCount = (uint)pathBuffer.Length;
                if (NativeMethods.QueryFullProcessImageNameW(hProcess, 0, pathBuffer, ref charCount) && charCount > 0)
                {
                    exePath = new string(pathBuffer, 0, (int)charCount);
                }

                var rawPrio = NativeMethods.GetPriorityClass(hProcess);
                if (rawPrio != 0)
                {
                    priority = PriorityHelper.FromWin32(rawPrio);
                }

                if (NativeMethods.IsProcessCritical(hProcess, out var critFlag) && critFlag)
                {
                    isCritical = true;
                }

                // Check token query access to verify whether the current standard user owns/can inspect security context
                if (isSameSession)
                {
                    if (NativeMethods.OpenProcessToken(hProcess, NativeMethods.TOKEN_QUERY, out var hToken))
                    {
                        NativeMethods.CloseHandle(hToken);
                    }
                    else
                    {
                        // Elevated or another user's process in same session
                        isCritical = true;
                    }
                }
            }
            finally
            {
                NativeMethods.CloseHandle(hProcess);
            }
        }
        else
        {
            isCritical = true;
        }

        string processName;
        if (!string.IsNullOrWhiteSpace(toolhelpExeName))
        {
            processName = toolhelpExeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? toolhelpExeName[..^4]
                : toolhelpExeName;
        }
        else if (!string.IsNullOrWhiteSpace(exePath))
        {
            processName = Path.GetFileNameWithoutExtension(exePath);
        }
        else
        {
            processName = pid == 4 ? "System" : $"PID {pid}";
        }

        if (KnownProtectedSystemNames.Contains(processName) || priority == PriorityLevel.Realtime)
        {
            isCritical = true;
        }

        var (cpuPercent, isFirstSample) = _cpuCalculator.NextProcessCpuPercent(
            pid,
            creationTicks,
            kernel100Ns,
            user100Ns,
            wall100Ns);

        return new ProcessSample(
            Pid: pid,
            CreationTimeFileTime: creationTicks,
            ProcessName: processName,
            CpuPercent: cpuPercent,
            IsFirstCpuSample: isFirstSample,
            WorkingSetBytes: workingSet,
            PrivateBytes: privateBytes,
            ExecutablePath: exePath,
            Priority: priority,
            IsForeground: pid == foregroundPid,
            IsCurrentUserSession: isSameSession,
            IsProtectedOrCritical: isCritical || !isSameSession,
            SampleTimestampUtc: timestampUtc);
    }

    public static SystemMemorySnapshot CaptureSystemMemory()
    {
        var perfSize = (uint)Marshal.SizeOf<NativeMethods.PERFORMANCE_INFORMATION>();
        if (NativeMethods.GetPerformanceInfo(out var perf, perfSize) && perf.PageSize > 0)
        {
            var pageSize = (long)perf.PageSize;
            return new SystemMemorySnapshot(
                TotalPhysicalBytes: (long)perf.PhysicalTotal * pageSize,
                AvailablePhysicalBytes: (long)perf.PhysicalAvailable * pageSize,
                CommitTotalBytes: (long)perf.CommitTotal * pageSize,
                CommitLimitBytes: (long)perf.CommitLimit * pageSize,
                CommitPeakBytes: (long)perf.CommitPeak * pageSize,
                SystemCacheBytes: (long)perf.SystemCache * pageSize,
                PageSizeBytes: pageSize);
        }

        var memEx = new NativeMethods.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>()
        };
        if (NativeMethods.GlobalMemoryStatusEx(ref memEx))
        {
            return new SystemMemorySnapshot(
                TotalPhysicalBytes: unchecked((long)memEx.ullTotalPhys),
                AvailablePhysicalBytes: unchecked((long)memEx.ullAvailPhys),
                CommitTotalBytes: unchecked((long)(memEx.ullTotalPageFile - memEx.ullAvailPageFile)),
                CommitLimitBytes: unchecked((long)memEx.ullTotalPageFile),
                CommitPeakBytes: null,
                SystemCacheBytes: null,
                PageSizeBytes: 4096);
        }

        return new SystemMemorySnapshot(null, null, null, null, null, null, 4096);
    }

    public static int GetForegroundProcessId()
    {
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
        {
            return 0;
        }

        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        return unchecked((int)pid);
    }

    private List<(uint Pid, string? ExeName)> CaptureToolhelpProcesses()
    {
        var snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == NativeMethods.INVALID_HANDLE_VALUE)
        {
            var fallbackPids = EnumerateProcessIds();
            var fallbackList = new List<(uint, string?)>(fallbackPids.Length);
            foreach (var p in fallbackPids)
            {
                fallbackList.Add((p, null));
            }
            return fallbackList;
        }

        try
        {
            var list = new List<(uint Pid, string? ExeName)>(256);
            var entry = new NativeMethods.PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
            };

            if (NativeMethods.Process32FirstW(snap, ref entry))
            {
                do
                {
                    list.Add((entry.th32ProcessID, entry.szExeFile));
                }
                while (NativeMethods.Process32NextW(snap, ref entry));
            }

            return list;
        }
        finally
        {
            NativeMethods.CloseHandle(snap);
        }
    }

    private uint[] EnumerateProcessIds()
    {
        while (true)
        {
            var byteCapacity = (uint)(_pidBuffer.Length * sizeof(uint));
            if (!NativeMethods.EnumProcesses(_pidBuffer, byteCapacity, out var bytesNeeded))
            {
                return Array.Empty<uint>();
            }

            if (bytesNeeded < byteCapacity)
            {
                var count = (int)(bytesNeeded / sizeof(uint));
                var result = new uint[count];
                Array.Copy(_pidBuffer, result, count);
                return result;
            }

            _pidBuffer = new uint[_pidBuffer.Length * 2];
        }
    }

    public static long GetMonotonic100Ns()
    {
        var ticks = Stopwatch.GetTimestamp();
        return (long)(ticks * (10_000_000.0 / Stopwatch.Frequency));
    }
}
