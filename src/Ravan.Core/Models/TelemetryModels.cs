using System.Globalization;

namespace Ravan.Core.Models;

public enum PriorityLevel
{
    Unavailable = 0,
    Idle = 1,
    BelowNormal = 2,
    Normal = 3,
    AboveNormal = 4,
    High = 5,
    Realtime = 6
}

public static class PriorityHelper
{
    public static PriorityLevel FromWin32(uint raw) => raw switch
    {
        Interop.NativeMethods.IDLE_PRIORITY_CLASS => PriorityLevel.Idle,
        Interop.NativeMethods.BELOW_NORMAL_PRIORITY_CLASS => PriorityLevel.BelowNormal,
        Interop.NativeMethods.NORMAL_PRIORITY_CLASS => PriorityLevel.Normal,
        Interop.NativeMethods.ABOVE_NORMAL_PRIORITY_CLASS => PriorityLevel.AboveNormal,
        Interop.NativeMethods.HIGH_PRIORITY_CLASS => PriorityLevel.High,
        Interop.NativeMethods.REALTIME_PRIORITY_CLASS => PriorityLevel.Realtime,
        _ => PriorityLevel.Unavailable
    };

    public static uint ToWin32(PriorityLevel level) => level switch
    {
        PriorityLevel.Idle => Interop.NativeMethods.IDLE_PRIORITY_CLASS,
        PriorityLevel.BelowNormal => Interop.NativeMethods.BELOW_NORMAL_PRIORITY_CLASS,
        PriorityLevel.Normal => Interop.NativeMethods.NORMAL_PRIORITY_CLASS,
        PriorityLevel.AboveNormal => Interop.NativeMethods.ABOVE_NORMAL_PRIORITY_CLASS,
        PriorityLevel.High => Interop.NativeMethods.HIGH_PRIORITY_CLASS,
        _ => 0
    };

    /// <summary>
    /// Lowers priority by exactly one safe scheduling step without ever touching Realtime processes.
    /// </summary>
    public static PriorityLevel StepDownOneLevel(PriorityLevel current) => current switch
    {
        PriorityLevel.High => PriorityLevel.AboveNormal,
        PriorityLevel.AboveNormal => PriorityLevel.Normal,
        PriorityLevel.Normal => PriorityLevel.BelowNormal,
        PriorityLevel.BelowNormal => PriorityLevel.Idle,
        PriorityLevel.Idle => PriorityLevel.Idle,
        _ => PriorityLevel.Unavailable
    };

    public static string ToDisplayString(PriorityLevel level) => level switch
    {
        PriorityLevel.Idle => "Idle (Low)",
        PriorityLevel.BelowNormal => "Below Normal",
        PriorityLevel.Normal => "Normal",
        PriorityLevel.AboveNormal => "Above Normal",
        PriorityLevel.High => "High",
        PriorityLevel.Realtime => "Realtime (Protected)",
        _ => "Unavailable"
    };
}

public sealed record ProcessSample(
    int Pid,
    long? CreationTimeFileTime,
    string ProcessName,
    double? CpuPercent,
    bool IsFirstCpuSample,
    long? WorkingSetBytes,
    long? PrivateBytes,
    string? ExecutablePath,
    PriorityLevel Priority,
    bool IsForeground,
    bool IsCurrentUserSession,
    bool IsProtectedOrCritical,
    DateTimeOffset SampleTimestampUtc)
{
    public ProcessIdentity? Identity =>
        CreationTimeFileTime is > 0 ? new ProcessIdentity(Pid, CreationTimeFileTime.Value) : null;

    public string CpuDisplay =>
        CpuPercent.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{CpuPercent.Value:F1}%")
            : IsFirstCpuSample ? "Warming up" : "Unavailable";

    public string WorkingSetDisplay => FormattingHelpers.FormatBytesOrUnavailable(WorkingSetBytes);

    public string PrivateBytesDisplay => FormattingHelpers.FormatBytesOrUnavailable(PrivateBytes);

    public string ExecutablePathDisplay =>
        !string.IsNullOrWhiteSpace(ExecutablePath) ? ExecutablePath : "Unavailable";

    public string PriorityDisplay => PriorityHelper.ToDisplayString(Priority);
}

public sealed record SystemMemorySnapshot(
    long? TotalPhysicalBytes,
    long? AvailablePhysicalBytes,
    long? CommitTotalBytes,
    long? CommitLimitBytes,
    long? CommitPeakBytes,
    long? SystemCacheBytes,
    long PageSizeBytes)
{
    public double? PhysicalUsedPercent =>
        TotalPhysicalBytes is > 0 && AvailablePhysicalBytes.HasValue
            ? Math.Clamp((TotalPhysicalBytes.Value - AvailablePhysicalBytes.Value) * 100.0 / TotalPhysicalBytes.Value, 0.0, 100.0)
            : null;

    public double? CommitPercent =>
        CommitLimitBytes is > 0 && CommitTotalBytes.HasValue
            ? Math.Clamp(CommitTotalBytes.Value * 100.0 / CommitLimitBytes.Value, 0.0, 100.0)
            : null;
}

public sealed record SystemTelemetrySnapshot(
    DateTimeOffset TimestampUtc,
    double? SystemCpuPercent,
    int LogicalProcessorCount,
    TimeSpan SamplingInterval,
    SystemMemorySnapshot Memory,
    int ForegroundPid,
    IReadOnlyList<ProcessSample> Processes);

public static class FormattingHelpers
{
    public static string FormatBytesOrUnavailable(long? bytes)
    {
        if (!bytes.HasValue || bytes.Value < 0)
        {
            return "Unavailable";
        }

        double value = bytes.Value;
        if (value >= 1024.0 * 1024.0 * 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / (1024.0 * 1024.0 * 1024.0):F2} GB");
        }

        if (value >= 1024.0 * 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / (1024.0 * 1024.0):F1} MB");
        }

        if (value >= 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1024.0:F0} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes.Value} B");
    }

    public static string FormatSignedBytesDelta(long deltaBytes)
    {
        var sign = deltaBytes > 0 ? "+" : deltaBytes < 0 ? "-" : "";
        return sign + FormatBytesOrUnavailable(Math.Abs(deltaBytes));
    }
}

/// <summary>
/// Thread-safe bounded ring buffer ensuring telemetry history never grows unbounded.
/// </summary>
public sealed class BoundedRingBuffer<T>
{
    private readonly T[] _buffer;
    private readonly object _gate = new();
    private int _head;
    private int _count;

    public BoundedRingBuffer(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 2);
        _buffer = new T[capacity];
        Capacity = capacity;
    }

    public int Capacity { get; }

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _count;
            }
        }
    }

    public void Add(T item)
    {
        lock (_gate)
        {
            _buffer[_head] = item;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity)
            {
                _count++;
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            Array.Clear(_buffer);
            _head = 0;
            _count = 0;
        }
    }

    public IReadOnlyList<T> ToArray()
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                return Array.Empty<T>();
            }

            var result = new T[_count];
            var start = (_head - _count + Capacity) % Capacity;
            for (var i = 0; i < _count; i++)
            {
                result[i] = _buffer[(start + i) % Capacity];
            }

            return result;
        }
    }
}
