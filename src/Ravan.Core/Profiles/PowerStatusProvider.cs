using System.Runtime.InteropServices;
using Ravan.Core.Interop;

namespace Ravan.Core.Profiles;

public sealed record PowerEnvironmentState(
    bool HasSystemBattery,
    bool IsOnBatteryPower,
    int? BatteryLifePercent,
    bool SupportsEcoQosEfficiencyMode,
    string StatusSummary);

public interface IPowerStatusProvider
{
    PowerEnvironmentState GetCurrentPowerState();
}

/// <summary>
/// Queries Windows power hardware state via GetSystemPowerStatus and probes Windows 11 EcoQoS support at runtime.
/// </summary>
public sealed class Win32PowerStatusProvider : IPowerStatusProvider
{
    private static readonly Lazy<bool> EcoQosSupportedLazy = new(ProbeEcoQosRuntimeSupport);

    public PowerEnvironmentState GetCurrentPowerState()
    {
        var ecoSupported = EcoQosSupportedLazy.Value;

        if (!NativeMethods.GetSystemPowerStatus(out var s))
        {
            return new PowerEnvironmentState(
                HasSystemBattery: false,
                IsOnBatteryPower: false,
                BatteryLifePercent: null,
                SupportsEcoQosEfficiencyMode: ecoSupported,
                StatusSummary: "Power status unavailable from Windows API.");
        }

        // Per Microsoft docs: BatteryFlag 128 = No system battery; 255 = Unknown status
        var hasBattery = (s.BatteryFlag & 128) == 0 && s.BatteryFlag != 255;
        // ACLineStatus: 0 = Offline (Battery), 1 = Online (AC), 255 = Unknown
        var onBattery = hasBattery && s.ACLineStatus == 0;
        int? pct = s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null;

        string summary;
        if (!hasBattery)
        {
            summary = $"AC Desktop Power (no battery hardware detected; EcoQoS supported: {(ecoSupported ? "Yes" : "No")})";
        }
        else if (onBattery)
        {
            summary = pct.HasValue
                ? $"On Battery Power ({pct.Value}% remaining; EcoQoS supported: {(ecoSupported ? "Yes" : "No")})"
                : $"On Battery Power (EcoQoS supported: {(ecoSupported ? "Yes" : "No")})";
        }
        else
        {
            summary = pct.HasValue
                ? $"Plugged In / AC Power ({pct.Value}% charged; EcoQoS supported: {(ecoSupported ? "Yes" : "No")})"
                : $"Plugged In / AC Power (EcoQoS supported: {(ecoSupported ? "Yes" : "No")})";
        }

        return new PowerEnvironmentState(
            HasSystemBattery: hasBattery,
            IsOnBatteryPower: onBattery,
            BatteryLifePercent: pct,
            SupportsEcoQosEfficiencyMode: ecoSupported,
            StatusSummary: summary);
    }

    private static bool ProbeEcoQosRuntimeSupport()
    {
        // Windows 11 (build 22000+) and Windows 10 21H2+ support ProcessPowerThrottling (EcoQoS).
        return OperatingSystem.IsWindowsVersionAtLeast(10, 0, 21390);
    }
}
