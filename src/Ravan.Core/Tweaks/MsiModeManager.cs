using System.ComponentModel;
using Microsoft.Win32;

namespace Ravan.Core.Tweaks;

public enum InterruptPriorityLevel
{
    Undefined = 0,
    Low = 1,
    Normal = 2,
    High = 3
}

public sealed class MsiPciDeviceInfo : INotifyPropertyChanged
{
    private bool _msiSupported;
    private InterruptPriorityLevel _interruptPriority;

    public string DeviceName { get; init; } = "";
    public string DeviceClass { get; init; } = "";
    public string PciInstancePath { get; init; } = "";
    public bool SupportsMsiPropertiesKey { get; init; }
    public int MessageNumberLimit { get; init; }

    public bool MsiSupported
    {
        get => _msiSupported;
        set
        {
            if (_msiSupported != value)
            {
                _msiSupported = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MsiSupported)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusDisplay)));
            }
        }
    }

    public InterruptPriorityLevel InterruptPriority
    {
        get => _interruptPriority;
        set
        {
            if (_interruptPriority != value)
            {
                _interruptPriority = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(InterruptPriority)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusDisplay)));
            }
        }
    }

    public string StatusDisplay =>
        $"{(MsiSupported ? "MSI ON" : "Legacy IRQ")} | Priority: {InterruptPriority}";

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Built-in MSI Mode Tool V2 equivalent:
/// Enumerates real PCIe devices under HKLM\SYSTEM\CurrentControlSet\Enum\PCI, reads their
/// Interrupt Management (MSISupported &amp; Affinity Policy DevicePriority), and applies/reverts
/// MSI Mode &amp; High Interrupt Priority with full Registry backup.
/// </summary>
public sealed class MsiModeManager
{
    private const string PciEnumRoot = @"SYSTEM\CurrentControlSet\Enum\PCI";

    private static readonly Dictionary<string, string> ClassGuidToName = new(StringComparer.OrdinalIgnoreCase)
    {
        ["{4d36e968-e325-11ce-bfc1-08002be10318}"] = "Display",
        ["{4d36e972-e325-11ce-bfc1-08002be10318}"] = "Net",
        ["{4d36e97b-e325-11ce-bfc1-08002be10318}"] = "SCSIAdapter",
        ["{4d36e96a-e325-11ce-bfc1-08002be10318}"] = "HDC",
        ["{36fc9e60-c465-11cf-8056-444553540000}"] = "USB",
        ["{4d36e96c-e325-11ce-bfc1-08002be10318}"] = "MEDIA",
        ["{4d36e97d-e325-11ce-bfc1-08002be10318}"] = "System"
    };

    private static readonly HashSet<string> RelevantDeviceClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Display",
        "Net",
        "SCSIAdapter",
        "HDC",
        "USB",
        "MEDIA"
    };

    private readonly TweakBackupStore _backups;

    public MsiModeManager(TweakBackupStore backups)
    {
        _backups = backups;
    }

    public IReadOnlyList<MsiPciDeviceInfo> EnumeratePciDevices()
    {
        var results = new List<MsiPciDeviceInfo>();
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var pciRoot = hklm.OpenSubKey(PciEnumRoot, writable: false);
            if (pciRoot is null)
            {
                return results;
            }

            foreach (var hwId in pciRoot.GetSubKeyNames())
            {
                try
                {
                    using var hwKey = pciRoot.OpenSubKey(hwId, writable: false);
                    if (hwKey is null)
                    {
                        continue;
                    }

                    foreach (var instanceId in hwKey.GetSubKeyNames())
                    {
                        try
                        {
                            using var instKey = hwKey.OpenSubKey(instanceId, writable: false);
                            if (instKey is null)
                            {
                                continue;
                            }

                            var cls = instKey.GetValue("Class") as string ?? "";
                            if (string.IsNullOrWhiteSpace(cls))
                            {
                                var guid = (instKey.GetValue("ClassGUID") as string ?? "").Trim();
                                if (ClassGuidToName.TryGetValue(guid, out var mapped))
                                {
                                    cls = mapped;
                                }
                            }

                            var instanceSubKey = $@"{PciEnumRoot}\{hwId}\{instanceId}";
                            var msiSubKey = $@"{instanceSubKey}\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties";
                            var affSubKey = $@"{instanceSubKey}\Device Parameters\Interrupt Management\Affinity Policy";

                            using var msiKey = hklm.OpenSubKey(msiSubKey, writable: false);
                            using var affKey = hklm.OpenSubKey(affSubKey, writable: false);

                            if (!RelevantDeviceClasses.Contains(cls) && msiKey is null)
                            {
                                continue;
                            }

                            if (string.Equals(cls, "System", StringComparison.OrdinalIgnoreCase)
                                && string.Equals(instKey.GetValue("Service") as string, "HDAudBus", StringComparison.OrdinalIgnoreCase))
                            {
                                cls = "MEDIA";
                            }

                            var friendly = instKey.GetValue("FriendlyName") as string;
                            var desc = instKey.GetValue("DeviceDesc") as string ?? "";
                            var displayName = !string.IsNullOrWhiteSpace(friendly)
                                ? friendly
                                : CleanDeviceDesc(desc, hwId);

                            var msiVal = msiKey?.GetValue("MSISupported");
                            var limitVal = msiKey?.GetValue("MessageNumberLimit");
                            var prioVal = affKey?.GetValue("DevicePriority");

                            results.Add(new MsiPciDeviceInfo
                            {
                                DeviceName = displayName,
                                DeviceClass = string.IsNullOrWhiteSpace(cls) ? "PCI" : cls,
                                PciInstancePath = instanceSubKey,
                                SupportsMsiPropertiesKey = msiKey is not null,
                                MsiSupported = Convert.ToInt32(msiVal ?? 0) == 1,
                                MessageNumberLimit = Convert.ToInt32(limitVal ?? 0),
                                InterruptPriority = Enum.IsDefined(typeof(InterruptPriorityLevel), Convert.ToInt32(prioVal ?? 0))
                                    ? (InterruptPriorityLevel)Convert.ToInt32(prioVal ?? 0)
                                    : InterruptPriorityLevel.Undefined
                            });
                        }
                        catch
                        {
                        }
                    }
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return results
            .OrderByDescending(d => string.Equals(d.DeviceClass, "Display", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(d => string.Equals(d.DeviceClass, "Net", StringComparison.OrdinalIgnoreCase))
            .ThenBy(d => d.DeviceClass, StringComparer.OrdinalIgnoreCase)
            .ThenBy(d => d.DeviceName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public (bool Succeeded, string MessageFa, string MessageEn) ApplyMsiDeviceSettings(
        MsiPciDeviceInfo device,
        bool enableMsi,
        InterruptPriorityLevel priority)
    {
        var msiKey = $@"{device.PciInstancePath}\Device Parameters\Interrupt Management\MessageSignaledInterruptProperties";
        var affKey = $@"{device.PciInstancePath}\Device Parameters\Interrupt Management\Affinity Policy";
        var tweakId = $"msi::{device.PciInstancePath}";

        if (!_backups.BackupAndSetRegistryValue(
                tweakId,
                RegistryHiveKind.LocalMachine,
                msiKey,
                "MSISupported",
                enableMsi ? 1 : 0,
                RegistryValueKind.DWord,
                out var err))
        {
            return (false,
                $"خطا در تنظیم MSI برای {device.DeviceName}: {err}",
                $"Failed to set MSI Mode on {device.DeviceName}: {err}");
        }

        if (priority == InterruptPriorityLevel.Undefined)
        {
            _ = _backups.BackupAndDeleteRegistryValue(tweakId, RegistryHiveKind.LocalMachine, affKey, "DevicePriority", out _);
        }
        else
        {
            _ = _backups.BackupAndSetRegistryValue(
                tweakId,
                RegistryHiveKind.LocalMachine,
                affKey,
                "DevicePriority",
                (int)priority,
                RegistryValueKind.DWord,
                out _);
        }

        device.MsiSupported = enableMsi;
        device.InterruptPriority = priority;

        return (true,
            $"حالت MSI برای «{device.DeviceName}» روی {(enableMsi ? "فعال (ON)" : "غیرفعال")} و اولویت وقفه روی {priority} تنظیم شد (برای اعمال سخت‌افزاری، ریستارت سیستم لازم است).",
            $"Set MSI={(enableMsi ? "ON" : "OFF")} and Interrupt Priority={priority} for '{device.DeviceName}' (reboot required for kernel interrupt table update).");
    }

    public (int AppliedCount, string MessageFa, string MessageEn) OptimizeGpuAndStorageMsiAuto(IEnumerable<MsiPciDeviceInfo> devices)
    {
        var count = 0;
        var lastErr = "";
        foreach (var dev in devices)
        {
            if (dev.DeviceClass is "Display" or "SCSIAdapter" or "Net" or "USB")
            {
                var targetPrio = dev.DeviceClass == "Display"
                    ? InterruptPriorityLevel.High
                    : InterruptPriorityLevel.Normal;
                var res = ApplyMsiDeviceSettings(dev, enableMsi: true, targetPrio);
                if (res.Succeeded)
                {
                    count++;
                }
                else
                {
                    lastErr = res.MessageFa;
                }
            }
        }

        if (count == 0 && !string.IsNullOrEmpty(lastErr))
        {
            return (0, lastErr, "Administrator privileges required for MSI Mode PCIe tweaks.");
        }

        return (count,
            $"حالت MSI و اولویت وقفه برای {count} قطعهٔ کلیدی (گرافیک، NVMe/ذخیره‌ساز، شبکه و USB) با موفقیت بهینه شد (بعد از ریستارت اعمال می‌شود).",
            $"Optimized MSI Mode & interrupt priority on {count} Display/Storage/Network/USB controller(s). Reboot to take effect.");
    }

    private static string CleanDeviceDesc(string desc, string fallbackHwId)
    {
        if (string.IsNullOrWhiteSpace(desc))
        {
            return fallbackHwId;
        }

        var semi = desc.LastIndexOf(';');
        return semi >= 0 && semi < desc.Length - 1
            ? desc[(semi + 1)..].Trim()
            : desc.Trim();
    }
}
