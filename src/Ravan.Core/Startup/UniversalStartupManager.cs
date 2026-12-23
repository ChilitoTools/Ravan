using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Ravan.Core.Booster;
using Ravan.Core.Tweaks;

namespace Ravan.Core.Startup;

public enum UniversalStartupKind
{
    UserRegistryRun = 0,
    UserStartupFolder = 1,
    UwpStoreStartupTask = 2,
    MachineRegistryRun = 3,
    CommonStartupFolder = 4,
    ScheduledTask = 5,
    ThirdPartyAutoService = 6
}

public sealed class UniversalStartupItem : INotifyPropertyChanged
{
    private bool _isEnabled;
    private string _statusFa = "";
    private string _statusEn = "";

    public string Id { get; init; } = "";
    public string FriendlyName { get; init; } = "";
    public string RawEntryName { get; init; } = "";
    public string CommandOrPath { get; init; } = "";
    public UniversalStartupKind Kind { get; init; }
    public string CategoryFa { get; init; } = "";
    public string CategoryEn { get; init; } = "";
    public string SafetyNoteFa { get; init; } = "";
    public string SafetyNoteEn { get; init; } = "";
    public bool RequiresAdmin { get; init; }
    public bool IsCriticalProtected { get; init; }

    // Internal routing metadata for lossless toggle
    public string RegistrySubKey { get; init; } = "";
    public string ApprovedSubKey { get; init; } = "";
    public bool IsLocalMachineHive { get; init; }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled != value)
            {
                _isEnabled = value;
                StatusFa = value ? "فعال (اجرا هنگام روشن‌شدن)" : "غیرفعال";
                StatusEn = value ? "Enabled (Runs at boot)" : "Disabled";
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsEnabled)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleButtonFa)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ToggleButtonEn)));
            }
        }
    }

    public string StatusFa
    {
        get => _statusFa;
        private set
        {
            if (_statusFa != value)
            {
                _statusFa = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusFa)));
            }
        }
    }

    public string StatusEn
    {
        get => _statusEn;
        private set
        {
            if (_statusEn != value)
            {
                _statusEn = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusEn)));
            }
        }
    }

    public string ToggleButtonFa => IsCriticalProtected
        ? "محافظت‌شده"
        : (_isEnabled ? "غیرفعال کردن" : "فعال کردن");

    public string ToggleButtonEn => IsCriticalProtected
        ? "Protected"
        : (_isEnabled ? "Disable" : "Enable");

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>
/// Enumerates and toggles EVERY Windows 10/11 automatic-startup vector:
/// 1) HKCU Run + StartupApproved\Run
/// 2) HKCU Startup Folder + StartupApproved\StartupFolder
/// 3) Packaged UWP / Store App StartupTasks (AppModel\SystemAppData\...\State)
/// 4) HKLM 64-bit &amp; 32-bit Run + StartupApproved\Run &amp; Run32
/// 5) All-Users Common Startup Folder + HKLM StartupApproved\StartupFolder
/// 6) Non-Microsoft Scheduled Tasks
/// 7) Non-Microsoft Automatic Boot Services (Start=2) via direct Win32 SCM (zero disk thrash).
/// </summary>
public sealed class UniversalStartupManager
{
    private const string HkcuRun = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string HkcuApprovedRun = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string HkcuApprovedFolder = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";
    private const string HkcuSystemAppData = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    private const string HklmRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string HklmWowRun = @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    private const string HklmApprovedRun = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string HklmApprovedRun32 = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run32";
    private const string HklmApprovedFolder = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\StartupFolder";

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_CHANGE_CONFIG = 0x0002;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_STOP = 0x0020;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_NO_CHANGE = 0xFFFFFFFF;
    private const uint SERVICE_RUNNING = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct ScmServiceStatus
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? lpMachineName, string? lpDatabaseName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr hSCManager, string lpServiceName, uint dwDesiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(
        IntPtr hService, uint dwServiceType, uint dwStartType, uint dwErrorControl,
        string? lpBinaryPathName, string? lpLoadOrderGroup, IntPtr lpdwTagId,
        string? lpDependencies, string? lpServiceStartName, string? lpPassword, string? lpDisplayName);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out ScmServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out ScmServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr hService, uint dwNumServiceArgs, IntPtr lpServiceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    private static readonly HashSet<string> CriticalSecurityServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "WinDefend", "MDCoreSvc", "WdNisSvc", "SecurityHealthService", "mpssvc", "BFE", "RpcSs", "DcomLaunch", "EventLog"
    };

    private static readonly HashSet<string> DriverOrCoolingServices = new(StringComparer.OrdinalIgnoreCase)
    {
        "NVDisplay.ContainerLocalSystem", "RtkAudioUniversalService", "AsusFanControlService",
        "AicWifiService", "RstMwService", "jhi_service", "WMIRegistrationService", "Audiosrv"
    };

    private readonly TweakBackupStore _backups;

    public UniversalStartupManager(TweakBackupStore? backupStore = null)
    {
        _backups = backupStore ?? new TweakBackupStore();
    }

    public async Task<IReadOnlyList<UniversalStartupItem>> ScanAllStartupItemsAsync(bool includeScheduledTasks = true)
    {
        return await Task.Run(() =>
        {
            var list = new List<UniversalStartupItem>();

            // 1. Current-User Registry Run
            ReadRegistryRunVector(list, isLocalMachine: false, HkcuRun, HkcuApprovedRun, "برنامه کاربر (رجیستری)", "User Startup (Registry)");

            // 2. Current-User Startup Folder
            var userFolder = Environment.GetFolderPath(Environment.SpecialFolder.Startup);
            ReadFolderStartupVector(list, isLocalMachine: false, userFolder, HkcuApprovedFolder, "پوشه شروع کاربر", "User Startup Folder");

            // 3. Packaged UWP / Store StartupTasks (Teams, Xbox, Spotify, Terminal, Codex, OfficeHub, etc.)
            ReadUwpStartupTasks(list);

            // 4. All-Users Machine Registry Run (64-bit & 32-bit)
            ReadRegistryRunVector(list, isLocalMachine: true, HklmRun, HklmApprovedRun, "برنامه کل سیستم (HKLM)", "System Startup (HKLM)");
            ReadRegistryRunVector(list, isLocalMachine: true, HklmWowRun, HklmApprovedRun32, "برنامه کل سیستم ۳۲بیتی", "System Startup (x86)");

            // 5. Common All-Users Startup Folder
            var commonFolder = Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup);
            ReadFolderStartupVector(list, isLocalMachine: true, commonFolder, HklmApprovedFolder, "پوشه شروع عمومی ویندوز", "Common Startup Folder");

            // 6. Non-Microsoft Scheduled Tasks
            if (includeScheduledTasks)
            {
                ReadThirdPartyScheduledTasks(list);
            }

            // 7. Non-Microsoft Automatic Boot Services (Start == 2 or previously backed-up by Ravan)
            ReadThirdPartyAutoServices(list);

            return list
                .OrderByDescending(i => i.IsEnabled)
                .ThenBy(i => i.IsCriticalProtected)
                .ThenBy(i => i.Kind)
                .ThenBy(i => i.FriendlyName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }).ConfigureAwait(false);
    }

    public async Task<TweakActionResult> SetStartupItemStateAsync(UniversalStartupItem item, bool enable)
    {
        ArgumentNullException.ThrowIfNull(item);

        if (item.IsCriticalProtected && !enable)
        {
            return new TweakActionResult(
                false,
                TweakResultKind.Failed,
                $"«{item.FriendlyName}» جزو بخش‌های امنیتی/حیاتی ویندوز است و برای جلوگیری از خرابی سیستم غیرفعال نمی‌شود.",
                $"'{item.FriendlyName}' is a protected security component and cannot be disabled.");
        }

        if (item.RequiresAdmin && !SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return new TweakActionResult(
                false,
                TweakResultKind.RequiresAdmin,
                $"تغییر وضعیت «{item.FriendlyName}» نیازمند دسترسی مدیر سیستم (Admin) است. از پایین سمت راست روی «اجرا با دسترسی مدیر» کلیک کنید.",
                $"Changing '{item.FriendlyName}' requires Administrator privileges.");
        }

        return await Task.Run(() =>
        {
            try
            {
                switch (item.Kind)
                {
                    case UniversalStartupKind.UserRegistryRun:
                    case UniversalStartupKind.UserStartupFolder:
                    case UniversalStartupKind.MachineRegistryRun:
                    case UniversalStartupKind.CommonStartupFolder:
                    {
                        var root = OpenBaseHive(item.IsLocalMachineHive);
                        using var key = root.CreateSubKey(item.ApprovedSubKey, writable: true);
                        if (key is null)
                        {
                            return new TweakActionResult(false, TweakResultKind.Failed, "دسترسی به کلید StartupApproved امکان‌پذیر نشد.", "Could not open StartupApproved registry key.");
                        }

                        var bytes = new byte[12];
                        if (enable)
                        {
                            bytes[0] = 0x02; // Windows Explorer StartupApproved Enabled flag
                        }
                        else
                        {
                            bytes[0] = 0x03; // Windows Explorer StartupApproved Disabled flag + 8-byte FILETIME
                            var ftBytes = BitConverter.GetBytes(DateTime.UtcNow.ToFileTimeUtc());
                            Array.Copy(ftBytes, 0, bytes, 4, 8);
                        }

                        key.SetValue(item.RawEntryName, bytes, RegistryValueKind.Binary);
                        item.IsEnabled = enable;
                        break;
                    }

                    case UniversalStartupKind.UwpStoreStartupTask:
                    {
                        using var key = OpenBaseHive(false).OpenSubKey(item.RegistrySubKey, writable: true);
                        if (key is null)
                        {
                            return new TweakActionResult(false, TweakResultKind.Failed, "کلید StartupTask برنامه یافت نشد.", "UWP StartupTask key not found.");
                        }

                        // Windows AppModel StartupTaskState: 2 = Enabled, 1 = DisabledByUser
                        key.SetValue("State", enable ? 2 : 1, RegistryValueKind.DWord);
                        item.IsEnabled = enable;
                        break;
                    }

                    case UniversalStartupKind.ScheduledTask:
                    {
                        var flag = enable ? "/ENABLE" : "/DISABLE";
                        using var proc = Process.Start(new ProcessStartInfo
                        {
                            FileName = "schtasks.exe",
                            Arguments = $"/Change /TN \"{item.RawEntryName}\" {flag}",
                            UseShellExecute = false,
                            CreateNoWindow = true,
                            RedirectStandardOutput = true,
                            RedirectStandardError = true
                        });
                        if (proc is null)
                        {
                            return new TweakActionResult(false, TweakResultKind.Failed, "اجرای schtasks ممکن نشد.", "Failed to start schtasks.exe.");
                        }

                        var err = proc.StandardError.ReadToEnd();
                        proc.WaitForExit(5000);
                        if (proc.ExitCode != 0)
                        {
                            if (err.Contains("Access is denied", StringComparison.OrdinalIgnoreCase))
                            {
                                return new TweakActionResult(
                                    false,
                                    TweakResultKind.RequiresAdmin,
                                    $"تغییر وظیفه «{item.FriendlyName}» نیازمند اجرای برنامه با دسترسی مدیر (Admin) است.",
                                    $"Modifying task '{item.FriendlyName}' requires Administrator privileges.");
                            }

                            return new TweakActionResult(false, TweakResultKind.Failed, $"خطا در تغییر وظیفه زمان‌بندی: {err.Trim()}", $"schtasks failed: {err.Trim()}");
                        }

                        item.IsEnabled = enable;
                        break;
                    }

                    case UniversalStartupKind.ThirdPartyAutoService:
                    {
                        var hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
                        if (hScm == IntPtr.Zero)
                        {
                            return new TweakActionResult(false, TweakResultKind.RequiresAdmin, "باز کردن مدیر سرویس‌ها نیازمند دسترسی مدیر است.", "Opening SCM requires Administrator.");
                        }

                        try
                        {
                            var hSvc = OpenServiceW(hScm, item.RawEntryName, SERVICE_CHANGE_CONFIG | SERVICE_QUERY_STATUS | SERVICE_STOP | SERVICE_START);
                            if (hSvc == IntPtr.Zero)
                            {
                                return new TweakActionResult(false, TweakResultKind.Failed, "سرویس موردنظر یافت نشد یا محافظت شده است.", "Could not open target service.");
                            }

                            try
                            {
                                var wasRunning = QueryServiceStatus(hSvc, out var st) && st.dwCurrentState == SERVICE_RUNNING;
                                if (!enable)
                                {
                                    _backups.RecordServiceBackup(item.RawEntryName, 2, wasRunning);
                                    if (!ChangeServiceConfigW(hSvc, SERVICE_NO_CHANGE, 3u, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                                    {
                                        return new TweakActionResult(false, TweakResultKind.Failed, "تغییر نوع شروع سرویس ممکن نشد.", "ChangeServiceConfigW failed.");
                                    }

                                    if (wasRunning)
                                    {
                                        _ = ControlService(hSvc, SERVICE_CONTROL_STOP, out _);
                                    }
                                }
                                else
                                {
                                    _ = _backups.PopServiceBackup(item.RawEntryName);
                                    if (!ChangeServiceConfigW(hSvc, SERVICE_NO_CHANGE, 2u, SERVICE_NO_CHANGE, null, null, IntPtr.Zero, null, null, null, null))
                                    {
                                        return new TweakActionResult(false, TweakResultKind.Failed, "فعال‌سازی خودکار سرویس ممکن نشد.", "ChangeServiceConfigW failed.");
                                    }
                                }

                                item.IsEnabled = enable;
                            }
                            finally
                            {
                                _ = CloseServiceHandle(hSvc);
                            }
                        }
                        finally
                        {
                            _ = CloseServiceHandle(hScm);
                        }

                        break;
                    }
                }

                var verbFa = enable ? "فعال شد" : "غیرفعال شد (در شروع بعدی ویندوز اجرا نمی‌شود)";
                var verbEn = enable ? "enabled" : "disabled from automatic Windows startup";
                return new TweakActionResult(
                    true,
                    TweakResultKind.Succeeded,
                    $"«{item.FriendlyName}» با موفقیت {verbFa}.",
                    $"'{item.FriendlyName}' was {verbEn}.");
            }
            catch (UnauthorizedAccessException)
            {
                return new TweakActionResult(
                    false,
                    TweakResultKind.RequiresAdmin,
                    $"تغییر «{item.FriendlyName}» نیازمند دسترسی مدیر (Admin) است.",
                    $"Modifying '{item.FriendlyName}' requires Administrator privileges.");
            }
            catch (Exception ex)
            {
                return new TweakActionResult(false, TweakResultKind.Failed, $"خطا: {ex.Message}", ex.Message);
            }
        }).ConfigureAwait(false);
    }

    private static void ReadRegistryRunVector(
        List<UniversalStartupItem> list,
        bool isLocalMachine,
        string runSubKey,
        string approvedSubKey,
        string categoryFa,
        string categoryEn)
    {
        try
        {
            var root = OpenBaseHive(isLocalMachine);
            using var runKey = root.OpenSubKey(runSubKey, writable: false);
            using var approvedKey = root.OpenSubKey(approvedSubKey, writable: false);
            if (runKey is null)
            {
                return;
            }

            foreach (var valName in runKey.GetValueNames())
            {
                if (string.IsNullOrWhiteSpace(valName))
                {
                    continue;
                }

                var cmd = Convert.ToString(runKey.GetValue(valName, null, RegistryValueOptions.DoNotExpandEnvironmentNames)) ?? "";
                if (string.IsNullOrWhiteSpace(cmd))
                {
                    continue;
                }

                var disabled = IsStartupApprovedDisabled(approvedKey, valName);
                var isDriverOrSec = valName.Contains("SecurityHealth", StringComparison.OrdinalIgnoreCase) ||
                                    valName.Contains("RtkAud", StringComparison.OrdinalIgnoreCase);

                var item = new UniversalStartupItem
                {
                    Id = $"{(isLocalMachine ? "hklm" : "hkcu")}:{runSubKey}:{valName}",
                    FriendlyName = CleanFriendlyStartupName(valName),
                    RawEntryName = valName,
                    CommandOrPath = cmd,
                    Kind = isLocalMachine ? UniversalStartupKind.MachineRegistryRun : UniversalStartupKind.UserRegistryRun,
                    CategoryFa = categoryFa,
                    CategoryEn = categoryEn,
                    SafetyNoteFa = isDriverOrSec ? "پیشنهاد: روشن بماند (آیکون امنیت/صدا)" : "قابل غیرفعال‌سازی ایمن",
                    SafetyNoteEn = isDriverOrSec ? "Recommended: Keep enabled (Audio/Security tray)" : "Safe to disable if unneeded at boot",
                    RequiresAdmin = isLocalMachine,
                    RegistrySubKey = runSubKey,
                    ApprovedSubKey = approvedSubKey,
                    IsLocalMachineHive = isLocalMachine
                };
                item.IsEnabled = !disabled;
                list.Add(item);
            }
        }
        catch
        {
        }
    }

    private static void ReadFolderStartupVector(
        List<UniversalStartupItem> list,
        bool isLocalMachine,
        string folderPath,
        string approvedSubKey,
        string categoryFa,
        string categoryEn)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath))
            {
                return;
            }

            using var approvedKey = OpenBaseHive(isLocalMachine).OpenSubKey(approvedSubKey, writable: false);
            foreach (var file in Directory.EnumerateFiles(folderPath))
            {
                var fileName = Path.GetFileName(file);
                if (string.Equals(fileName, "desktop.ini", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var disabled = IsStartupApprovedDisabled(approvedKey, fileName);
                var item = new UniversalStartupItem
                {
                    Id = $"folder:{folderPath}:{fileName}",
                    FriendlyName = Path.GetFileNameWithoutExtension(fileName),
                    RawEntryName = fileName,
                    CommandOrPath = file,
                    Kind = isLocalMachine ? UniversalStartupKind.CommonStartupFolder : UniversalStartupKind.UserStartupFolder,
                    CategoryFa = categoryFa,
                    CategoryEn = categoryEn,
                    SafetyNoteFa = "میانبر پوشه استارتاپ — قابل غیرفعال‌سازی",
                    SafetyNoteEn = "Startup folder shortcut — safe to toggle",
                    RequiresAdmin = isLocalMachine,
                    ApprovedSubKey = approvedSubKey,
                    IsLocalMachineHive = isLocalMachine
                };
                item.IsEnabled = !disabled;
                list.Add(item);
            }
        }
        catch
        {
        }
    }

    private static void ReadUwpStartupTasks(List<UniversalStartupItem> list)
    {
        try
        {
            using var sysAppData = OpenBaseHive(false).OpenSubKey(HkcuSystemAppData, writable: false);
            if (sysAppData is null)
            {
                return;
            }

            foreach (var pkgFamily in sysAppData.GetSubKeyNames())
            {
                using var pkgKey = sysAppData.OpenSubKey(pkgFamily, writable: false);
                if (pkgKey is null)
                {
                    continue;
                }

                foreach (var taskSub in pkgKey.GetSubKeyNames())
                {
                    using var taskKey = pkgKey.OpenSubKey(taskSub, writable: false);
                    var stateObj = taskKey?.GetValue("State");
                    if (stateObj is not int stateVal)
                    {
                        continue;
                    }

                    // State 2 (Enabled) or 3 (EnabledByPolicy); 0 or 1 = Disabled
                    var isEnabled = stateVal is 2 or 3;
                    var cleanPkg = pkgFamily.Split('_')[0];
                    var item = new UniversalStartupItem
                    {
                        Id = $"uwp:{pkgFamily}:{taskSub}",
                        FriendlyName = $"{CleanFriendlyStartupName(cleanPkg)} ({taskSub})",
                        RawEntryName = taskSub,
                        CommandOrPath = $"UWP Package: {pkgFamily}",
                        Kind = UniversalStartupKind.UwpStoreStartupTask,
                        CategoryFa = "برنامه استور / مدرن ویندوز (UWP)",
                        CategoryEn = "Store / UWP App StartupTask",
                        SafetyNoteFa = "قابل غیرفعال‌سازی بدون نیاز به Admin",
                        SafetyNoteEn = "Safe to toggle (no Admin required)",
                        RequiresAdmin = false,
                        RegistrySubKey = $@"{HkcuSystemAppData}\{pkgFamily}\{taskSub}"
                    };
                    item.IsEnabled = isEnabled;
                    list.Add(item);
                }
            }
        }
        catch
        {
        }
    }

    private static void ReadThirdPartyScheduledTasks(List<UniversalStartupItem> list)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = "/Query /FO CSV /NH",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is null)
            {
                return;
            }

            var output = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(3500);
            if (string.IsNullOrWhiteSpace(output))
            {
                return;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawLine in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (!line.StartsWith('"'))
                {
                    continue;
                }

                var parts = line.Trim('"').Split("\",\"", StringSplitOptions.None);
                if (parts.Length < 3)
                {
                    continue;
                }

                var taskPath = parts[0];
                var status = parts[2];

                // Skip internal Microsoft Windows OS tasks so user only sees actionable apps, updaters & OEM tasks
                if (taskPath.StartsWith(@"\Microsoft\Windows\", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(taskPath, "TaskName", StringComparison.OrdinalIgnoreCase) ||
                    !seen.Add(taskPath))
                {
                    continue;
                }

                var isDisabled = status.Contains("Disabled", StringComparison.OrdinalIgnoreCase);
                var shortName = taskPath.TrimStart('\\');
                var lastSlash = shortName.LastIndexOf('\\');
                if (lastSlash >= 0 && lastSlash + 1 < shortName.Length)
                {
                    shortName = shortName[(lastSlash + 1)..];
                }

                var item = new UniversalStartupItem
                {
                    Id = $"task:{taskPath}",
                    FriendlyName = CleanFriendlyStartupName(shortName),
                    RawEntryName = taskPath,
                    CommandOrPath = $"Task Scheduler: {taskPath}",
                    Kind = UniversalStartupKind.ScheduledTask,
                    CategoryFa = "وظیفه زمان‌بندی خودکار",
                    CategoryEn = "Scheduled Auto-Task",
                    SafetyNoteFa = "به‌روزرسان یا سرویس زمان‌بندی برنامه — قابل غیرفعال‌سازی",
                    SafetyNoteEn = "Background scheduled task — safe to disable if unneeded",
                    RequiresAdmin = false
                };
                item.IsEnabled = !isDisabled;
                list.Add(item);
            }
        }
        catch
        {
        }
    }

    private void ReadThirdPartyAutoServices(List<UniversalStartupItem> list)
    {
        try
        {
            var backedUpServices = _backups.Load().ServiceBackups
                .Select(b => b.ServiceName)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            using var servicesKey = OpenBaseHive(true).OpenSubKey(@"SYSTEM\CurrentControlSet\Services", writable: false);
            if (servicesKey is null)
            {
                return;
            }

            foreach (var svcName in servicesKey.GetSubKeyNames())
            {
                using var sk = servicesKey.OpenSubKey(svcName, writable: false);
                if (sk is null)
                {
                    continue;
                }

                var typeVal = sk.GetValue("Type") as int? ?? 0;
                // Only Win32 user-mode services (0x10 Own Process or 0x20 Share Process), never kernel drivers (0x01/0x02)
                if ((typeVal & 0x30) == 0)
                {
                    continue;
                }

                var startVal = sk.GetValue("Start") as int? ?? 3;
                var wasBackedUp = backedUpServices.Contains(svcName);
                if (startVal != 2 && !wasBackedUp)
                {
                    continue;
                }

                var imagePath = Convert.ToString(sk.GetValue("ImagePath", "")) ?? "";
                if (string.IsNullOrWhiteSpace(imagePath))
                {
                    continue;
                }

                // Skip built-in Windows svchost / system32 core OS services (only show third-party, OEM, driver helpers, & apps)
                var lowerImg = imagePath.ToLowerInvariant();
                if (lowerImg.Contains(@"\windows\system32\svchost.exe") ||
                    lowerImg.Contains(@"\windows\system32\lsass.exe") ||
                    lowerImg.Contains(@"\windows\system32\services.exe") ||
                    lowerImg.Contains(@"\windows\system32\SearchIndexer.exe", StringComparison.OrdinalIgnoreCase) ||
                    lowerImg.Contains(@"\windows\system32\spoolsv.exe") ||
                    lowerImg.Contains(@"\windows\servicing\"))
                {
                    continue;
                }

                var isCrit = CriticalSecurityServices.Contains(svcName) || lowerImg.Contains("windows defender");
                var isDriver = DriverOrCoolingServices.Contains(svcName) || lowerImg.Contains(@"\driverstore\");

                var disp = Convert.ToString(sk.GetValue("DisplayName", svcName)) ?? svcName;
                if (disp.StartsWith('@'))
                {
                    disp = svcName;
                }

                var item = new UniversalStartupItem
                {
                    Id = $"svc:{svcName}",
                    FriendlyName = $"{disp} ({svcName})",
                    RawEntryName = svcName,
                    CommandOrPath = imagePath,
                    Kind = UniversalStartupKind.ThirdPartyAutoService,
                    CategoryFa = "سرویس خودکار هنگام بوت",
                    CategoryEn = "Auto-Start Boot Service",
                    SafetyNoteFa = isCrit
                        ? "حفاظت امنیتی ویندوز (غیرقابل خاموش‌سازی)"
                        : (isDriver ? "پیشنهاد: روشن بماند (درایور سخت‌افزار / فن)" : "برنامه جانبی — قابل تغییر به حالت دستی"),
                    SafetyNoteEn = isCrit
                        ? "Protected Windows Security service"
                        : (isDriver ? "Recommended: Keep enabled (Hardware driver / fan)" : "Third-party service — safe to set Manual"),
                    RequiresAdmin = true,
                    IsCriticalProtected = isCrit
                };
                item.IsEnabled = startVal == 2;
                list.Add(item);
            }
        }
        catch
        {
        }
    }

    private static bool IsStartupApprovedDisabled(RegistryKey? approvedKey, string name)
    {
        if (approvedKey?.GetValue(name) is not byte[] bytes || bytes.Length < 1)
        {
            return false;
        }

        // Odd first byte (0x01, 0x03, 0x07) indicates disabled in Explorer StartupApproved
        return bytes[0] != 0x02 && bytes[0] != 0x06 && (bytes[0] & 0x01) == 1;
    }

    private static string CleanFriendlyStartupName(string raw)
    {
        // Trim noisy GUID/hash suffixes like GoogleChromeAutoLaunch_0978C5... or _S-1-5-21-...
        var sIdx = raw.IndexOf("-S-1-5-", StringComparison.OrdinalIgnoreCase);
        if (sIdx > 2)
        {
            raw = raw[..sIdx];
        }

        var uIdx = raw.IndexOf('_');
        if (uIdx > 4 && raw.Length - uIdx > 14)
        {
            raw = raw[..uIdx];
        }

        return raw.Replace('.', ' ').Trim();
    }

    private static RegistryKey OpenBaseHive(bool localMachine) =>
        localMachine
            ? RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64)
            : RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
}
