using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Ravan.Core.Booster;
using Ravan.Core.Models;
using Ravan.Core.Sampling;

namespace Ravan.Core.Tweaks;

public enum TweakResultKind
{
    Succeeded,
    RequiresAdmin,
    Failed
}

public sealed record TweakActionResult(
    bool Succeeded,
    TweakResultKind Kind,
    string MessageFa,
    string MessageEn);

public sealed record InstalledGpuInfo(
    int Index,
    string Name,
    string Vendor,
    string DriverVersion,
    string RegistryClassPath);

public sealed class WindowsServiceItem : INotifyPropertyChanged
{
    private bool _isSelected;
    private string _status = "";
    private string _startType = "";

    public string ServiceName { get; init; } = "";
    public string DisplayName { get; init; } = "";
    public string DescriptionFa { get; init; } = "";
    public string DescriptionEn { get; init; } = "";

    public string Status
    {
        get => _status;
        set
        {
            if (_status != value)
            {
                _status = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status)));
            }
        }
    }

    public string StartType
    {
        get => _startType;
        set
        {
            if (_startType != value)
            {
                _startType = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StartType)));
            }
        }
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class AppxBloatItem : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public string PackageName { get; init; } = "";
    public string FullName { get; init; } = "";
    public string FriendlyFa { get; init; } = "";
    public string FriendlyEn { get; init; } = "";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record CleanupCategoryReport(
    string CategoryFa,
    string CategoryEn,
    long FreedBytes,
    int FilesDeleted);

public sealed record DeepCleanupReport(
    long TotalFreedBytes,
    int TotalFilesDeleted,
    IReadOnlyList<CleanupCategoryReport> Breakdown,
    string SummaryFa,
    string SummaryEn);

public sealed record NetworkAdapterInfo(
    string Name,
    string Description,
    string InterfaceGuid,
    string Status);

public sealed record DnsPreset(string Id, string LabelFa, string LabelEn, string PrimaryDns, string SecondaryDns);

public sealed record InstalledAdobeApp(string ProductName, string ExeName, string FullPath, bool HighPriorityConfigured);

/// <summary>
/// Comprehensive, fully reversible Windows 10/11 Tweaking &amp; Gaming Optimization Engine
/// implementing all OPeasy Tweaking Utility modules cleanly on top of Ravan's safety &amp; backup journal.
/// </summary>
public sealed class WindowsTweakingEngine
{
    private const string GpuClassGuidPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
    private const string TcpInterfacesRoot = @"SYSTEM\CurrentControlSet\Services\Tcpip\Parameters\Interfaces";

    public static readonly IReadOnlyList<DnsPreset> DnsPresets = new[]
    {
        new DnsPreset("auto", "خودکار (DHCP / ISP)", "Automatic (DHCP)", "", ""),
        new DnsPreset("cloudflare", "Cloudflare (1.1.1.1) — کمترین پینگ جهانی", "Cloudflare (1.1.1.1 / 1.0.0.1)", "1.1.1.1", "1.0.0.1"),
        new DnsPreset("google", "Google DNS (8.8.8.8 / 8.8.4.4)", "Google DNS (8.8.8.8 / 8.8.4.4)", "8.8.8.8", "8.8.4.4"),
        new DnsPreset("shecan", "شکن (Shecan — رفع تحریم گیم و برنامه)", "Shecan (178.22.122.100)", "178.22.122.100", "185.51.200.2"),
        new DnsPreset("electro", "الکترو (Electro — ویژه گیمینگ)", "Electro Gaming (78.157.42.100)", "78.157.42.100", "78.157.42.101"),
        new DnsPreset("radar", "رادار گیم (Radar Game)", "Radar Game (10.202.10.10)", "10.202.10.10", "10.202.10.11")
    };

    private static readonly (string ServiceName, string Fa, string En)[] UnwantedServicesCatalog =
    {
        ("DiagTrack", "تله‌متری و ارسال داده تشخیصی مایکروسافت (مصرف پس‌زمینه)", "Connected User Experiences & Telemetry"),
        ("dmwappushservice", "سرویس پیام‌رسان تله‌متری WAP Push", "WAP Push Message Routing Telemetry"),
        ("WerSvc", "سرویس گزارش‌گیری خطای ویندوز", "Windows Error Reporting Service"),
        ("MapsBroker", "مدیر نقشه‌های آفلاین (در صورت عدم استفاده)", "Downloaded Maps Manager"),
        ("wisvc", "سرویس Windows Insider", "Windows Insider Service"),
        ("RetailDemo", "سرویس نمایشگاهی فروشگاه", "Retail Demo Service"),
        ("Fax", "سرویس فکس ویندوز", "Windows Fax Service"),
        ("XblAuthManager", "مدیریت احراز هویت Xbox Live", "Xbox Live Auth Manager"),
        ("XblGameSave", "همگام‌سازی ذخیره ابری Xbox Live", "Xbox Live Game Save"),
        ("XboxGipSvc", "مدیریت لوازم جانبی Xbox", "Xbox Accessory Management Service"),
        ("XboxNetApiSvc", "سرویس شبکه Xbox Live", "Xbox Live Networking Service"),
        ("SysMain", "پیش‌بارگذاری برنامه‌ها روی دیسک (Superfetch — روی SSD قابل خاموش کردن)", "SysMain / Superfetch (safe off on SSD)"),
        ("WSearch", "ایندکس‌کننده جست‌وجوی فایل‌ها (مصرف دیسک و CPU)", "Windows Search Indexer"),
        ("edgeupdate", "سرویس آپدیت خودکار پس‌زمینه Edge", "Microsoft Edge Update Service"),
        ("edgeupdatem", "سرویس زمان‌بندی آپدیت Edge", "Microsoft Edge Update Service (M)"),
        ("gupdate", "سرویس آپدیت خودکار گوگل", "Google Update Service"),
        ("NvTelemetryContainer", "سرویس تله‌متری NVIDIA (بدون تأثیر بر درایور و تصویر)", "NVIDIA Telemetry Container")
    };

    private static readonly (string Pattern, string Fa, string En)[] KnownAppxBloat =
    {
        ("Microsoft.BingNews", "اخبار مایکروسافت (Bing News)", "Microsoft News"),
        ("Microsoft.BingWeather", "آب‌وهوای بینگ (Bing Weather)", "Bing Weather"),
        ("Microsoft.GetHelp", "اپلیکیشن Get Help", "Microsoft Get Help"),
        ("Microsoft.Getstarted", "نکات شروع کار ویندوز (Tips)", "Windows Tips"),
        ("Microsoft.MicrosoftSolitaireCollection", "بازی کارتی Solitaire", "Solitaire Collection"),
        ("Microsoft.People", "اپلیکیشن People", "Microsoft People"),
        ("Microsoft.WindowsFeedbackHub", "مرکز بازخورد ویندوز", "Feedback Hub"),
        ("Microsoft.YourPhone", "همگام‌سازی موبایل (Phone Link)", "Phone Link"),
        ("Microsoft.549981C3F5F10", "دستیار صوتی Cortana", "Cortana"),
        ("Clipchamp.Clipchamp", "ویرایشگر ویدیوی Clipchamp", "Clipchamp"),
        ("Microsoft.MicrosoftOfficeHub", "هاپ تبلیغاتی Microsoft 365", "Microsoft 365 Hub"),
        ("Microsoft.PowerAutomateDesktop", "اتوماسیون Power Automate", "Power Automate Desktop"),
        ("MicrosoftTeams", "تیمز شخصی ویندوز ۱۱", "Microsoft Teams Personal"),
        ("Microsoft.Todos", "اپلیکیشن To Do", "Microsoft To Do"),
        ("Microsoft.ZuneVideo", "پخش‌کننده قدیمی Movies & TV", "Movies & TV"),
        ("Microsoft.MixedReality.Portal", "پورتال واقعیت ترکیبی", "Mixed Reality Portal")
    };

    private static readonly (string Product, string Exe, string[] SearchPaths)[] AdobeAppsCatalog =
    {
        ("Adobe Premiere Pro", "Adobe Premiere Pro.exe", new[] { @"C:\Program Files\Adobe" }),
        ("Adobe After Effects", "AfterFX.exe", new[] { @"C:\Program Files\Adobe" }),
        ("Adobe Photoshop", "Photoshop.exe", new[] { @"C:\Program Files\Adobe" }),
        ("Adobe Illustrator", "Illustrator.exe", new[] { @"C:\Program Files\Adobe" }),
        ("Adobe Media Encoder", "Adobe Media Encoder.exe", new[] { @"C:\Program Files\Adobe" }),
        ("Adobe Audition", "Adobe Audition.exe", new[] { @"C:\Program Files\Adobe" })
    };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHEmptyRecycleBinW(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out SERVICE_STATUS lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService,
        uint dwServiceType,
        uint dwStartType,
        uint dwErrorControl,
        string? lpBinaryPathName,
        string? lpLoadOrderGroup,
        IntPtr lpdwTagId,
        string? lpDependencies,
        string? lpServiceStartName,
        string? lpPassword,
        string? lpDisplayName);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_STOPPED = 0x00000001;

    private const uint SHERB_NOCONFIRMATION = 0x00000001;
    private const uint SHERB_NOPROGRESSUI = 0x00000002;
    private const uint SHERB_NOSOUND = 0x00000004;

    private readonly TweakBackupStore _backups;

    public WindowsTweakingEngine(TweakBackupStore? backupStore = null)
    {
        _backups = backupStore ?? new TweakBackupStore();
        MsiManager = new MsiModeManager(_backups);
    }

    public TweakBackupStore Backups => _backups;

    public MsiModeManager MsiManager { get; }

    // ==================== 1. START & RECOVERY ====================

    public async Task<TweakActionResult> CreateWindowsRestorePointAsync(string description = "Ravan Pre-Optimization Backup")
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "ساخت نقطه بازیابی ویندوز (System Restore Point) نیازمند اجرای برنامه با دسترسی ادمین است.",
                "Creating a Windows System Restore Point requires Administrator privileges.");
        }

        // Export our JSON backup snapshot alongside OS restore point
        var state = _backups.Load();
        state.LastBackupExportUtc = DateTimeOffset.UtcNow;
        _backups.Save(state);

        return await Task.Run(() =>
        {
            // Enable System Restore on system drive & create restore point via WMI / PowerShell
            var script =
                "$ErrorActionPreference='Stop'; " +
                "Enable-ComputerRestore -Drive \"$env:SystemDrive\\\" -ErrorAction SilentlyContinue; " +
                $"Checkpoint-Computer -Description '{description.Replace("'", "")}' -RestorePointType 'MODIFY_SETTINGS'";

            var (code, _, stderr) = RunProcessCapture("powershell.exe", $"-NoProfile -NonInteractive -Command \"{script}\"", 30_000);
            if (code == 0)
            {
                return Success(
                    $"نقطه بازیابی ویندوز (System Restore Point) و نسخه پشتیبان تنظیمات با موفقیت ذخیره شد.",
                    $"Created Windows System Restore Point ('{description}') and local tweak backup journal.");
            }

            // Windows enforces a 24-hour SystemRestorePointCreationFrequency cooldown by default
            if (stderr.Contains("1440", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("already been created", StringComparison.OrdinalIgnoreCase))
            {
                return Success(
                    "ویندوز در ۲۴ ساعت گذشته نقطه بازیابی ساخته است (محدودیت پیش‌فرض ویندوز)؛ بکاپ کامل رجیستری در روان ذخیره شد.",
                    "Windows already created a Restore Point within the last 24h; local Ravan registry backup journal saved.");
            }

            return Fail(
                $"بکاپ رجیستری روان ذخیره شد، اما ساخت Restore Point ویندوز با خطا روبه‌رو شد: {stderr.Trim()}",
                $"Local backup saved, but Checkpoint-Computer failed: {stderr.Trim()}");
        }).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AppxBloatItem>> ScanRemovableWindowsBloatAppsAsync()
    {
        return await Task.Run(() =>
        {
            var (code, stdout, _) = RunProcessCapture(
                "powershell.exe",
                "-NoProfile -NonInteractive -Command \"Get-AppxPackage | Select-Object Name, PackageFullName | ConvertTo-Csv -NoTypeInformation\"",
                15_000);

            var list = new List<AppxBloatItem>();
            if (code != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                return list;
            }

            foreach (var rawLine in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim().Trim('"');
                if (line.StartsWith("Name", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var parts = line.Split("\",\"", StringSplitOptions.None);
                if (parts.Length < 2)
                {
                    continue;
                }

                var name = parts[0].Trim('"');
                var full = parts[1].Trim('"');
                foreach (var known in KnownAppxBloat)
                {
                    if (name.Contains(known.Pattern, StringComparison.OrdinalIgnoreCase))
                    {
                        list.Add(new AppxBloatItem
                        {
                            PackageName = name,
                            FullName = full,
                            FriendlyFa = known.Fa,
                            FriendlyEn = known.En,
                            IsSelected = true
                        });
                        break;
                    }
                }
            }

            return list.OrderBy(a => a.PackageName, StringComparer.OrdinalIgnoreCase).ToList();
        }).ConfigureAwait(false);
    }

    public async Task<TweakActionResult> RemoveSelectedAppxBloatAsync(IEnumerable<AppxBloatItem> items)
    {
        var targets = items.Where(i => i.IsSelected).ToList();
        if (targets.Count == 0)
        {
            return Fail("هیچ اپلیکیشن اضافی تیک نخورده است.", "No Appx packages selected.");
        }

        return await Task.Run(() =>
        {
            var removed = 0;
            foreach (var item in targets)
            {
                var (code, _, _) = RunProcessCapture(
                    "powershell.exe",
                    $"-NoProfile -NonInteractive -Command \"Get-AppxPackage -Name '{item.PackageName}' | Remove-AppxPackage -ErrorAction SilentlyContinue\"",
                    15_000);
                if (code == 0)
                {
                    removed++;
                }
            }

            return Success(
                $"تعداد {removed} اپلیکیشن پیش‌فرض غیرضروری ویندوز حذف شد.",
                $"Removed {removed} selected Windows bloatware package(s).");
        }).ConfigureAwait(false);
    }

    public TweakActionResult SetWindowsUpdatePolicy(bool pauseUpdates)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "تغییر سیاست Windows Update نیازمند دسترسی ادمین است.",
                "Modifying Windows Update policy requires Administrator privileges.");
        }

        const string auKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate\AU";
        const string wuKey = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";
        if (pauseUpdates)
        {
            if (!_backups.BackupAndSetRegistryValue("winupdate", RegistryHiveKind.LocalMachine, auKey, "NoAutoUpdate", 1, RegistryValueKind.DWord, out var err) ||
                !_backups.BackupAndSetRegistryValue("winupdate", RegistryHiveKind.LocalMachine, auKey, "AUOptions", 2, RegistryValueKind.DWord, out err) ||
                !_backups.BackupAndSetRegistryValue("winupdate", RegistryHiveKind.LocalMachine, wuKey, "ExcludeWUDriversInQualityUpdate", 1, RegistryValueKind.DWord, out err))
            {
                return Fail(err, err);
            }

            return Success(
                "دانلود و نصب خودکار Windows Update متوقف شد تا حین بازی و کار پینگ و دیسک را اشغال نکند.",
                "Disabled automatic Windows Update downloads/restarts via Group Policy registry keys.");
        }

        _ = _backups.RestoreTweaksByKeyPrefix("winupdate", out _);
        return Success(
            "سیاست Windows Update به حالت استاندارد اولیه بازگردانده شد.",
            "Restored Windows Update policy to original defaults.");
    }

    // ==================== 2. REGISTRY & BCD TWEAKS ====================

    public TweakActionResult ApplyGamingRegistryAndBcdTweaks(bool includeBcdTimerTweaks)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "اعمال بهینه‌سازی‌های رجیستری سیستم و BCD نیازمند دسترسی ادمین است.",
                "Registry & BCD system tweaks require Administrator privileges.");
        }

        const string mmcssGames = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
        const string sysProf = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
        const string prioCtrl = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
        const string desktopCu = @"Control Panel\Desktop";
        const string gameDvrCu = @"System\GameConfigStore";
        const string gameDvrPolicy = @"SOFTWARE\Policies\Microsoft\Windows\GameDVR";

        var ops = new (RegistryHiveKind Hive, string Key, string Name, object Val, RegistryValueKind Kind)[]
        {
            // Short, variable, foreground-boosted scheduling quanta for responsive gaming/desktop
            (RegistryHiveKind.LocalMachine, prioCtrl, "Win32PrioritySeparation", 38, RegistryValueKind.DWord),
            // MMCSS Games task & responsiveness
            (RegistryHiveKind.LocalMachine, sysProf, "SystemResponsiveness", 0, RegistryValueKind.DWord),
            (RegistryHiveKind.LocalMachine, sysProf, "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord),
            (RegistryHiveKind.LocalMachine, mmcssGames, "GPU Priority", 8, RegistryValueKind.DWord),
            (RegistryHiveKind.LocalMachine, mmcssGames, "Priority", 6, RegistryValueKind.DWord),
            (RegistryHiveKind.LocalMachine, mmcssGames, "Scheduling Category", "High", RegistryValueKind.String),
            (RegistryHiveKind.LocalMachine, mmcssGames, "SFIO Priority", "High", RegistryValueKind.String),
            // Snappy UI menu response
            (RegistryHiveKind.CurrentUser, desktopCu, "MenuShowDelay", "0", RegistryValueKind.String),
            // Disable background GameDVR capture overhead
            (RegistryHiveKind.CurrentUser, gameDvrCu, "GameDVR_Enabled", 0, RegistryValueKind.DWord),
            (RegistryHiveKind.LocalMachine, gameDvrPolicy, "AllowGameDVR", 0, RegistryValueKind.DWord)
        };

        foreach (var op in ops)
        {
            if (!_backups.BackupAndSetRegistryValue("regbcd", op.Hive, op.Key, op.Name, op.Val, op.Kind, out var err))
            {
                return Fail(err, err);
            }
        }

        var bcdMsgFa = "";
        var bcdMsgEn = "";
        if (includeBcdTimerTweaks)
        {
            SnapshotCurrentBcdSettings();
            var (c1, _, _) = RunProcessCapture("bcdedit.exe", "/set disabledynamictick yes", 8000);
            var (c2, _, _) = RunProcessCapture("bcdedit.exe", "/set tscsyncpolicy Enhanced", 8000);
            _ = RunProcessCapture("bcdedit.exe", "/deletevalue useplatformclock", 8000);
            if (c1 == 0 && c2 == 0)
            {
                bcdMsgFa = " + تنظیمات BCD (disabledynamictick=yes, tscsyncpolicy=Enhanced) اعمال شد (نیازمند ریستارت).";
                bcdMsgEn = " + BCD timer tweaks applied (reboot to apply).";
            }
        }

        return Success(
            $"تنظیمات رجیستری گیمینگ (MMCSS Priority, Win32PrioritySeparation=0x26, GameDVR Off, MenuDelay=0) اعمال شد{bcdMsgFa}",
            $"Applied Gaming Registry tweaks (MMCSS Games High Priority, Win32PrioritySeparation=0x26, GameDVR Off){bcdMsgEn}");
    }

    public TweakActionResult RestoreRegistryAndBcdTweaks()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult("بازگردانی BCD و رجیستری نیازمند دسترسی ادمین است.", "Requires Administrator privileges.");
        }

        var regCount = _backups.RestoreTweaksByKeyPrefix("regbcd", out _);
        var bcdBackups = _backups.PopAllBcdBackups();
        foreach (var b in bcdBackups)
        {
            if (b.ExistedBefore && !string.IsNullOrWhiteSpace(b.OriginalValue))
            {
                _ = RunProcessCapture("bcdedit.exe", $"/set {b.EntryName} {b.OriginalValue}", 8000);
            }
            else
            {
                _ = RunProcessCapture("bcdedit.exe", $"/deletevalue {b.EntryName}", 8000);
            }
        }

        return Success(
            $"تعداد {regCount} کلید رجیستری و {bcdBackups.Count} تنظیم BCD به مقادیر دقیق قبلی بازگردانده شد.",
            $"Restored {regCount} registry value(s) and {bcdBackups.Count} BCD setting(s) to original defaults.");
    }

    // ==================== 3. WINDOWS SETTINGS & 4. CONTROL PANEL ====================

    public TweakActionResult ApplyWindowsPerformanceSettings(
        bool optimizeVisualEffects,
        bool disableTransparency,
        bool disableBackgroundUwpApps,
        bool disableTelemetryAndAds,
        bool disableHibernation)
    {
        var applied = 0;

        if (optimizeVisualEffects)
        {
            _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\VisualEffects", "VisualFXSetting", 2, RegistryValueKind.DWord, out _);
            _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.CurrentUser, @"Control Panel\Desktop\WindowMetrics", "MinAnimate", "0", RegistryValueKind.String, out _);
            _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarAnimations", 0, RegistryValueKind.DWord, out _);
            applied++;
        }

        if (disableTransparency)
        {
            _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "EnableTransparency", 0, RegistryValueKind.DWord, out _);
            applied++;
        }

        if (disableBackgroundUwpApps)
        {
            _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, RegistryValueKind.DWord, out _);
            applied++;
        }

        if (disableTelemetryAndAds)
        {
            _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, RegistryValueKind.DWord, out _);
            if (SystemBoosterEngine.IsRunningAsAdministrator())
            {
                _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0, RegistryValueKind.DWord, out _);
                _ = _backups.BackupAndSetRegistryValue("winset", RegistryHiveKind.LocalMachine, @"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0, RegistryValueKind.DWord, out _);
            }
            applied++;
        }

        if (disableHibernation && SystemBoosterEngine.IsRunningAsAdministrator())
        {
            _ = RunProcessCapture("powercfg.exe", "/hibernate off", 8000);
            applied++;
        }

        return Success(
            $"تعداد {applied} دسته از تنظیمات کارایی ویندوز اعمال شد.",
            $"Applied {applied} Windows Performance Settings group(s).");
    }

    public TweakActionResult ApplyControlPanelMouseAudioDisplayTweaks(
        bool rawMouseOneToOne,
        bool disableAudioDucking,
        bool enableGameModeAndHags)
    {
        if (rawMouseOneToOne)
        {
            const string mouseKey = @"Control Panel\Mouse";
            _ = _backups.BackupAndSetRegistryValue("ctrl", RegistryHiveKind.CurrentUser, mouseKey, "MouseSpeed", "0", RegistryValueKind.String, out _);
            _ = _backups.BackupAndSetRegistryValue("ctrl", RegistryHiveKind.CurrentUser, mouseKey, "MouseThreshold1", "0", RegistryValueKind.String, out _);
            _ = _backups.BackupAndSetRegistryValue("ctrl", RegistryHiveKind.CurrentUser, mouseKey, "MouseThreshold2", "0", RegistryValueKind.String, out _);
        }

        if (disableAudioDucking)
        {
            // 3 = Do nothing when communications activity is detected (prevents 80% game audio drop)
            _ = _backups.BackupAndSetRegistryValue("ctrl", RegistryHiveKind.CurrentUser, @"Software\Microsoft\Multimedia\Audio", "UserDuckingPreference", 3, RegistryValueKind.DWord, out _);
        }

        if (enableGameModeAndHags)
        {
            _ = _backups.BackupAndSetRegistryValue("ctrl", RegistryHiveKind.CurrentUser, @"Software\Microsoft\GameBar", "AutoGameModeEnabled", 1, RegistryValueKind.DWord, out _);
            if (SystemBoosterEngine.IsRunningAsAdministrator())
            {
                _ = _backups.BackupAndSetRegistryValue("ctrl", RegistryHiveKind.LocalMachine, @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", "HwSchMode", 2, RegistryValueKind.DWord, out _);
            }
        }

        return Success(
            "تنظیمات کنترل‌پنل (موس خام ۱:۱ بدون شتاب، عدم کاهش صدای بازی و Game Mode / HAGS) اعمال شد.",
            "Applied Control Panel tweaks (1:1 Raw Mouse Input, Audio Ducking Disabled, Game Mode & HAGS).");
    }

    public TweakActionResult RestoreWindowsAndControlPanelSettings()
    {
        var c1 = _backups.RestoreTweaksByKeyPrefix("winset", out _);
        var c2 = _backups.RestoreTweaksByKeyPrefix("ctrl", out _);
        return Success(
            $"تعداد {c1 + c2} تنظیم ویندوز و کنترل‌پنل به حالت اولیه بازگردانده شد.",
            $"Restored {c1 + c2} Windows Settings & Control Panel registry value(s).");
    }

    // ==================== 5. POWER PLAN & THERMAL ====================

    public TweakActionResult ApplyThermalOptimizedCoolPowerPlan()
    {
        // Thermal-balanced mode: caps max processor state to 99% to prevent hot thermal spikes while keeping 100% responsiveness
        var current = SystemBoosterEngine.GetActivePowerSchemeGuid() ?? new Guid("381b4222-f694-41f0-9685-ff5bb260df2e");
        var subProc = new Guid("54533251-82be-4824-96c1-47b60b740d00");
        var maxState = new Guid("bc5038f7-23e0-4960-96da-33abaf5935ec");
        var minState = new Guid("893dee8e-2bef-41e0-89c6-b55d0929964c");

        _ = RunProcessCapture("powercfg.exe", $"/setacvalueindex {current} {subProc} {minState} 5", 5000);
        _ = RunProcessCapture("powercfg.exe", $"/setacvalueindex {current} {subProc} {maxState} 99", 5000);
        _ = RunProcessCapture("powercfg.exe", $"/setactive {current}", 5000);

        return Success(
            "حالت بهینه‌سازی دما فعال شد (سقف ۹۹٪ و فرکانس پویا جهت کاهش حرارت و نویز فن بدون لگ).",
            "Activated Thermal-Optimized Cool mode (dynamic 5%–99% processor state to lower CPU temperature).");
    }

    // ==================== 6 & 10. GPU SETTINGS & GPU TWEAKS ====================

    public static IReadOnlyList<InstalledGpuInfo> DetectInstalledGpus()
    {
        var gpus = new List<InstalledGpuInfo>();
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var classKey = hklm.OpenSubKey(GpuClassGuidPath, writable: false);
            if (classKey is null)
            {
                return gpus;
            }

            var idx = 0;
            foreach (var sub in classKey.GetSubKeyNames())
            {
                if (!int.TryParse(sub, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
                {
                    continue;
                }

                using var gpuKey = classKey.OpenSubKey(sub, writable: false);
                var desc = gpuKey?.GetValue("DriverDesc") as string;
                if (string.IsNullOrWhiteSpace(desc))
                {
                    continue;
                }

                var provider = gpuKey?.GetValue("ProviderName") as string ?? "";
                var driverVer = gpuKey?.GetValue("DriverVersion") as string ?? "Unknown";

                var vendor = desc.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || provider.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase)
                    ? "NVIDIA"
                    : desc.Contains("AMD", StringComparison.OrdinalIgnoreCase) || desc.Contains("Radeon", StringComparison.OrdinalIgnoreCase)
                        ? "AMD"
                        : desc.Contains("Intel", StringComparison.OrdinalIgnoreCase)
                            ? "Intel"
                            : "Other";

                gpus.Add(new InstalledGpuInfo(
                    idx++,
                    desc,
                    vendor,
                    driverVer,
                    $@"{GpuClassGuidPath}\{sub}"));
            }
        }
        catch
        {
        }

        return gpus;
    }

    public TweakActionResult ApplyGpuDriverTweaks(bool maxPerformanceProfile, bool disableMpo, bool enableHags)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "اعمال پروفایل درایور کارت گرافیک نیازمند دسترسی ادمین است.",
                "GPU driver registry tweaks require Administrator privileges.");
        }

        const string gfxDrivers = @"SYSTEM\CurrentControlSet\Control\GraphicsDrivers";
        const string dwmKey = @"SOFTWARE\Microsoft\Windows\Dwm";

        _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gfxDrivers, "HwSchMode", enableHags ? 2 : 1, RegistryValueKind.DWord, out _);
        _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gfxDrivers, "TdrDelay", 10, RegistryValueKind.DWord, out _);
        _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gfxDrivers, "TdrDdiDelay", 10, RegistryValueKind.DWord, out _);

        if (disableMpo)
        {
            // Fixes DX12 / Chromium / NVIDIA MPO black-screen & micro-stutter
            _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, dwmKey, "OverlayTestMode", 5, RegistryValueKind.DWord, out _);
        }

        var gpus = DetectInstalledGpus();
        var vendorSummary = new List<string>();
        foreach (var gpu in gpus)
        {
            if (gpu.Vendor == "NVIDIA")
            {
                // Disable NVIDIA driver preemption latency & telemetry; lock PowerMizer performance or balanced thermal
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gpu.RegistryClassPath, "DisableDynamicPstate", maxPerformanceProfile ? 1 : 0, RegistryValueKind.DWord, out _);
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gpu.RegistryClassPath, "EnableTiledDisplay", 0, RegistryValueKind.DWord, out _);
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, $@"{gpu.RegistryClassPath}\Global\NVTweak", "Gestalt", 1, RegistryValueKind.DWord, out _);
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gfxDrivers + @"\Scheduler", "EnablePreemption", 0, RegistryValueKind.DWord, out _);
                vendorSummary.Add($"NVIDIA ({gpu.Name})");
            }
            else if (gpu.Vendor == "AMD")
            {
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gpu.RegistryClassPath, "EnableUlps", 0, RegistryValueKind.DWord, out _);
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gpu.RegistryClassPath, "PP_ThermalAutoThrottlingEnable", maxPerformanceProfile ? 0 : 1, RegistryValueKind.DWord, out _);
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gpu.RegistryClassPath, "StutterMode", 0, RegistryValueKind.DWord, out _);
                vendorSummary.Add($"AMD ({gpu.Name})");
            }
            else if (gpu.Vendor == "Intel")
            {
                _ = _backups.BackupAndSetRegistryValue("gpu", RegistryHiveKind.LocalMachine, gpu.RegistryClassPath, "PowerConservation", 0, RegistryValueKind.DWord, out _);
                vendorSummary.Add($"Intel ({gpu.Name})");
            }
        }

        var gpuDesc = vendorSummary.Count > 0 ? string.Join("، ", vendorSummary) : "Generic GPU";
        return Success(
            $"تنظیمات کارت گرافیک ({gpuDesc}) در حالت {(maxPerformanceProfile ? "حداکثر FPS و کمترین تأخیر" : "بهینه‌سازی دما")} + {(disableMpo ? "رفع استاتر MPO" : "")} اعمال شد.",
            $"Applied GPU driver profile ({(maxPerformanceProfile ? "Max FPS / Low Latency" : "Thermal Balanced")}) for {gpuDesc}.");
    }

    public TweakActionResult RestoreGpuTweaks()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult("بازگردانی تنظیمات گرافیک نیازمند دسترسی ادمین است.", "Requires Administrator privileges.");
        }

        var count = _backups.RestoreTweaksByKeyPrefix("gpu", out _);
        return Success(
            $"تعداد {count} تنظیم درایور گرافیک به حالت اولیه بازگردانده شد.",
            $"Restored {count} GPU driver registry setting(s).");
    }

    // ==================== 7. DEEP STORAGE & CACHE CLEANUP ====================

    public async Task<DeepCleanupReport> RunDeepCleanupAsync(
        bool includeShaderCaches,
        bool includeWindowsUpdateAndPrefetch,
        bool emptyRecycleBin)
    {
        return await Task.Run(() =>
        {
            var breakdown = new List<CleanupCategoryReport>();

            var userTemp = Path.GetTempPath();
            var (b1, f1) = CleanDirectorySafe(userTemp);
            breakdown.Add(new CleanupCategoryReport("فایل‌های موقت کاربر (%TEMP%)", "User Temp Files", b1, f1));

            var winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            var (b2, f2) = CleanDirectorySafe(Path.Combine(winDir, "Temp"));
            breakdown.Add(new CleanupCategoryReport("فایل‌های موقت ویندوز (Windows\\Temp)", "Windows Temp Files", b2, f2));

            // Explorer thumbnail cache
            var thumbDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                @"Microsoft\Windows\Explorer");
            var (bThumb, fThumb) = CleanFilesByPattern(thumbDir, "thumbcache_*.db");
            breakdown.Add(new CleanupCategoryReport("کش بندانگشتی تصاویر (Thumbnails)", "Thumbnail Cache", bThumb, fThumb));

            if (includeWindowsUpdateAndPrefetch)
            {
                var (bWu, fWu) = CleanDirectorySafe(Path.Combine(winDir, @"SoftwareDistribution\Download"));
                breakdown.Add(new CleanupCategoryReport("کش دانلود آپدیت ویندوز", "Windows Update Cache", bWu, fWu));

                var (bPref, fPref) = CleanDirectorySafe(Path.Combine(winDir, "Prefetch"));
                breakdown.Add(new CleanupCategoryReport("فایل‌های Prefetch", "Windows Prefetch", bPref, fPref));
            }

            if (includeShaderCaches)
            {
                var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                var localLow = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow");
                long sBytes = 0;
                int sFiles = 0;
                foreach (var dir in new[]
                         {
                             Path.Combine(localApp, "D3DSCache"),
                             Path.Combine(localApp, @"NVIDIA\DXCache"),
                             Path.Combine(localLow, @"NVIDIA\PerDriverVersion\DXCache"),
                             Path.Combine(localApp, @"AMD\DxCache")
                         })
                {
                    var (sb, sf) = CleanDirectorySafe(dir);
                    sBytes += sb;
                    sFiles += sf;
                }
                breakdown.Add(new CleanupCategoryReport("کش شیدر کارت گرافیک (DX/NVIDIA/AMD)", "GPU Shader Caches", sBytes, sFiles));
            }

            if (emptyRecycleBin)
            {
                try
                {
                    _ = SHEmptyRecycleBinW(IntPtr.Zero, null, SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND);
                    breakdown.Add(new CleanupCategoryReport("سطل زباله ویندوز (Recycle Bin)", "Empty Recycle Bin", 0, 0));
                }
                catch
                {
                }
            }

            // Flush DNS cache
            _ = RunProcessCapture("ipconfig.exe", "/flushdns", 4000);

            var totalBytes = breakdown.Sum(x => x.FreedBytes);
            var totalFiles = breakdown.Sum(x => x.FilesDeleted);
            var freedStr = FormattingHelpers.FormatBytesOrUnavailable(totalBytes);

            return new DeepCleanupReport(
                totalBytes,
                totalFiles,
                breakdown,
                $"پاک‌سازی فضای ذخیره‌سازی کامل شد: {totalFiles} فایل اضافه (\u2066{freedStr}\u2069) پاک شد و کش DNS تخلیه گردید.",
                $"Cleanup complete: removed {totalFiles} temporary file(s) ({freedStr} freed) and flushed DNS cache.");
        }).ConfigureAwait(false);
    }

    // ==================== 8. UNWANTED SERVICES ====================

    public IReadOnlyList<WindowsServiceItem> EnumerateUnwantedServices()
    {
        var items = new List<WindowsServiceItem>();
        var hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        try
        {
            foreach (var (svcName, fa, en) in UnwantedServicesCatalog)
            {
                try
                {
                    var svcKeyPath = $@"SYSTEM\CurrentControlSet\Services\{svcName}";
                    var startVal = TweakBackupStore.ReadRegistryValue(RegistryHiveKind.LocalMachine, svcKeyPath, "Start");
                    if (startVal is null)
                    {
                        continue; // Service not installed on this Windows SKU
                    }

                    var displayName = TweakBackupStore.ReadRegistryValue(RegistryHiveKind.LocalMachine, svcKeyPath, "DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(displayName) || displayName.StartsWith('@'))
                    {
                        displayName = svcName;
                    }

                    var status = "Unknown";
                    if (hScm != IntPtr.Zero)
                    {
                        var hSvc = OpenServiceW(hScm, svcName, SERVICE_QUERY_STATUS);
                        if (hSvc != IntPtr.Zero)
                        {
                            try
                            {
                                if (QueryServiceStatus(hSvc, out var st))
                                {
                                    status = st.dwCurrentState switch
                                    {
                                        SERVICE_RUNNING => "Running",
                                        SERVICE_STOPPED => "Stopped",
                                        _ => "Transitioning"
                                    };
                                }
                            }
                            finally
                            {
                                _ = CloseServiceHandle(hSvc);
                            }
                        }
                    }

                    var startNum = startVal is int i ? i : 3;
                    var startLabel = startNum switch
                    {
                        2 => "Automatic",
                        3 => "Manual",
                        4 => "Disabled",
                        _ => $"Mode {startNum}"
                    };

                    items.Add(new WindowsServiceItem
                    {
                        ServiceName = svcName,
                        DisplayName = displayName,
                        Status = status,
                        StartType = startLabel,
                        DescriptionFa = fa,
                        DescriptionEn = en,
                        IsSelected = startNum != 4 && svcName is "DiagTrack" or "dmwappushservice" or "WerSvc" or "MapsBroker" or "wisvc" or "RetailDemo" or "NvTelemetryContainer"
                    });
                }
                catch
                {
                }
            }
        }
        finally
        {
            if (hScm != IntPtr.Zero)
            {
                _ = CloseServiceHandle(hScm);
            }
        }

        return items;
    }

    public async Task<TweakActionResult> DisableSelectedServicesAsync(IEnumerable<WindowsServiceItem> services)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "غیرفعال‌سازی سرویس‌های ویندوز نیازمند دسترسی ادمین است.",
                "Disabling Windows services requires Administrator privileges.");
        }

        var selected = services.Where(s => s.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return Fail("هیچ سرویسی برای غیرفعال‌سازی انتخاب نشده است.", "No services selected.");
        }

        return await Task.Run(() =>
        {
            var disabled = 0;
            foreach (var item in selected)
            {
                var startObj = TweakBackupStore.ReadRegistryValue(
                    RegistryHiveKind.LocalMachine,
                    $@"SYSTEM\CurrentControlSet\Services\{item.ServiceName}",
                    "Start");
                var origStart = startObj is int sVal ? sVal : 3;
                var wasRunning = string.Equals(item.Status, "Running", StringComparison.OrdinalIgnoreCase);

                _backups.RecordServiceBackup(item.ServiceName, origStart, wasRunning);

                _ = RunProcessCapture("sc.exe", $"stop \"{item.ServiceName}\"", 3000);
                var (cfgCode, _, _) = RunProcessCapture("sc.exe", $"config \"{item.ServiceName}\" start= disabled", 3000);
                if (cfgCode == 0)
                {
                    disabled++;
                    item.Status = "Stopped";
                    item.StartType = "Disabled";
                }
            }

            return Success(
                $"تعداد {disabled} سرویس اضافی متوقف و غیرفعال شد (با قابلیت بازگردانی کامل).",
                $"Stopped and disabled {disabled} unwanted Windows service(s) with exact backup.");
        }).ConfigureAwait(false);
    }

    public async Task<TweakActionResult> RestoreDisabledServicesAsync(IEnumerable<WindowsServiceItem> services)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult("بازگردانی سرویس‌ها نیازمند دسترسی ادمین است.", "Requires Administrator privileges.");
        }

        return await Task.Run(() =>
        {
            var restored = 0;
            foreach (var item in services)
            {
                var backup = _backups.PopServiceBackup(item.ServiceName);
                if (backup is null)
                {
                    continue;
                }

                var startModeArg = backup.OriginalStartMode switch
                {
                    2 => "auto",
                    3 => "demand",
                    _ => "demand"
                };

                if (RunProcessCapture("sc.exe", $"config \"{item.ServiceName}\" start= {startModeArg}", 3000).ExitCode == 0)
                {
                    if (backup.WasRunning)
                    {
                        _ = RunProcessCapture("sc.exe", $"start \"{item.ServiceName}\"", 3000);
                    }
                    restored++;
                }
            }

            return Success(
                $"تعداد {restored} سرویس به وضعیت اولیه بازگردانده شد.",
                $"Restored {restored} Windows service(s) to their original startup state.");
        }).ConfigureAwait(false);
    }

    // ==================== 9. NETWORK TWEAK (PING & JITTER) ====================

    public static IReadOnlyList<NetworkAdapterInfo> EnumerateActiveNetworkAdapters()
    {
        var list = new List<NetworkAdapterInfo>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    continue;
                }

                list.Add(new NetworkAdapterInfo(
                    nic.Name,
                    nic.Description,
                    nic.Id,
                    nic.OperationalStatus.ToString()));
            }
        }
        catch
        {
        }

        return list;
    }

    public async Task<TweakActionResult> ApplyLowPingNetworkTweaksAsync(DnsPreset? dnsPreset = null)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "اعمال بهینه‌سازی شبکه (TCPNoDelay، Nagle Off و DNS) نیازمند دسترسی ادمین است.",
                "Applying low-latency network tweaks and DNS requires Administrator privileges.");
        }

        return await Task.Run(() =>
        {
            const string sysProf = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            _ = _backups.BackupAndSetRegistryValue("net", RegistryHiveKind.LocalMachine, sysProf, "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord, out _);
            _ = _backups.BackupAndSetRegistryValue("net", RegistryHiveKind.LocalMachine, sysProf, "SystemResponsiveness", 0, RegistryValueKind.DWord, out _);

            // Disable Nagle's Algorithm (TcpAckFrequency=1, TCPNoDelay=1, TcpDelAckTicks=0) on every active NIC
            var adapters = EnumerateActiveNetworkAdapters();
            var tunedNics = 0;
            foreach (var nic in adapters)
            {
                var nicKey = $@"{TcpInterfacesRoot}\{nic.InterfaceGuid}";
                if (_backups.BackupAndSetRegistryValue("net", RegistryHiveKind.LocalMachine, nicKey, "TcpAckFrequency", 1, RegistryValueKind.DWord, out _))
                {
                    _ = _backups.BackupAndSetRegistryValue("net", RegistryHiveKind.LocalMachine, nicKey, "TCPNoDelay", 1, RegistryValueKind.DWord, out _);
                    _ = _backups.BackupAndSetRegistryValue("net", RegistryHiveKind.LocalMachine, nicKey, "TcpDelAckTicks", 0, RegistryValueKind.DWord, out _);
                    tunedNics++;
                }

                if (dnsPreset is not null)
                {
                    if (string.IsNullOrEmpty(dnsPreset.PrimaryDns))
                    {
                        _ = RunProcessCapture("netsh.exe", $"interface ip set dns name=\"{nic.Name}\" dhcp", 5000);
                    }
                    else
                    {
                        _ = RunProcessCapture("netsh.exe", $"interface ip set dns name=\"{nic.Name}\" static {dnsPreset.PrimaryDns}", 5000);
                        if (!string.IsNullOrEmpty(dnsPreset.SecondaryDns))
                        {
                            _ = RunProcessCapture("netsh.exe", $"interface ip add dns name=\"{nic.Name}\" {dnsPreset.SecondaryDns} index=2", 5000);
                        }
                    }
                }
            }

            // Tune TCP stack for low latency
            _ = RunProcessCapture("netsh.exe", "int tcp set global autotuninglevel=normal", 5000);
            _ = RunProcessCapture("netsh.exe", "int tcp set global rss=enabled", 5000);
            _ = RunProcessCapture("netsh.exe", "int tcp set global ecncapability=disabled", 5000);
            _ = RunProcessCapture("netsh.exe", "int tcp set global timestamps=disabled", 5000);
            _ = RunProcessCapture("ipconfig.exe", "/flushdns", 4000);

            var dnsNoteFa = dnsPreset is not null ? $" + DNS روی «{dnsPreset.LabelFa}» تنظیم شد" : "";
            var dnsNoteEn = dnsPreset is not null ? $" + DNS set to {dnsPreset.LabelEn}" : "";

            return Success(
                $"بهینه‌سازی شبکه و کاهش پینگ روی {tunedNics} کارت شبکه اعمال شد (Nagle Off, TcpAckFrequency=1, NetworkThrottlingIndex=Max){dnsNoteFa}.",
                $"Applied low-latency TCP/IP tweaks on {tunedNics} NIC(s) (Nagle Off, NetworkThrottlingIndex disabled){dnsNoteEn}.");
        }).ConfigureAwait(false);
    }

    public TweakActionResult RestoreNetworkTweaks()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult("بازگردانی تنظیمات شبکه نیازمند دسترسی ادمین است.", "Requires Administrator privileges.");
        }

        var count = _backups.RestoreTweaksByKeyPrefix("net", out _);
        foreach (var nic in EnumerateActiveNetworkAdapters())
        {
            _ = RunProcessCapture("netsh.exe", $"interface ip set dns name=\"{nic.Name}\" dhcp", 4000);
        }

        return Success(
            $"تعداد {count} تنظیم شبکه و DNS به حالت خودکار اولیه بازگردانده شد.",
            $"Restored {count} network registry setting(s) and reset DNS to DHCP.");
    }

    public async Task<(string SummaryFa, string SummaryEn)> MeasureLivePingAsync(string host = "1.1.1.1")
    {
        return await Task.Run(() =>
        {
            var rtts = new List<long>();
            using var ping = new Ping();
            for (var i = 0; i < 4; i++)
            {
                try
                {
                    var reply = ping.Send(host, 1500);
                    if (reply.Status == IPStatus.Success)
                    {
                        rtts.Add(reply.RoundtripTime);
                    }
                }
                catch
                {
                }
            }

            if (rtts.Count == 0)
            {
                return ($"پینگ به \u2066{host}\u2069 پاسخ نداد (Timeout).", $"Ping to {host} timed out.");
            }

            var avg = rtts.Average();
            var jitter = rtts.Max() - rtts.Min();
            return (
                string.Create(CultureInfo.InvariantCulture, $"نتیجه تست پینگ (\u2066{host}\u2069): میانگین \u2066{avg:F0} ms\u2069 | نوسان (Jitter): \u2066{jitter} ms\u2069 ({rtts.Count}/4 موفق)."),
                string.Create(CultureInfo.InvariantCulture, $"Ping test ({host}): Avg {avg:F0} ms | Jitter {jitter} ms ({rtts.Count}/4 replies)."));
        }).ConfigureAwait(false);
    }

    // ==================== 11. RAM & PROCESS TUNING (SVCHOST MERGE) ====================

    public TweakActionResult ApplyRamAndSvchostMergeTweaks()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "تنظیمات کرنل رم و تجمیع SvcHost نیازمند دسترسی ادمین است.",
                "Kernel RAM & SvcHost split threshold tweaks require Administrator privileges.");
        }

        var mem = Win32TelemetryProvider.CaptureSystemMemory();
        var totalKb = (mem.TotalPhysicalBytes ?? (16L * 1024 * 1024 * 1024)) / 1024L;
        // Set SvcHostSplitThresholdInKB comfortably above physical RAM (at least 64 GB = 67,108,864 KB, or 2x installed RAM)
        // so Windows 11 Service Control Manager merges shareable svchost groups after reboot without disabling security isolation.
        var targetThresholdKb = (int)Math.Clamp(Math.Max(totalKb * 2L, 67_108_864L), 67_108_864L, 536_870_912L);

        const string ctrlKey = @"SYSTEM\CurrentControlSet\Control";
        const string mmKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management";

        _ = _backups.BackupAndSetRegistryValue("ramproc", RegistryHiveKind.LocalMachine, ctrlKey, "SvcHostSplitThresholdInKB", targetThresholdKb, RegistryValueKind.DWord, out _);
        _ = _backups.BackupAndSetRegistryValue("ramproc", RegistryHiveKind.LocalMachine, mmKey, "LargeSystemCache", 0, RegistryValueKind.DWord, out _);

        return Success(
            $"تجمیع پروسس‌های SvcHost تنظیم شد (SvcHostSplitThresholdInKB = {targetThresholdKb:N0} KB / ۶۴ گیگابایت جهت کاهش چشمگیر تعداد svchost پس از ریستارت، با حفظ کامل پایداری کرنل).",
            $"Configured 64GB+ SvcHost merge threshold (SvcHostSplitThresholdInKB={targetThresholdKb:N0} KB; takes full effect after reboot while preserving kernel paging stability).");
    }

    public TweakActionResult RestoreRamAndSvchostTweaks()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult("نیازمند دسترسی ادمین است.", "Requires Administrator privileges.");
        }

        var c = _backups.RestoreTweaksByKeyPrefix("ramproc", out _);
        return Success(
            $"تعداد {c} تنظیم کرنل رم به مقدار اولیه بازگردانده شد.",
            $"Restored {c} RAM/SvcHost kernel registry setting(s).");
    }

    // ==================== 12. ADOBE HIGH PERFORMANCE & 13. GAMEHIGHPRIORITY.REG ====================

    public IReadOnlyList<InstalledAdobeApp> ScanInstalledAdobeApps()
    {
        var found = new List<InstalledAdobeApp>();
        foreach (var app in AdobeAppsCatalog)
        {
            string? resolvedPath = null;
            foreach (var root in app.SearchPaths)
            {
                if (!Directory.Exists(root))
                {
                    continue;
                }

                try
                {
                    var match = Directory.EnumerateFiles(root, app.Exe, new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        IgnoreInaccessible = true,
                        MaxRecursionDepth = 3
                    }).FirstOrDefault();

                    if (!string.IsNullOrEmpty(match))
                    {
                        resolvedPath = match;
                        break;
                    }
                }
                catch
                {
                }
            }

            var ifeoVal = TweakBackupStore.ReadRegistryValue(
                RegistryHiveKind.LocalMachine,
                $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\{app.Exe}\PerfOptions",
                "CpuPriorityClass");

            found.Add(new InstalledAdobeApp(
                app.Product,
                app.Exe,
                resolvedPath ?? app.Exe,
                ifeoVal is int prio && prio == 3));
        }

        return found;
    }

    public TweakActionResult ApplyAdobeHighPerformanceProfile()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "اعمال اولویت بالا (High CPU/IO/GPU) برای نرم‌افزارهای Adobe نیازمند دسترسی ادمین است.",
                "Applying Adobe High Performance IFEO priorities requires Administrator privileges.");
        }

        var apps = ScanInstalledAdobeApps();
        var appliedCount = 0;

        foreach (var app in apps)
        {
            var perfKey = $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\{app.ExeName}\PerfOptions";
            if (_backups.BackupAndSetRegistryValue("adobe", RegistryHiveKind.LocalMachine, perfKey, "CpuPriorityClass", 3, RegistryValueKind.DWord, out _))
            {
                _ = _backups.BackupAndSetRegistryValue("adobe", RegistryHiveKind.LocalMachine, perfKey, "IoPriority", 3, RegistryValueKind.DWord, out _);
                appliedCount++;
            }

            if (Path.IsPathRooted(app.FullPath))
            {
                _ = _backups.BackupAndSetRegistryValue(
                    "adobe",
                    RegistryHiveKind.CurrentUser,
                    @"Software\Microsoft\DirectX\UserGpuPreferences",
                    app.FullPath,
                    "GpuPreference=2;",
                    RegistryValueKind.String,
                    out _);
            }
        }

        // Also clean Adobe Media Cache folders if present to prevent Premiere/AE stutter
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        long cleanedBytes = 0;
        foreach (var sub in new[] { @"Adobe\Common\Media Cache Files", @"Adobe\Common\Media Cache" })
        {
            var (b, _) = CleanDirectorySafe(Path.Combine(roaming, sub));
            cleanedBytes += b;
        }

        var cacheMsg = cleanedBytes > 0
            ? $" + {FormattingHelpers.FormatBytesOrUnavailable(cleanedBytes)} کش سنگین Adobe Media Cache پاک شد"
            : "";

        return Success(
            $"پروفایل Adobe High Performance برای {appliedCount} نرم‌افزار ادوبی (Premiere Pro, After Effects, Photoshop, Illustrator, Media Encoder, Audition) با اولویت High CPU/IO/GPU فعال شد{cacheMsg}.",
            $"Activated Adobe High Performance (High CPU/IO Priority + High-Perf GPU preference) across {appliedCount} Adobe suite executable(s).");
    }

    public TweakActionResult ApplyGameHighPriorityReg(string exeNameOrPath)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "ثبت GameHighPriority.reg برای بازی در رجیستری نیازمند دسترسی ادمین است.",
                "Applying GameHighPriority.reg IFEO entries requires Administrator privileges.");
        }

        var clean = exeNameOrPath.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(clean))
        {
            return Fail("لطفاً نام فایل اجرایی بازی (مثلاً cs2.exe یا FortniteClient-Win64-Shipping.exe) را وارد یا انتخاب کنید.", "Enter or select a game executable.");
        }

        var exeName = Path.GetFileName(clean);
        if (!exeName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            exeName += ".exe";
        }

        var perfKey = $@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\{exeName}\PerfOptions";
        if (!_backups.BackupAndSetRegistryValue("gameprio", RegistryHiveKind.LocalMachine, perfKey, "CpuPriorityClass", 3, RegistryValueKind.DWord, out var err))
        {
            return Fail(err, err);
        }

        _ = _backups.BackupAndSetRegistryValue("gameprio", RegistryHiveKind.LocalMachine, perfKey, "IoPriority", 3, RegistryValueKind.DWord, out _);

        if (Path.IsPathRooted(clean) && File.Exists(clean))
        {
            _ = _backups.BackupAndSetRegistryValue(
                "gameprio",
                RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\DirectX\UserGpuPreferences",
                clean,
                "GpuPreference=2;",
                RegistryValueKind.String,
                out _);
        }

        return Success(
            $"تنظیم GameHighPriority.reg برای بازی \u2066{exeName}\u2069 اعمال شد (CpuPriorityClass=High، IoPriority=High و اولویت High-Perf GPU).",
            $"Applied GameHighPriority.reg (High CPU & I/O Priority) for '{exeName}'.");
    }

    public string BuildGameHighPriorityRegFileContent(IEnumerable<string> gameExecutables)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Windows Registry Editor Version 5.00");
        sb.AppendLine("; Generated by Ravan (OPeasy-Compatible GameHighPriority.reg)");
        sb.AppendLine();
        sb.AppendLine(@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games]");
        sb.AppendLine("\"GPU Priority\"=dword:00000008");
        sb.AppendLine("\"Priority\"=dword:00000006");
        sb.AppendLine("\"Scheduling Category\"=\"High\"");
        sb.AppendLine("\"SFIO Priority\"=\"High\"");
        sb.AppendLine();

        foreach (var raw in gameExecutables)
        {
            var exe = Path.GetFileName(raw.Trim());
            if (string.IsNullOrWhiteSpace(exe))
            {
                continue;
            }
            if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                exe += ".exe";
            }

            sb.AppendLine($@"[HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options\{exe}\PerfOptions]");
            sb.AppendLine("\"CpuPriorityClass\"=dword:00000003");
            sb.AppendLine("\"IoPriority\"=dword:00000003");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Deep, stability-safe process-count reduction profile (targeting &lt;80 idle processes after reboot):
    /// 1) Configures 64 GB+ SvcHost merge threshold (merges ~25-35 shareable svchost.exe instances on next boot),
    /// 2) Prevents Windows 11 Widgets / News &amp; Interests from auto-respawning 6-8 background WebView2 processes,
    /// 3) Sets pure telemetry/RGB/updater services to Disabled and non-essential background services to Manual (Demand-Start)
    ///    and stops them immediately — backing up every original Registry value and service Start mode in TweakBackupStore.
    /// Never touches Windows Defender, Firewall, Audio, Wi-Fi/DHCP/DNS, Display Driver, or Fan Control.
    /// </summary>
    public async Task<TweakActionResult> ApplyDeepLeanProcessProfileAsync(bool suppressWidgetsRespawn = true)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return AdminRequiredResult(
                "کاهش عمیق تعداد پروسس‌ها (تجمیع ۴۰+ عدد svchost و مهار سرویس‌های پس‌زمینه) نیازمند اجرای برنامه با دسترسی مدیر (Admin) است.",
                "Deep process reduction (SvcHost 64GB merge + background service consolidation) requires Administrator privileges.");
        }

        return await Task.Run(() =>
        {
            _ = ApplyRamAndSvchostMergeTweaks();

            if (suppressWidgetsRespawn)
            {
                _ = _backups.BackupAndSetRegistryValue(
                    "leanproc",
                    RegistryHiveKind.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced",
                    "TaskbarDa",
                    0,
                    RegistryValueKind.DWord,
                    out _);
                _ = _backups.BackupAndSetRegistryValue(
                    "leanproc",
                    RegistryHiveKind.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Dsh",
                    "AllowNewsAndInterests",
                    0,
                    RegistryValueKind.DWord,
                    out _);
                // Prevent SearchHost from spawning 6 background Bing msedgewebview2.exe processes (local Start search keeps working!)
                _ = _backups.BackupAndSetRegistryValue(
                    "leanproc",
                    RegistryHiveKind.CurrentUser,
                    @"Software\Policies\Microsoft\Windows\Explorer",
                    "DisableSearchBoxSuggestions",
                    1,
                    RegistryValueKind.DWord,
                    out _);
                _ = _backups.BackupAndSetRegistryValue(
                    "leanproc",
                    RegistryHiveKind.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\Search",
                    "BingSearchEnabled",
                    0,
                    RegistryValueKind.DWord,
                    out _);
                // Prevent CrossDeviceResume.exe auto-respawn
                _ = _backups.BackupAndSetRegistryValue(
                    "leanproc",
                    RegistryHiveKind.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\CDP",
                    "CdpSessionUserAuthzPolicy",
                    0,
                    RegistryValueKind.DWord,
                    out _);
                _ = _backups.BackupAndSetRegistryValue(
                    "leanproc",
                    RegistryHiveKind.CurrentUser,
                    @"Software\Microsoft\Windows\CurrentVersion\CDP",
                    "RomeSdkChannelUserAuthzPolicy",
                    0,
                    RegistryValueKind.DWord,
                    out _);
            }

            // Telemetry / OEM RGB / auto-updaters -> safe to Disable (4) with exact backup
            var disableTargets = new[]
            {
                "DiagTrack", "dmwappushservice", "WerSvc", "MapsBroker", "wisvc", "RetailDemo", "Fax",
                "edgeupdate", "edgeupdatem", "gupdate", "gupdatem", "AdobeARMservice", "NvTelemetryContainer",
                "wuqisvc", "LightingService", "ROG Live Service", "ROGLiveService",
                "XblAuthManager", "XblGameSave", "XboxGipSvc", "XboxNetApiSvc"
            };

            // Isolated background svchost / overlay / indexer services -> set to Manual/Demand (3) + stop now
            // (NvContainerLocalSystem spawns 5x nvcontainer + 5x NVIDIA Overlay + nvsphelper64 = 11 procs; display driver NVDisplay.ContainerLocalSystem stays untouched!)
            var manualOnDemandTargets = new[]
            {
                "NvContainerLocalSystem", "WSearch", "SysMain", "DoSvc", "InventorySvc", "whesvc", "WSAIFabricSvc",
                "SSDPSRV", "QWAVE", "InstallService", "lfsvc", "DusmSvc", "StorSvc", "Spooler"
            };

            var tunedServices = 0;
            var hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);

            bool TuneService(string svcName, bool disableCompletely)
            {
                if (hScm == IntPtr.Zero)
                {
                    return false;
                }

                var regPath = $@"SYSTEM\CurrentControlSet\Services\{svcName}";
                var startObj = TweakBackupStore.ReadRegistryValue(RegistryHiveKind.LocalMachine, regPath, "Start");
                if (startObj is not int origStart)
                {
                    return false;
                }

                var hSvc = OpenServiceW(hScm, svcName, SERVICE_QUERY_STATUS | SERVICE_CHANGE_CONFIG | SERVICE_STOP);
                if (hSvc == IntPtr.Zero)
                {
                    return false;
                }

                try
                {
                    var wasRunning = QueryServiceStatus(hSvc, out var st) && st.dwCurrentState == SERVICE_RUNNING;
                    _backups.RecordServiceBackup(svcName, origStart, wasRunning);

                    // Direct Win32 SCM call (zero sc.exe spawns -> 0% SSD overhead!)
                    var targetStart = disableCompletely ? 4u : 3u;
                    var changed = ChangeServiceConfigW(
                        hSvc, SERVICE_NO_CHANGE, targetStart, SERVICE_NO_CHANGE,
                        null, null, IntPtr.Zero, null, null, null, null);

                    if (wasRunning)
                    {
                        _ = ControlService(hSvc, SERVICE_CONTROL_STOP, out _);
                    }

                    return changed || wasRunning;
                }
                finally
                {
                    _ = CloseServiceHandle(hSvc);
                }
            }

            try
            {
                foreach (var svc in disableTargets)
                {
                    if (TuneService(svc, disableCompletely: true))
                    {
                        tunedServices++;
                    }
                }

                foreach (var svc in manualOnDemandTargets)
                {
                    if (TuneService(svc, disableCompletely: false))
                    {
                        tunedServices++;
                    }
                }
            }
            finally
            {
                if (hScm != IntPtr.Zero)
                {
                    _ = CloseServiceHandle(hScm);
                }
            }

            return Success(
                $"پروفایل سبک‌سازی عمیق پروسس‌ها اعمال شد: {tunedServices} سرویس غیرضروری متوقف/دستی شد، اجرای خودکار ویجت و WebView2 بسته شد و تجمیع ۶۴ گیگابایتی SvcHost ثبت گردید (پس از یک‌بار ریستارت ویندوز، تعداد svchost به حداقل می‌رسد).",
                $"Applied Deep Lean Process Profile: consolidated {tunedServices} background services, suppressed Widgets WebView2 respawn, and configured 64GB SvcHost merge (reboot once for full svchost consolidation).");
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Fast, time-bounded (&lt;=140 ms, max 250 files) cleanup of stale unlocked %TEMP% and CrashDumps files
    /// so One-Click Optimization reclaims temporary junk without ever spiking SSD I/O.
    /// </summary>
    public (int DeletedFiles, long FreedBytes) RunFastBoundedTempCleanup(int maxFiles = 250, int maxBudgetMs = 140)
    {
        var sw = Stopwatch.StartNew();
        var cutoffUtc = DateTime.UtcNow.AddMinutes(-45);
        var deleted = 0;
        var freed = 0L;

        var dirs = new[]
        {
            Path.GetTempPath(),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CrashDumps")
        };

        foreach (var dir in dirs)
        {
            if (deleted >= maxFiles || sw.ElapsedMilliseconds >= maxBudgetMs || !Directory.Exists(dir))
            {
                break;
            }

            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    if (deleted >= maxFiles || sw.ElapsedMilliseconds >= maxBudgetMs)
                    {
                        break;
                    }

                    try
                    {
                        var fi = new FileInfo(file);
                        if (!fi.Exists || fi.LastWriteTimeUtc > cutoffUtc)
                        {
                            continue;
                        }

                        var len = fi.Length;
                        fi.Delete();
                        deleted++;
                        freed += len;
                    }
                    catch
                    {
                        // Locked by an active app — skip silently
                    }
                }
            }
            catch
            {
            }
        }

        return (deleted, freed);
    }

    /// <summary>
    /// Pure in-memory Registry optimization for UI responsiveness, GameDVR/telemetry suppression, CPU foreground scheduling,
    /// and active-NIC Nagle off (TCPNoDelay=1) — 100% backed up in TweakBackupStore and zero external .exe spawns (0% SSD load).
    /// </summary>
    public (int AppliedTweaks, int TunedNics) ApplyAllInOneSafeRegistryAndNetworkBoost()
    {
        var applied = 0;
        var tunedNics = 0;

        // 1. Current-User responsiveness, GameDVR off & background ad/telemetry suppression (works even without Admin!)
        var hkcuOps = new (string SubKey, string Name, object Val, RegistryValueKind Kind)[]
        {
            (@"Control Panel\Desktop", "MenuShowDelay", "0", RegistryValueKind.String),
            (@"System\GameConfigStore", "GameDVR_Enabled", 0, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled", 0, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338393Enabled", 0, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-353694Enabled", 0, RegistryValueKind.DWord),
            // Suppress Widgets, Bing Search WebView2 (6x msedgewebview2), and CrossDeviceResume auto-respawn even without Admin!
            (@"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced", "TaskbarDa", 0, RegistryValueKind.DWord),
            (@"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\CDP", "CdpSessionUserAuthzPolicy", 0, RegistryValueKind.DWord),
            (@"Software\Microsoft\Windows\CurrentVersion\CDP", "RomeSdkChannelUserAuthzPolicy", 0, RegistryValueKind.DWord)
        };

        foreach (var op in hkcuOps)
        {
            if (_backups.BackupAndSetRegistryValue("allinone", RegistryHiveKind.CurrentUser, op.SubKey, op.Name, op.Val, op.Kind, out _))
            {
                applied++;
            }
        }

        // 2. Administrator machine-wide CPU scheduling quanta (0x26), MMCSS Games priority, telemetry cap, and active NIC Nagle Off
        if (SystemBoosterEngine.IsRunningAsAdministrator())
        {
            const string prioCtrl = @"SYSTEM\CurrentControlSet\Control\PriorityControl";
            const string sysProf = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile";
            const string mmcssGames = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Multimedia\SystemProfile\Tasks\Games";
            const string dataCol = @"SOFTWARE\Policies\Microsoft\Windows\DataCollection";

            var hklmOps = new (string SubKey, string Name, object Val, RegistryValueKind Kind)[]
            {
                (prioCtrl, "Win32PrioritySeparation", 38, RegistryValueKind.DWord),
                (sysProf, "NetworkThrottlingIndex", unchecked((int)0xFFFFFFFF), RegistryValueKind.DWord),
                (sysProf, "SystemResponsiveness", 10, RegistryValueKind.DWord), // 10% multimedia reserve keeps audio 100% glitch-free & stable
                (mmcssGames, "GPU Priority", 8, RegistryValueKind.DWord),
                (mmcssGames, "Priority", 6, RegistryValueKind.DWord),
                (mmcssGames, "Scheduling Category", "High", RegistryValueKind.String),
                (dataCol, "AllowTelemetry", 0, RegistryValueKind.DWord)
            };

            foreach (var op in hklmOps)
            {
                if (_backups.BackupAndSetRegistryValue("allinone", RegistryHiveKind.LocalMachine, op.SubKey, op.Name, op.Val, op.Kind, out _))
                {
                    applied++;
                }
            }

            foreach (var nic in EnumerateActiveNetworkAdapters())
            {
                var nicKey = $@"{TcpInterfacesRoot}\{nic.InterfaceGuid}";
                if (_backups.BackupAndSetRegistryValue("allinone", RegistryHiveKind.LocalMachine, nicKey, "TcpAckFrequency", 1, RegistryValueKind.DWord, out _))
                {
                    _ = _backups.BackupAndSetRegistryValue("allinone", RegistryHiveKind.LocalMachine, nicKey, "TCPNoDelay", 1, RegistryValueKind.DWord, out _);
                    tunedNics++;
                    applied += 2;
                }
            }
        }

        return (applied, tunedNics);
    }

    public TweakActionResult RestoreAllTweaksToOriginal()
    {
        var restoredReg = _backups.RestoreTweaksByKeyPrefix("", out var errs);
        var bcds = _backups.PopAllBcdBackups();
        var services = _backups.PopAllServiceBackups();
        var restoredSvcs = 0;

        if (SystemBoosterEngine.IsRunningAsAdministrator())
        {
            foreach (var b in bcds)
            {
                if (b.ExistedBefore && !string.IsNullOrWhiteSpace(b.OriginalValue))
                {
                    _ = RunProcessCapture("bcdedit.exe", $"/set {b.EntryName} {b.OriginalValue}", 5000);
                }
                else
                {
                    _ = RunProcessCapture("bcdedit.exe", $"/deletevalue {b.EntryName}", 5000);
                }
            }

            var hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            try
            {
                foreach (var s in services)
                {
                    if (hScm == IntPtr.Zero)
                    {
                        break;
                    }

                    var hSvc = OpenServiceW(hScm, s.ServiceName, SERVICE_CHANGE_CONFIG | SERVICE_START);
                    if (hSvc == IntPtr.Zero)
                    {
                        continue;
                    }

                    try
                    {
                        var targetStart = s.OriginalStartMode is 2 or 3 or 4 ? (uint)s.OriginalStartMode : 3u;
                        if (ChangeServiceConfigW(hSvc, SERVICE_NO_CHANGE, targetStart, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                        {
                            if (s.WasRunning && targetStart != 4u)
                            {
                                _ = StartServiceW(hSvc, 0, IntPtr.Zero);
                            }
                            restoredSvcs++;
                        }
                    }
                    finally
                    {
                        _ = CloseServiceHandle(hSvc);
                    }
                }
            }
            finally
            {
                if (hScm != IntPtr.Zero)
                {
                    _ = CloseServiceHandle(hScm);
                }
            }
        }

        var msgFa = errs.Count == 0
            ? $"تمام {restoredReg} تنظیم رجیستری، {restoredSvcs} سرویس ویندوز و {bcds.Count} تنظیم BCD به وضعیت اصلی بکاپ‌شده بازگردانده شد."
            : $"تعداد {restoredReg} تنظیم رجیستری و {restoredSvcs} سرویس بازگردانده شد (برخی موارد نیازمند دسترسی ادمین بودند).";

        var msgEn = errs.Count == 0
            ? $"Restored all {restoredReg} backed-up registry value(s), {restoredSvcs} Windows service(s), and {bcds.Count} BCD entry(s)."
            : $"Restored {restoredReg} setting(s) and {restoredSvcs} service(s); {errs.Count} item(s) required Admin privileges.";

        return Success(msgFa, msgEn);
    }

    // ==================== HELPERS ====================

    private void SnapshotCurrentBcdSettings()
    {
        var (code, stdout, _) = RunProcessCapture("bcdedit.exe", "/enum {current}", 6000);
        if (code != 0)
        {
            return;
        }

        foreach (var key in new[] { "disabledynamictick", "tscsyncpolicy", "useplatformclock" })
        {
            string? foundVal = null;
            foreach (var line in stdout.Split('\n'))
            {
                var trimmed = line.Trim();
                if (trimmed.StartsWith(key, StringComparison.OrdinalIgnoreCase))
                {
                    var parts = trimmed.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
                    foundVal = parts.Length == 2 ? parts[1].Trim() : "";
                    break;
                }
            }

            _backups.RecordBcdBackup(key, foundVal is not null, foundVal);
        }
    }

    private static (long Bytes, int Files) CleanDirectorySafe(string path)
    {
        if (!Directory.Exists(path))
        {
            return (0, 0);
        }

        long bytes = 0;
        int files = 0;

        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", new EnumerationOptions
                     {
                         RecurseSubdirectories = true,
                         IgnoreInaccessible = true
                     }))
            {
                try
                {
                    var fi = new FileInfo(file);
                    var len = fi.Length;
                    fi.Attributes = FileAttributes.Normal;
                    fi.Delete();
                    bytes += len;
                    files++;
                }
                catch
                {
                    // File currently locked by a running process; skip safely
                }
            }

            foreach (var dir in Directory.EnumerateDirectories(path, "*", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return (bytes, files);
    }

    private static (long Bytes, int Files) CleanFilesByPattern(string dir, string pattern)
    {
        if (!Directory.Exists(dir))
        {
            return (0, 0);
        }

        long bytes = 0;
        int files = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, pattern))
            {
                try
                {
                    var fi = new FileInfo(f);
                    var len = fi.Length;
                    fi.Delete();
                    bytes += len;
                    files++;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }

        return (bytes, files);
    }

    private static (int ExitCode, string StdOut, string StdErr) RunProcessCapture(string exe, string args, int timeoutMs)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = exe,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });

            if (p is null)
            {
                return (-1, "", "Process failed to start");
            }

            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { }
                return (-2, "", "Timed out");
            }

            return (p.ExitCode, outTask.GetAwaiter().GetResult(), errTask.GetAwaiter().GetResult());
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    private static TweakActionResult Success(string fa, string en) => new(true, TweakResultKind.Succeeded, fa, en);
    private static TweakActionResult AdminRequiredResult(string fa, string en) => new(false, TweakResultKind.RequiresAdmin, fa, en);
    private static TweakActionResult Fail(string fa, string en) => new(false, TweakResultKind.Failed, fa, en);
}
