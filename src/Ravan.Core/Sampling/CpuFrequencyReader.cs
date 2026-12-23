using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Ravan.Core.Sampling;

/// <summary>
/// Reads nominal CPU base frequency from Windows Registry and real-time effective clock speed (including Intel/AMD Turbo Boost)
/// via Windows PDH "\Processor Information(_Total)\% Processor Performance", matching Windows 11 Task Manager's GHz readout.
/// </summary>
public sealed class CpuFrequencyReader : IDisposable
{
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

    private IntPtr _hQuery;
    private IntPtr _hPerfCounter;
    private bool _primed;
    private bool _disposed;

    public CpuFrequencyReader()
    {
        BaseFrequencyMhz = ReadNominalBaseMhz();
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _hQuery) == 0 && _hQuery != IntPtr.Zero)
            {
                if (PdhAddEnglishCounterW(
                        _hQuery,
                        @"\Processor Information(_Total)\% Processor Performance",
                        IntPtr.Zero,
                        out _hPerfCounter) == 0)
                {
                    _ = PdhCollectQueryData(_hQuery);
                    _primed = true;
                }
            }
        }
        catch
        {
            _primed = false;
        }
    }

    public int BaseFrequencyMhz { get; }

    public double BaseFrequencyGhz => BaseFrequencyMhz / 1000.0;

    /// <summary>
    /// Samples current effective CPU frequency in GHz (e.g., 4.08 GHz on a 2.90 GHz base CPU under Turbo Boost).
    /// </summary>
    public double? SampleCurrentFrequencyGhz()
    {
        if (_disposed || BaseFrequencyMhz <= 0)
        {
            return null;
        }

        if (_primed && _hQuery != IntPtr.Zero && _hPerfCounter != IntPtr.Zero)
        {
            if (PdhCollectQueryData(_hQuery) == 0 &&
                PdhGetFormattedCounterValue(_hPerfCounter, PDH_FMT_DOUBLE, out _, out var val) == 0 &&
                val.doubleValue > 5.0 && val.doubleValue < 300.0)
            {
                return (BaseFrequencyMhz * (val.doubleValue / 100.0)) / 1000.0;
            }
        }

        return BaseFrequencyGhz;
    }

    public string FormatFrequencyDisplay(double? currentGhz)
    {
        if (!currentGhz.HasValue || BaseFrequencyMhz <= 0)
        {
            return "Unavailable";
        }

        return string.Create(
            CultureInfo.InvariantCulture,
            $"{currentGhz.Value:F2} GHz (Base {BaseFrequencyGhz:F2} GHz)");
    }

    private static int ReadNominalBaseMhz()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 100)
            {
                return mhz;
            }
        }
        catch
        {
        }

        return 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hQuery != IntPtr.Zero)
        {
            _ = PdhCloseQuery(_hQuery);
            _hQuery = IntPtr.Zero;
        }
    }
}
