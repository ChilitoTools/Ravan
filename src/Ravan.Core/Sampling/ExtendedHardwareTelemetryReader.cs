using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace Ravan.Core.Sampling;

public sealed record LogicalCoreSample(
    int CoreIndex,
    string Label,
    double UtilizationPercent);

public sealed record DriveCapacitySample(
    string Name,
    string VolumeLabel,
    long TotalBytes,
    long FreeBytes,
    double UsedPercent,
    string DisplayText);

public sealed record ExtendedHardwareTelemetry(
    IReadOnlyList<LogicalCoreSample> PerCoreCpu,
    double? NetworkDownloadBytesPerSec,
    double? NetworkUploadBytesPerSec,
    string NetworkThroughputDisplay,
    double? DiskActivityPercent,
    double? DiskBytesPerSec,
    string DiskActivityDisplay,
    IReadOnlyList<DriveCapacitySample> FixedDrives,
    double? GpuUtilizationPercent,
    double? GpuTemperatureC,
    string GpuTelemetryDisplay,
    double? CpuTemperatureC,
    string CpuTemperatureDisplay,
    TimeSpan SystemUptime,
    string SystemUptimeDisplay);

/// <summary>
/// Zero-dependency real hardware telemetry reader using documented Win32/NT APIs:
/// - Per-core CPU usage via ntdll.dll NtQuerySystemInformation(SystemProcessorPerformanceInformation = 8)
/// - Network throughput via NetworkInterface IP statistics deltas
/// - Disk activity &amp; ACPI thermal zone via documented Win32 pdh.dll (PdhAddEnglishCounterW)
/// - System uptime via Environment.TickCount64
/// - Storage capacities via DriveInfo
/// - Optional nvidia-smi telemetry (strictly returning Unavailable when absent; never fabricates metrics).
/// </summary>
public sealed class ExtendedHardwareTelemetryReader : IDisposable
{
    private const int SystemProcessorPerformanceInformation = 8;
    private const uint PDH_FMT_DOUBLE = 0x00000200;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION
    {
        public long IdleTime;
        public long KernelTime;
        public long UserTime;
        public long DpcTime;
        public long InterruptTime;
        public uint InterruptCount;
        private uint _reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE_DOUBLE
    {
        public uint CStatus;
        public double doubleValue;
    }

    private readonly object _lock = new();
    private SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[]? _prevCores;
    private long _prevNetRxBytes = -1;
    private long _prevNetTxBytes = -1;
    private long _prevNetTimestampTicks;

    private DateTimeOffset _lastHeavyPollUtc = DateTimeOffset.MinValue;
    private IReadOnlyList<DriveCapacitySample> _cachedDrives = Array.Empty<DriveCapacitySample>();
    private double? _cachedGpuUtil;
    private double? _cachedGpuTemp;
    private string _cachedGpuDisplay = "Unavailable";
    private double? _cachedCpuTemp;
    private string _cachedCpuTempDisplay = "Unavailable (No OS thermal sensor)";
    private string? _nvidiaSmiPath;
    private bool _checkedNvidiaSmi;

    private IntPtr _pdhQuery;
    private IntPtr _pdhDiskPctCounter;
    private IntPtr _pdhDiskBytesCounter;
    private IntPtr _pdhThermalCounter;
    private bool _pdhInitialized;
    private bool _pdhHasFirstSample;
    private bool _disposed;

    public ExtendedHardwareTelemetry Capture(bool includeExternalGpuProbe = true)
    {
        lock (_lock)
        {
            var perCore = SamplePerCoreCpu();
            var (downBps, upBps, netText) = SampleNetworkThroughput();
            var (diskPct, diskBps, diskText, acpiKelvin) = SamplePdhMetrics();

            var now = DateTimeOffset.UtcNow;
            if (now - _lastHeavyPollUtc >= TimeSpan.FromSeconds(8))
            {
                _lastHeavyPollUtc = now;
                _cachedDrives = SampleFixedDrives();
                if (includeExternalGpuProbe)
                {
                    (_cachedGpuUtil, _cachedGpuTemp, _cachedGpuDisplay) = SampleGpuTelemetry();
                }

                if (acpiKelvin is > 273 and < 400)
                {
                    var c = acpiKelvin.Value - 273.15;
                    _cachedCpuTemp = c;
                    _cachedCpuTempDisplay = string.Create(CultureInfo.InvariantCulture, $"{c:F0}°C (ACPI)");
                }
                else
                {
                    _cachedCpuTemp = null;
                    _cachedCpuTempDisplay = "Unavailable";
                }
            }

            var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
            var uptimeDisplay = uptime.Days > 0
                ? string.Create(CultureInfo.InvariantCulture, $"{uptime.Days}d {uptime.Hours:D2}h {uptime.Minutes:D2}m {uptime.Seconds:D2}s")
                : string.Create(CultureInfo.InvariantCulture, $"{uptime.Hours:D2}:{uptime.Minutes:D2}:{uptime.Seconds:D2}");

            return new ExtendedHardwareTelemetry(
                PerCoreCpu: perCore,
                NetworkDownloadBytesPerSec: downBps,
                NetworkUploadBytesPerSec: upBps,
                NetworkThroughputDisplay: netText,
                DiskActivityPercent: diskPct,
                DiskBytesPerSec: diskBps,
                DiskActivityDisplay: diskText,
                FixedDrives: _cachedDrives,
                GpuUtilizationPercent: _cachedGpuUtil,
                GpuTemperatureC: _cachedGpuTemp,
                GpuTelemetryDisplay: _cachedGpuDisplay,
                CpuTemperatureC: _cachedCpuTemp,
                CpuTemperatureDisplay: _cachedCpuTempDisplay,
                SystemUptime: uptime,
                SystemUptimeDisplay: uptimeDisplay);
        }
    }

    private IReadOnlyList<LogicalCoreSample> SamplePerCoreCpu()
    {
        var count = Environment.ProcessorCount;
        var structSize = Marshal.SizeOf<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>();
        var totalSize = count * structSize;
        var buffer = Marshal.AllocHGlobal(totalSize);
        try
        {
            var status = NtQuerySystemInformation(SystemProcessorPerformanceInformation, buffer, totalSize, out var retLen);
            if (status != 0 || retLen < structSize)
            {
                return Array.Empty<LogicalCoreSample>();
            }

            var actualCount = Math.Min(count, retLen / structSize);
            var current = new SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION[actualCount];
            for (var i = 0; i < actualCount; i++)
            {
                current[i] = Marshal.PtrToStructure<SYSTEM_PROCESSOR_PERFORMANCE_INFORMATION>(buffer + (i * structSize));
            }

            if (_prevCores is null || _prevCores.Length != actualCount)
            {
                _prevCores = current;
                var warmup = new LogicalCoreSample[actualCount];
                for (var i = 0; i < actualCount; i++)
                {
                    warmup[i] = new LogicalCoreSample(i, $"C{i}", 0.0);
                }
                return warmup;
            }

            var results = new LogicalCoreSample[actualCount];
            for (var i = 0; i < actualCount; i++)
            {
                var dIdle = current[i].IdleTime - _prevCores[i].IdleTime;
                var dKernel = current[i].KernelTime - _prevCores[i].KernelTime;
                var dUser = current[i].UserTime - _prevCores[i].UserTime;
                var dTotal = dKernel + dUser;

                var util = dTotal > 0
                    ? Math.Clamp((dTotal - dIdle) * 100.0 / dTotal, 0.0, 100.0)
                    : 0.0;

                results[i] = new LogicalCoreSample(i, $"C{i}", util);
            }

            _prevCores = current;
            return results;
        }
        catch
        {
            return Array.Empty<LogicalCoreSample>();
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    private (double? DownBps, double? UpBps, string Text) SampleNetworkThroughput()
    {
        try
        {
            long rx = 0;
            long tx = 0;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var stats = nic.GetIPStatistics();
                rx += stats.BytesReceived;
                tx += stats.BytesSent;
            }

            var nowTicks = Stopwatch.GetTimestamp();
            if (_prevNetRxBytes < 0 || _prevNetTimestampTicks == 0)
            {
                _prevNetRxBytes = rx;
                _prevNetTxBytes = tx;
                _prevNetTimestampTicks = nowTicks;
                return (0, 0, "↓ 0 KB/s  ↑ 0 KB/s");
            }

            var elapsedSec = (nowTicks - _prevNetTimestampTicks) / (double)Stopwatch.Frequency;
            if (elapsedSec < 0.1)
            {
                return (null, null, "Unavailable");
            }

            var dRx = Math.Max(0, rx - _prevNetRxBytes) / elapsedSec;
            var dTx = Math.Max(0, tx - _prevNetTxBytes) / elapsedSec;
            _prevNetRxBytes = rx;
            _prevNetTxBytes = tx;
            _prevNetTimestampTicks = nowTicks;

            return (dRx, dTx, $"↓ {FormatRate(dRx)}  ↑ {FormatRate(dTx)}");
        }
        catch
        {
            return (null, null, "Unavailable");
        }
    }

    private (double? DiskPct, double? DiskBps, string DiskText, double? AcpiKelvin) SamplePdhMetrics()
    {
        try
        {
            if (!_pdhInitialized)
            {
                _pdhInitialized = true;
                if (PdhOpenQueryW(null, IntPtr.Zero, out _pdhQuery) == 0 && _pdhQuery != IntPtr.Zero)
                {
                    _ = PdhAddEnglishCounterW(_pdhQuery, @"\PhysicalDisk(_Total)\% Disk Time", IntPtr.Zero, out _pdhDiskPctCounter);
                    _ = PdhAddEnglishCounterW(_pdhQuery, @"\PhysicalDisk(_Total)\Disk Bytes/sec", IntPtr.Zero, out _pdhDiskBytesCounter);
                    _ = PdhAddEnglishCounterW(_pdhQuery, @"\Thermal Zone Information(*)\Temperature", IntPtr.Zero, out _pdhThermalCounter);
                    _ = PdhCollectQueryData(_pdhQuery);
                    _pdhHasFirstSample = false;
                    return (null, null, "Warming up", null);
                }
            }

            if (_pdhQuery == IntPtr.Zero)
            {
                return (null, null, "Unavailable", null);
            }

            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return (null, null, "Unavailable", null);
            }

            if (!_pdhHasFirstSample)
            {
                _pdhHasFirstSample = true;
                return (null, null, "Warming up", null);
            }

            double? diskPct = null;
            double? diskBps = null;
            double? acpiKelvin = null;

            if (_pdhDiskPctCounter != IntPtr.Zero &&
                PdhGetFormattedCounterValue(_pdhDiskPctCounter, PDH_FMT_DOUBLE, out _, out var valPct) == 0 &&
                valPct.CStatus == 0)
            {
                diskPct = Math.Clamp(valPct.doubleValue, 0.0, 100.0);
            }

            if (_pdhDiskBytesCounter != IntPtr.Zero &&
                PdhGetFormattedCounterValue(_pdhDiskBytesCounter, PDH_FMT_DOUBLE, out _, out var valBps) == 0 &&
                valBps.CStatus == 0)
            {
                diskBps = Math.Max(0.0, valBps.doubleValue);
            }

            if (_pdhThermalCounter != IntPtr.Zero &&
                PdhGetFormattedCounterValue(_pdhThermalCounter, PDH_FMT_DOUBLE, out _, out var valTemp) == 0 &&
                valTemp.CStatus == 0)
            {
                acpiKelvin = valTemp.doubleValue;
            }

            var diskText = diskPct.HasValue && diskBps.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{diskPct.Value:F0}% ({FormatRate(diskBps.Value)})")
                : "Unavailable";

            return (diskPct, diskBps, diskText, acpiKelvin);
        }
        catch
        {
            return (null, null, "Unavailable", null);
        }
    }

    private static IReadOnlyList<DriveCapacitySample> SampleFixedDrives()
    {
        var list = new List<DriveCapacitySample>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0)
                {
                    continue;
                }

                var total = d.TotalSize;
                var free = d.AvailableFreeSpace;
                var usedPct = Math.Clamp((total - free) * 100.0 / total, 0.0, 100.0);
                var freeGb = free / (1024.0 * 1024.0 * 1024.0);
                var totalGb = total / (1024.0 * 1024.0 * 1024.0);
                var label = string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel;
                var text = string.Create(CultureInfo.InvariantCulture, $"{freeGb:F0} GB free / {totalGb:F0} GB ({usedPct:F0}% used)");
                list.Add(new DriveCapacitySample(d.Name.TrimEnd('\\'), label, total, free, usedPct, text));
            }
        }
        catch
        {
        }

        return list;
    }

    private (double? UtilPct, double? TempC, string Display) SampleGpuTelemetry()
    {
        if (!_checkedNvidiaSmi)
        {
            _checkedNvidiaSmi = true;
            var sys32 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvidia-smi.exe");
            if (File.Exists(sys32))
            {
                _nvidiaSmiPath = sys32;
            }
            else
            {
                var pf = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "NVIDIA Corporation", "NVSMI", "nvidia-smi.exe");
                if (File.Exists(pf))
                {
                    _nvidiaSmiPath = pf;
                }
            }
        }

        if (_nvidiaSmiPath is not null)
        {
            try
            {
                using var p = Process.Start(new ProcessStartInfo
                {
                    FileName = _nvidiaSmiPath,
                    Arguments = "--query-gpu=utilization.gpu,temperature.gpu --format=csv,noheader,nounits",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                });
                if (p is not null && p.WaitForExit(900))
                {
                    var line = p.StandardOutput.ReadLine();
                    if (!string.IsNullOrWhiteSpace(line))
                    {
                        var parts = line.Split(',');
                        if (parts.Length >= 2 &&
                            double.TryParse(parts[0].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var util) &&
                            double.TryParse(parts[1].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var temp))
                        {
                            util = Math.Clamp(util, 0.0, 100.0);
                            return (util, temp, string.Create(CultureInfo.InvariantCulture, $"{util:F0}% · {temp:F0}°C"));
                        }
                    }
                }
            }
            catch
            {
            }
        }

        return (null, null, "Unavailable (No GPU sensor)");
    }

    private static string FormatRate(double bytesPerSec)
    {
        if (bytesPerSec >= 1024.0 * 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / (1024.0 * 1024.0):F2} MB/s");
        }

        if (bytesPerSec >= 1024.0)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec / 1024.0:F0} KB/s");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytesPerSec:F0} B/s");
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int SystemInformationClass,
        IntPtr SystemInformation,
        int SystemInformationLength,
        out int ReturnLength);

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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        if (_pdhQuery != IntPtr.Zero)
        {
            _ = PdhCloseQuery(_pdhQuery);
            _pdhQuery = IntPtr.Zero;
        }
    }
}
