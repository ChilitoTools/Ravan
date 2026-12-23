using Ravan.Core.Models;

namespace Ravan.Core.Sampling;

/// <summary>
/// Computes normalized CPU percentages from monotonic wall-clock and kernel+user 100-ns deltas.
/// Handles first sample warmup, process exit cleanup, and PID reuse via (PID, CreationTimeFileTime).
/// </summary>
public sealed class CpuDeltaCalculator
{
    private readonly record struct ProcessCpuPoint(long TotalTime100Ns, long WallTimestamp100Ns);
    private readonly record struct SystemCpuPoint(long Idle100Ns, long Kernel100Ns, long User100Ns);

    private readonly int _logicalProcessorCount;
    private readonly Dictionary<int, (long CreationTimeFileTime, ProcessCpuPoint Point)> _previousByPid = new();
    private SystemCpuPoint? _previousSystem;

    public CpuDeltaCalculator(int logicalProcessorCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(logicalProcessorCount, 1);
        _logicalProcessorCount = logicalProcessorCount;
    }

    public int LogicalProcessorCount => _logicalProcessorCount;

    public int TrackedProcessCount => _previousByPid.Count;

    /// <summary>
    /// Computes overall system CPU percentage from GetSystemTimes FILETIME values.
    /// Note: Per Microsoft documentation, lpKernelTime includes lpIdleTime.
    /// </summary>
    public double? NextSystemCpuPercent(long idle100Ns, long kernel100Ns, long user100Ns)
    {
        var current = new SystemCpuPoint(idle100Ns, kernel100Ns, user100Ns);
        if (!_previousSystem.HasValue)
        {
            _previousSystem = current;
            return null;
        }

        var prev = _previousSystem.Value;
        _previousSystem = current;

        var idleDelta = current.Idle100Ns - prev.Idle100Ns;
        var kernelDelta = current.Kernel100Ns - prev.Kernel100Ns;
        var userDelta = current.User100Ns - prev.User100Ns;

        var totalSystemDelta = kernelDelta + userDelta;
        if (totalSystemDelta <= 0 || idleDelta < 0)
        {
            return null;
        }

        var busyDelta = Math.Max(0L, totalSystemDelta - idleDelta);
        var percent = (busyDelta * 100.0) / totalSystemDelta;
        return Math.Clamp(percent, 0.0, 100.0);
    }

    /// <summary>
    /// Computes a process's CPU usage normalized to total logical processor capacity (0..100%).
    /// Returns (null, IsFirstSample: true) on first sighting or when PID was reused by a new process instance.
    /// </summary>
    public (double? CpuPercent, bool IsFirstSample) NextProcessCpuPercent(
        int pid,
        long? creationTimeFileTime,
        long? kernelTime100Ns,
        long? userTime100Ns,
        long wallTimestamp100Ns)
    {
        if (pid <= 0 || !creationTimeFileTime.HasValue || creationTimeFileTime.Value <= 0 ||
            !kernelTime100Ns.HasValue || !userTime100Ns.HasValue)
        {
            return (null, false);
        }

        var totalProcess100Ns = kernelTime100Ns.Value + userTime100Ns.Value;
        var currentPoint = new ProcessCpuPoint(totalProcess100Ns, wallTimestamp100Ns);

        if (!_previousByPid.TryGetValue(pid, out var existing) ||
            existing.CreationTimeFileTime != creationTimeFileTime.Value)
        {
            // First sample for this PID, or PID was reused by a newer process with a different CreationTime!
            _previousByPid[pid] = (creationTimeFileTime.Value, currentPoint);
            return (null, true);
        }

        _previousByPid[pid] = (creationTimeFileTime.Value, currentPoint);

        var wallDelta100Ns = wallTimestamp100Ns - existing.Point.WallTimestamp100Ns;
        var cpuDelta100Ns = totalProcess100Ns - existing.Point.TotalTime100Ns;

        if (wallDelta100Ns <= 0 || cpuDelta100Ns < 0)
        {
            return (null, false);
        }

        var totalCapacity100Ns = (double)wallDelta100Ns * _logicalProcessorCount;
        var percent = (cpuDelta100Ns / totalCapacity100Ns) * 100.0;
        return (Math.Clamp(percent, 0.0, 100.0), false);
    }

    /// <summary>
    /// Removes exited processes that were not seen during the current sampling pass.
    /// </summary>
    public void PruneExitedProcesses(ReadOnlySpan<int> activePids)
    {
        if (_previousByPid.Count == 0)
        {
            return;
        }

        var alive = new HashSet<int>(activePids.Length);
        foreach (var pid in activePids)
        {
            alive.Add(pid);
        }

        List<int>? toRemove = null;
        foreach (var trackedPid in _previousByPid.Keys)
        {
            if (!alive.Contains(trackedPid))
            {
                toRemove ??= new List<int>();
                toRemove.Add(trackedPid);
            }
        }

        if (toRemove is not null)
        {
            foreach (var deadPid in toRemove)
            {
                _previousByPid.Remove(deadPid);
            }
        }
    }
}
