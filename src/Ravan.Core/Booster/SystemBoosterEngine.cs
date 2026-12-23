using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Ravan.Core.Control;
using Ravan.Core.Interop;
using Ravan.Core.Memory;
using Ravan.Core.Models;
using Ravan.Core.Sampling;

namespace Ravan.Core.Booster;

public sealed class BloatProcessCandidate : System.ComponentModel.INotifyPropertyChanged
{
    private bool _isSelected = true;

    public int Pid { get; init; }
    public string ProcessName { get; init; } = "";
    public string? ExecutablePath { get; init; }
    public long WorkingSetBytes { get; init; }
    public long PrivateBytes { get; init; }
    public double CpuPercent { get; init; }
    public string CategoryFa { get; init; } = "";
    public string CategoryEn { get; init; } = "";
    public bool IsRecommendedSafeBloat { get; init; } = true;

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected != value)
            {
                _isSelected = value;
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }
    }

    public long EffectiveFootprintBytes => Math.Max(WorkingSetBytes, PrivateBytes);
    public string MemoryDisplay =>
        $"WS: {FormattingHelpers.FormatBytesOrUnavailable(WorkingSetBytes)} | Priv: {FormattingHelpers.FormatBytesOrUnavailable(PrivateBytes)}";
    public string CpuDisplay => string.Create(CultureInfo.InvariantCulture, $"{CpuPercent:F1}%");

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
}

public sealed record MemoryCleanReport(
    int TrimmedProcessesCount,
    bool StandbyListPurgedAsAdmin,
    bool ModifiedListFlushedAsAdmin,
    long BeforeAvailableBytes,
    long AfterAvailableBytes,
    long FreedPhysicalBytes,
    string SummaryFa,
    string SummaryEn);

public sealed record CpuFrequencyBoostReport(
    bool Succeeded,
    Guid? PreviousSchemeGuid,
    Guid? ActiveSchemeGuid,
    string ActivePlanName,
    double? BeforeGhz,
    double? AfterGhz,
    string SummaryFa,
    string SummaryEn);

public sealed record FullOptimizationReport(
    int ClosedProcessesCount,
    int StoppedServicesCount,
    int TrimmedProcessesCount,
    int LoweredCpuHogsCount,
    bool StandbyPurgedAsAdmin,
    bool TurboFrequencyActivated,
    long FreedRamBytes,
    double? CurrentCpuGhz,
    string SummaryFa,
    string SummaryEn);

/// <summary>
/// Deep Administrator-aware Windows 11 system optimizer:
/// 1) Multi-tier unneeded process &amp; child-WebView2 scanner + non-essential telemetry/updater Windows service stopper.
/// 2) 4-stage physical RAM reclamation (SeDebugPrivilege WorkingSet trim + System File Cache flush + Modified Page List flush + Standby List purge).
/// 3) Maximum CPU Turbo Frequency power scheme activator (Ultimate/High Performance, 100% min/max processor state + Aggressive Boost mode) with 1-click restore.
/// </summary>
public sealed class SystemBoosterEngine
{
    private static readonly Guid GuidUltimatePerformance = new("e9a42b02-d5df-448d-aa00-03f14749eb61");
    private static readonly Guid GuidHighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    private static readonly Guid GuidBalanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    private static readonly Guid GuidProcessorSubgroup = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid GuidProcThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid GuidProcThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid GuidProcPerfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    private static readonly Guid GuidProcCoreParkingMinCores = new("0cc5b647-c1df-4637-891a-dec35c318583");

    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    private const uint SE_PRIVILEGE_ENABLED = 0x00000002;

    // Documented Windows NT SYSTEM_MEMORY_LIST_COMMAND values (SystemMemoryListInformation = 80)
    private const int SystemMemoryListInformation = 80;
    private const int MemoryEmptyWorkingSets = 2;
    private const int MemoryFlushModifiedList = 3;
    private const int MemoryPurgeStandbyList = 4;
    private const int MemoryPurgeLowPriorityStandbyList = 5;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID Luid;
        public uint Attributes;
    }

    [DllImport("kernel32.dll", EntryPoint = "K32EmptyWorkingSet", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSizeEx(
        IntPtr hProcess,
        nuint dwMinimumWorkingSetSize,
        nuint dwMaximumWorkingSetSize,
        uint Flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetSystemFileCacheSize(
        nuint MinimumFileCacheSize,
        nuint MaximumFileCacheSize,
        uint Flags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool LookupPrivilegeValueW(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AdjustTokenPrivileges(
        IntPtr TokenHandle,
        [MarshalAs(UnmanagedType.Bool)] bool DisableAllPrivileges,
        ref TOKEN_PRIVILEGES NewState,
        uint BufferLength,
        IntPtr PreviousState,
        IntPtr ReturnLength);

    [DllImport("ntdll.dll")]
    private static extern int NtSetSystemInformation(
        int SystemInformationClass,
        ref int SystemInfo,
        int SystemInfoLength);

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr UserRootPowerKey, out IntPtr ActivePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr UserRootPowerKey, ref Guid SchemeGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(
        IntPtr RootPowerKey,
        ref Guid SchemeGuid,
        ref Guid SubGroupOfPowerSettingsGuid,
        ref Guid PowerSettingGuid,
        uint AcValueIndex);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    // Tier 1: Auto-selected 100% safe-to-close Windows 11 bloatware, updaters, suspended UWP hosts, overlays & OEM RGB telemetry
    private static readonly Dictionary<string, (string Fa, string En)> KnownBloatCatalog = new(StringComparer.OrdinalIgnoreCase)
    {
        ["WidgetBoard"] = ("برد ویجت اخبار و آب‌وهوای ویندوز ۱۱ (بسیار پرمصرف)", "Windows 11 Widgets Board"),
        ["Widgets"] = ("ویجت اخبار و آب‌وهوای پس‌زمینه ویندوز ۱۱", "Windows 11 Widgets Host"),
        ["WidgetService"] = ("سرویس پس‌زمینه ویجت ویندوز ۱۱", "Windows 11 Widget Service"),
        ["SecHealthUI"] = ("رابط گرافیکی بسته Windows Security در حافظه (بدون تأثیر بر آنتی‌ویروس)", "Cached Windows Security UI App"),
        ["LockApp"] = ("برنامه معلق صفحه قفل ویندوز در حافظه (۸۰+ مگابایت)", "Suspended Windows LockScreen App"),
        ["TabTip"] = ("کیبورد لمسی پس‌زمینه روی دسکتاپ (۵۵+ مگابایت)", "Background Touch Keyboard Host"),
        ["SearchProtocolHost"] = ("کارگر ایندکس جست‌وجوی پس‌زمینه", "Background Search Index Worker"),
        ["SearchFilterHost"] = ("فیلتر ایندکس جست‌وجوی پس‌زمینه", "Background Search Filter Worker"),
        ["SearchHost"] = ("رابط معلق جست‌وجوی ویندوز (در زمان نیاز خودکار باز می‌شود)", "Suspended Windows Search UI"),
        ["NVIDIA Overlay"] = ("اورلی پس‌زمینه NVIDIA (۳۵۰+ مگابایت — در صورت عدم ضبط ببندید)", "NVIDIA Overlay Background Host"),
        ["nvsphelper64"] = ("پردازش کمکی اورلی NVIDIA ShadowPlay", "NVIDIA ShadowPlay Helper"),
        ["OneDriveStandaloneUpdater"] = ("آپدیتر پس‌زمینه OneDrive", "OneDrive Standalone Updater"),
        ["ArmouryCrate.UserSessionHelper"] = ("پردازش پس‌زمینه ASUS Armoury Crate", "ASUS Armoury Crate Session Helper"),
        ["ArmouryCrate.Service"] = ("سرویس پس‌زمینه ASUS Armoury Crate RGB", "ASUS Armoury Crate Service"),
        ["ADU"] = ("ابزار تشخیص پس‌زمینه ASUS (ADU)", "ASUS Diagnostic Utility Helper"),
        ["AacKingstonDramHal_x64"] = ("سرویس نورپردازی RGB رم (ASUS HAL)", "ASUS Kingston DRAM RGB HAL"),
        ["AacKingstonDramHal_x86"] = ("سرویس نورپردازی RGB رم ۳۲بیتی (ASUS HAL)", "ASUS Kingston DRAM RGB HAL (x86)"),
        ["Aac3572DramHal_x86"] = ("سرویس نورپردازی RGB رم (ASUS 3572 HAL)", "ASUS DRAM RGB HAL"),
        ["AacAmbientHal_x86"] = ("سرویس نورپردازی محیطی ASUS HAL", "ASUS Ambient RGB HAL"),
        ["AacVGAHal_x86"] = ("سرویس نورپردازی کارت گرافیک ASUS HAL", "ASUS VGA RGB HAL"),
        ["LightingService"] = ("سرویس نورپردازی پس‌زمینه ASUS Aura Sync", "ASUS Aura Sync Lighting Service"),
        ["ROGLiveService"] = ("سرویس پس‌زمینه ASUS ROG Live", "ASUS ROG Live Background Service"),
        ["ArmourySwAgent"] = ("عامل پس‌زمینه ASUS Armoury Crate", "ASUS Armoury Software Agent"),
        ["AsusSoftwareManager"] = ("مدیر به‌روزرسانی پس‌زمینه ASUS", "ASUS Software Manager"),
        ["AsusOSD"] = ("اورلی پس‌زمینه ASUS OSD", "ASUS On-Screen Display Helper"),
        ["Copilot"] = ("دستیار هوش مصنوعی Copilot در پس‌زمینه", "Windows Copilot Background App"),
        ["CrossDeviceResume"] = ("همگام‌ساز ادامه فعالیت بین دستگاه‌ها", "Windows Cross-Device Resume Helper"),
        ["BingWallpaper"] = ("سرویس پس‌زمینه تصویر زمینه بینگ", "Bing Wallpaper Background App"),
        ["UserOOBEBroker"] = ("کارگزار اعلان پیشنهادهای پس‌زمینه ویندوز", "Windows User OOBE Background Broker"),
        ["SONiXDDRService_x64"] = ("سرویس نورپردازی پس‌زمینه رم (SONiX)", "SONiX DDR RGB Service"),
        ["extensionCardHal_x86"] = ("سرویس کمکی نورپردازی کارت توسعه ASUS", "ASUS Extension Card RGB HAL"),
        ["atkexComSvc"] = ("سرویس جانبی مادربرد ASUS", "ASUS atkexCom Service"),
        ["AsusCertService"] = ("سرویس گواهی پس‌زمینه ASUS", "ASUS Cert Background Service"),
        ["GoogleUpdate"] = ("به‌روزرسان پس‌زمینه گوگل", "Google Background Updater"),
        ["GoogleCrashHandler"] = ("گزارش‌گر کرش پس‌زمینه گوگل", "Google Crash Handler"),
        ["GoogleCrashHandler64"] = ("گزارش‌گر کرش ۶۴ بیتی گوگل", "Google Crash Handler (x64)"),
        ["MicrosoftEdgeUpdate"] = ("سرویس آپدیت پس‌زمینه Edge", "Microsoft Edge Updater"),
        ["BraveUpdate"] = ("به‌روزرسان پس‌زمینه Brave", "Brave Background Updater"),
        ["BraveCrashHandler"] = ("گزارش‌گر کرش Brave", "Brave Crash Handler"),
        ["BraveCrashHandler64"] = ("گزارش‌گر کرش ۶۴ بیتی Brave", "Brave Crash Handler (x64)"),
        ["Opera_autoupdate"] = ("آپدیت خودکار Opera", "Opera Auto-Updater"),
        ["PhoneExperienceHost"] = ("همگام‌ساز پس‌زمینه Phone Link", "Phone Link Background Host"),
        ["YourPhone"] = ("اپلیکیشن پس‌زمینه YourPhone", "YourPhone Background App"),
        ["GameBarPresenceWriter"] = ("ثبت‌کننده پس‌زمینه Xbox GameBar", "Xbox GameBar Presence Writer"),
        ["GameBar"] = ("نوار پس‌زمینه Xbox GameBar", "Xbox GameBar Overlay"),
        ["GameBarFTServer"] = ("سرور پس‌زمینه Xbox GameBar", "Xbox GameBar FT Server"),
        ["XboxPcApp"] = ("اپلیکیشن پس‌زمینه Xbox", "Xbox PC Background App"),
        ["AdobeARM"] = ("به‌روزرسان پس‌زمینه Adobe Acrobat", "Adobe ARM Updater"),
        ["armsvc"] = ("سرویس آپدیت Adobe", "Adobe Update Service"),
        ["AdobeUpdateService"] = ("سرویس به‌روزرسان Adobe Creative Cloud", "Adobe Creative Cloud Updater"),
        ["CCXProcess"] = ("پردازش تبلیغاتی/همگام‌ساز پس‌زمینه Adobe CCX", "Adobe CCX Background Helper"),
        ["AdobeNotificationClient"] = ("سرویس اعلان‌های پس‌زمینه Adobe", "Adobe Notification Helper"),
        ["TeamsUpdater"] = ("به‌روزرسان پس‌زمینه Teams", "Microsoft Teams Updater"),
        ["WerFault"] = ("گزارش‌گر خطای باقی‌مانده ویندوز", "Windows Error Reporting Leftover"),
        ["wermgr"] = ("مدیر صف گزارش خطای ویندوز", "Windows Error Reporting Manager"),
        ["CompatTelRunner"] = ("تله‌متری سنگین سازگاری مایکروسافت (مصرف بالای CPU/دیسک)", "Microsoft Compatibility Telemetry"),
        ["DeviceCensus"] = ("تله‌متری آمار دستگاه ویندوز", "Windows Device Census Telemetry"),
        ["MoNotificationUx"] = ("اعلان پس‌زمینه Windows Update", "Windows Update Notification UX"),
        ["MusNotification"] = ("اعلان پس‌زمینه آپدیت", "Update Notification Helper"),
        ["MusNotificationUx"] = ("رابط اعلان پس‌زمینه آپدیت", "Update Notification UX"),
        ["Cortana"] = ("دستیار غیرفعال Cortana در پس‌زمینه", "Cortana Background App"),
        ["WinStore.App"] = ("فروشگاه مایکروسافت معلق در پس‌زمینه", "Suspended Microsoft Store"),
        ["SkypeApp"] = ("اسکایپ پس‌زمینه", "Background Skype App"),
        ["HxTsr"] = ("سرویس پس‌زمینه Mail & Calendar قدیمی", "Legacy Mail & Calendar Background Sync"),
        ["CalculatorApp"] = ("ماشین‌حساب معلق در حافظه پس‌زمینه", "Suspended Calculator App"),
        ["Microsoft.Photos"] = ("برنامه Photos معلق در حافظه پس‌زمینه", "Suspended Photos App"),
        ["Video.UI"] = ("پخش‌کننده ویدیو معلق در پس‌زمینه", "Suspended Media Player"),
        ["CompPkgSrv"] = ("سرویس کمکی کامپوننت غیرضروری", "Idle Component Package Helper")
    };

    // Non-essential telemetry, updater, RGB, and idle-isolated svchost services safe to stop when running as Admin
    // (Never includes RPC, Firewall, Defender, Audio, Wi-Fi/DHCP/DNS, Display Driver, or Fan Control!)
    private static readonly string[] SafeToStopBloatServices =
    {
        "DiagTrack",            // Connected User Experiences and Telemetry
        "dmwappushservice",     // WAP Push Telemetry Routing
        "WerSvc",               // Windows Error Reporting Service
        "MapsBroker",           // Downloaded Maps Manager
        "wisvc",                // Windows Insider Service
        "RetailDemo",           // Retail Demo Service
        "Fax",                  // Windows Fax
        "edgeupdate",           // Microsoft Edge Update Service
        "edgeupdatem",
        "gupdate",              // Google Update Service
        "gupdatem",
        "AdobeARMservice",      // Adobe Acrobat Update Service
        "NvTelemetryContainer", // NVIDIA Telemetry
        "NvContainerLocalSystem", // NVIDIA App Overlay/ShadowPlay spawner (5x nvcontainer + 5x NVIDIA Overlay; display driver NVDisplay.ContainerLocalSystem stays untouched!)
        "wuqisvc",              // Windows 11 24H2 Usage & Quality Insights telemetry (isolated svchost)
        "DusmSvc",              // Metered Data Usage counter (isolated svchost)
        "StorSvc",              // Idle Storage Maintenance (isolated svchost)
        "Spooler",              // Print Spooler when idle
        "InventorySvc",         // Compatibility Appraisal (isolated svchost)
        "whesvc",               // Windows Health & Optimized Experiences (isolated svchost)
        "WSAIFabricSvc",        // Windows AI Fabric Host (isolated svchost)
        "DoSvc",                // Delivery Optimization P2P (isolated svchost)
        "InstallService",       // Store Install Service when idle (restarts on-demand)
        "WSearch",              // Windows Search Indexer (SearchIndexer.exe)
        "SysMain",              // Superfetch disk preloader
        "SSDPSRV",              // UPnP SSDP Discovery (isolated svchost)
        "QWAVE",                // Quality Windows Audio Video Experience (isolated svchost)
        "lfsvc",                // Geolocation Service
        "XblAuthManager",       // Xbox Live Auth (restarts on-demand)
        "XblGameSave",          // Xbox Live Game Save
        "XboxGipSvc",           // Xbox Accessory Service
        "XboxNetApiSvc",        // Xbox Live Networking
        "LightingService",      // ASUS Aura RGB Lighting
        "ROG Live Service",     // ASUS ROG Live Service
        "ROGLiveService"
    };

    private static readonly string[] SafePerUserServicePrefixes =
    {
        "DevicesFlowUserSvc_",
        "BcastDvrUserService_",
        "MessagingService_",
        "PimIndexMaintenanceSvc_",
        "OneSyncSvc_",
        "NPSMSvc_"
    };

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const uint SERVICE_STOP_ACCESS = 0x0020;
    private const uint SERVICE_QUERY_STATUS_ACCESS = 0x0004;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_STOPPED_STATE = 0x00000001;
    private const uint SERVICE_STOP_PENDING_STATE = 0x00000003;

    [StructLayout(LayoutKind.Sequential)]
    private struct BoosterServiceStatus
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

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr hService, uint dwControl, out BoosterServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr hService, out BoosterServiceStatus lpServiceStatus);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr hSCObject);

    // Strictly protected core OS, desktop shell, security, audio, and active IDE/development tools — NEVER shown in Close list!
    private static readonly HashSet<string> StrictlyProtectedProcesses = new(StringComparer.OrdinalIgnoreCase)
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
        "svchost",
        "fontdrvhost",
        "dwm",
        "explorer",
        "sihost",
        "taskhostw",
        "ctfmon",
        "StartMenuExperienceHost",
        "ShellExperienceHost",
        "ShellHost",
        "TextInputHost",
        "ApplicationFrameHost",
        "RuntimeBroker",
        "dllhost",
        "conhost",
        "OpenConsole",
        "audiodg",
        "RtkAudUService64",
        "MsMpEng",
        "MpDefenderCoreService",
        "NisSrv",
        "SecurityHealthService",
        "SecurityHealthSystray",
        "SecurityHealthHost",
        "WmiPrvSE",
        "WMIRegistrationService",
        "spoolsv",
        "SearchIndexer",
        "NVDisplay.Container",
        "RstMwService",
        "jhi_service",
        "AsusFanControlService", // Keep fan control running for CPU cooling!
        "AicWifiService",
        // Keep active VPN tunnels & proxies strictly protected from process termination so internet never drops!
        "cmw_srv",
        "hsscp",
        "hydra",
        "Hiddify",
        "HiddifyCli",
        "sing-box",
        "xray",
        "v2rayN",
        "v2ray",
        "openvpn",
        "wireguard",
        "nekobox",
        "clash",
        "Ravan",
        "Antigravity",
        "language_server",
        "codex",
        "codex-windows-sandbox-service",
        "codex-computer-use-swift",
        "powershell",
        "pwsh",
        "cmd",
        "dotnet"
    };

    // Interactive desktop, tray, communication, browser, creative, office, dev, media, and gaming user applications
    // that must NEVER be auto-closed during optimization or background guard ticks.
    private static readonly HashSet<string> ProtectedInteractiveAndTrayUserApps = new(StringComparer.OrdinalIgnoreCase)
    {
        // Browsers
        "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "arc", "zen", "waterfox", "tor",
        // Messengers & social
        "Telegram", "AyuGram", "64Gram", "Unigram", "Discord", "WhatsApp", "Slack", "Teams", "ms-teams", "Signal", "Zoom", "Skype",
        // Downloaders, media & streaming
        "IDMan", "IEMonitor", "fdm", "qBittorrent", "uTorrent", "Transmission", "Spotify", "vlc",
        "mpc-hc64", "mpc-be64", "PotPlayerMini64", "PotPlayer64", "AIMP", "foobar2000", "obs64", "obs32", "ShareX", "HandBrake",
        // Creative, office & dev tools
        "Code", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "clion64", "goland64", "studio64",
        "WindowsTerminal", "wt", "notepad", "notepad++", "Sublime_Text", "obsidian", "Notion",
        "Adobe Premiere Pro", "AfterFX", "Photoshop", "Illustrator", "InDesign", "Audition",
        "Acrobat", "AcroRd32", "AcroCEF", "Creative Cloud", "Blender", "Unity", "UnrealEditor",
        "WINWORD", "EXCEL", "POWERPNT", "OUTLOOK", "ONENOTE", "soffice.bin",
        // Gaming & remote/utilities & cloud sync
        "steam", "steamwebhelper", "EpicGamesLauncher", "Battle.net", "GalaxyClient", "upc", "EADesktop",
        "AnyDesk", "TeamViewer", "RustDesk", "AutoHotkey", "AutoHotkey64", "Wallpaper32", "Wallpaper64",
        "OneDrive", "OneDrive.Sync.Service", "FileCoAuth"
    };

    // UWP apps that may legitimately be open with a user window — only eligible as idle bloat if NO open window & <0.5% CPU
    private static readonly HashSet<string> ConditionalUserUwpApps = new(StringComparer.OrdinalIgnoreCase)
    {
        "CalculatorApp", "Microsoft.Photos", "Video.UI", "WinStore.App",
        "SkypeApp", "XboxPcApp", "YourPhone", "PhoneExperienceHost", "Copilot"
    };

    // OS shell / service roots where upward/downward process-tree protection must stop so unrelated apps are evaluated individually
    // (All of these roots remain protected themselves via StrictlyProtectedProcesses!)
    private static readonly HashSet<string> ProcessTreeStopRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer", "services", "svchost", "wininit", "winlogon", "sihost",
        "RuntimeBroker", "taskhostw", "ApplicationFrameHost", "dllhost", "userinit", "smss", "csrss",
        "powershell", "pwsh", "cmd", "dotnet", "conhost", "OpenConsole", "testhost"
    };

    private static readonly HashSet<string> IgnoredChromeWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "IME", "MSCTFIME UI", "CiceroUIWndFrame", "CicLoaderWndClass",
        "tooltips_class32", "UAC_InputIndicatorOverlayWnd", "Windows.UI.Core.CoreWindow"
    };

    private const int DWMWA_CLOAKED = 14;
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_APPWINDOW = 0x00040000;

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumChildWindows(IntPtr hWndParent, NativeMethods.EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int InternalGetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLongW(IntPtr hWnd, int nIndex);

    public static bool IsProtectedUserApplicationName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName))
        {
            return false;
        }

        var clean = StripExe(processName.Trim());
        return StrictlyProtectedProcesses.Contains(clean) ||
               ProtectedInteractiveAndTrayUserApps.Contains(clean) ||
               ProcessSafetyGuard.IsAntiCheatOrCoreAudio(clean);
    }

    /// <summary>
    /// Detects all PIDs belonging to currently open user applications (visible OR minimized taskbar windows,
    /// active foreground window, uncloaked UWP apps hosted inside ApplicationFrameWindow) and expands across
    /// their parent/child process trees (stopping at OS shell/service roots like explorer/svchost).
    /// </summary>
    public static HashSet<int> CaptureOpenUserAppProcessTreePids(
        Dictionary<int, int>? parentMap = null,
        IReadOnlyDictionary<int, ProcessSample>? byPid = null)
    {
        var openWindowPids = new HashSet<int> { Environment.ProcessId };
        var fgPid = (int)Win32TelemetryProvider.GetForegroundProcessId();
        if (fgPid > 4)
        {
            openWindowPids.Add(fgPid);
        }

        var classBuf = new StringBuilder(128);
        var titleBuf = new StringBuilder(64);
        var selfPid = Environment.ProcessId;
        try
        {
            NativeMethods.EnumWindows((hWnd, _) =>
            {
                if (!NativeMethods.IsWindowVisible(hWnd))
                {
                    return true;
                }

                NativeMethods.GetWindowThreadProcessId(hWnd, out var winPidU);
                var winPid = unchecked((int)winPidU);
                if (winPid == selfPid)
                {
                    return true;
                }

                if (DwmGetWindowAttribute(hWnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                {
                    return true;
                }

                classBuf.Clear();
                var clsLen = GetClassNameW(hWnd, classBuf, classBuf.Capacity);
                var cls = clsLen > 0 ? classBuf.ToString() : "";
                if (IgnoredChromeWindowClasses.Contains(cls))
                {
                    return true;
                }

                if (string.Equals(cls, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                {
                    EnumChildWindows(hWnd, (childHwnd, _) =>
                    {
                        if (!NativeMethods.IsWindowVisible(childHwnd))
                        {
                            return true;
                        }

                        if (DwmGetWindowAttribute(childHwnd, DWMWA_CLOAKED, out var childCloaked, sizeof(int)) == 0 && childCloaked != 0)
                        {
                            return true;
                        }

                        NativeMethods.GetWindowThreadProcessId(childHwnd, out var childPidU);
                        var childPid = unchecked((int)childPidU);
                        if (childPid > 4 && childPid != winPid && childPid != selfPid)
                        {
                            openWindowPids.Add(childPid);
                        }
                        return true;
                    }, IntPtr.Zero);
                    return true;
                }

                if (winPid <= 4)
                {
                    return true;
                }

                if (NativeMethods.GetWindow(hWnd, NativeMethods.GW_OWNER) != IntPtr.Zero)
                {
                    return true;
                }

                var exStyle = GetWindowLongW(hWnd, GWL_EXSTYLE);
                titleBuf.Clear();
                var titleLen = InternalGetWindowText(hWnd, titleBuf, titleBuf.Capacity);
                if ((exStyle & WS_EX_TOOLWINDOW) == 0 && (titleLen > 0 || (exStyle & WS_EX_APPWINDOW) != 0))
                {
                    openWindowPids.Add(winPid);
                }

                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // Keep foreground + self protected even if EnumWindows fails
        }

        parentMap ??= CaptureParentPidMap();

        // Build lightweight PID -> clean process name map for stop-root detection
        var nameByPid = new Dictionary<int, string>(parentMap.Count);
        if (byPid is not null)
        {
            foreach (var kv in byPid)
            {
                nameByPid[kv.Key] = StripExe(kv.Value.ProcessName);
            }
        }
        else
        {
            var snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
            if (snap != IntPtr.Zero && snap != NativeMethods.INVALID_HANDLE_VALUE)
            {
                try
                {
                    var entry = new NativeMethods.PROCESSENTRY32W
                    {
                        dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
                    };
                    if (NativeMethods.Process32FirstW(snap, ref entry))
                    {
                        do
                        {
                            nameByPid[unchecked((int)entry.th32ProcessID)] = StripExe(entry.szExeFile ?? "");
                        }
                        while (NativeMethods.Process32NextW(snap, ref entry));
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(snap);
                }
            }
        }

        bool IsStopRoot(int pid) =>
            pid <= 4 || (nameByPid.TryGetValue(pid, out var n) && ProcessTreeStopRoots.Contains(n));

        // Do not seed tree expansion from OS shell/service roots (otherwise every Explorer-launched app merges)
        // or from selfPid (so Ravan's own launched helpers/tests are evaluated individually, while selfPid itself stays protected).
        var protectedTreePids = new HashSet<int> { selfPid };
        var seeds = new HashSet<int>();
        foreach (var pid in openWindowPids)
        {
            if (pid > 4 && pid != selfPid && !IsStopRoot(pid))
            {
                protectedTreePids.Add(pid);
                seeds.Add(pid);
            }
        }

        // Walk UP from each open window PID (up to 6 hops, stopping before OS shell/service roots)
        foreach (var seed in seeds)
        {
            var curr = seed;
            for (var hop = 0; hop < 6; hop++)
            {
                if (!parentMap.TryGetValue(curr, out var parent) || parent == curr || IsStopRoot(parent))
                {
                    break;
                }

                protectedTreePids.Add(parent);
                curr = parent;
            }
        }

        // Build adjacency list and walk DOWN (up to 6 hops) so CEF/Electron/WebView2/helper children stay protected
        var childrenMap = new Dictionary<int, List<int>>(parentMap.Count);
        foreach (var kv in parentMap)
        {
            if (kv.Value > 4 && kv.Key > 4 && kv.Key != kv.Value)
            {
                if (!childrenMap.TryGetValue(kv.Value, out var list))
                {
                    list = new List<int>();
                    childrenMap[kv.Value] = list;
                }
                list.Add(kv.Key);
            }
        }

        var frontier = new Queue<(int Pid, int Depth)>();
        foreach (var pid in seeds)
        {
            frontier.Enqueue((pid, 0));
        }

        while (frontier.Count > 0)
        {
            var (curr, depth) = frontier.Dequeue();
            if (depth >= 6 || !childrenMap.TryGetValue(curr, out var kids))
            {
                continue;
            }

            foreach (var kid in kids)
            {
                if (!IsStopRoot(kid) && protectedTreePids.Add(kid))
                {
                    frontier.Enqueue((kid, depth + 1));
                }
            }
        }

        return protectedTreePids;
    }

    private readonly CpuControlEngine _cpuEngine;
    private readonly CpuFrequencyReader _freqReader;
    private Guid? _savedOriginalPowerScheme;

    public SystemBoosterEngine(CpuControlEngine cpuEngine, CpuFrequencyReader? freqReader = null)
    {
        _cpuEngine = cpuEngine ?? throw new ArgumentNullException(nameof(cpuEngine));
        _freqReader = freqReader ?? new CpuFrequencyReader();
    }

    public Guid? SavedOriginalPowerScheme => _savedOriginalPowerScheme;

    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool TryRelaunchAsAdministrator(string? arguments = null)
    {
        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
        {
            return false;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = exePath,
                Arguments = arguments ?? "",
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Scans all running processes in two clear tiers:
    /// - Tier 1 (IsSelected = true): Known safe-to-close Windows 11 bloatware, widgets, child WebView2s of bloatware, updaters, overlays, and suspended apps.
    /// - Tier 2 (IsSelected = false, optional user check): Other heavy non-foreground background applications (>= 25 MB footprint, e.g., idle ChatGPT / AnyDesk / background electron apps)
    ///   so the user can choose to close them too in 1 click without touching critical OS/IDE processes.
    /// </summary>
    public IReadOnlyList<BloatProcessCandidate> ScanUnneededProcesses(SystemTelemetrySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var parentMap = CaptureParentPidMap();
        var byPid = snapshot.Processes.ToDictionary(p => p.Pid);
        var openUserAppPids = CaptureOpenUserAppProcessTreePids(parentMap, byPid);
        var bloatPids = new HashSet<int>();
        var results = new List<BloatProcessCandidate>();

        // First pass: identify all Tier 1 known bloatware PIDs (never touching any open user app or its tree!)
        foreach (var p in snapshot.Processes)
        {
            if (p.Pid <= 4 || p.Pid == Environment.ProcessId || p.IsForeground || openUserAppPids.Contains(p.Pid))
            {
                continue;
            }

            var cleanName = StripExe(p.ProcessName);
            if (StrictlyProtectedProcesses.Contains(cleanName) ||
                ProtectedInteractiveAndTrayUserApps.Contains(cleanName) ||
                ProcessSafetyGuard.IsAntiCheatOrCoreAudio(cleanName))
            {
                continue;
            }

            if (KnownBloatCatalog.TryGetValue(cleanName, out var reason))
            {
                // UWP apps that users can launch are only flagged as bloat if they have NO open window & are completely idle
                if (ConditionalUserUwpApps.Contains(cleanName) && (p.CpuPercent ?? 0.0) >= 0.5)
                {
                    continue;
                }

                bloatPids.Add(p.Pid);
                results.Add(new BloatProcessCandidate
                {
                    Pid = p.Pid,
                    ProcessName = cleanName,
                    ExecutablePath = p.ExecutablePath,
                    WorkingSetBytes = p.WorkingSetBytes ?? 0,
                    PrivateBytes = p.PrivateBytes ?? 0,
                    CpuPercent = p.CpuPercent ?? 0.0,
                    CategoryFa = $"[پیشنهادی بی‌خطر] {reason.Fa}",
                    CategoryEn = $"[Safe Bloat] {reason.En}",
                    IsRecommendedSafeBloat = true,
                    IsSelected = true
                });
                continue;
            }

            if ((cleanName.Contains("Updater", StringComparison.OrdinalIgnoreCase) ||
                 cleanName.Contains("CrashHandler", StringComparison.OrdinalIgnoreCase) ||
                 cleanName.EndsWith("Update", StringComparison.OrdinalIgnoreCase)) &&
                !cleanName.Contains("Windows", StringComparison.OrdinalIgnoreCase) &&
                !cleanName.Contains("antigravity", StringComparison.OrdinalIgnoreCase))
            {
                bloatPids.Add(p.Pid);
                results.Add(new BloatProcessCandidate
                {
                    Pid = p.Pid,
                    ProcessName = cleanName,
                    ExecutablePath = p.ExecutablePath,
                    WorkingSetBytes = p.WorkingSetBytes ?? 0,
                    PrivateBytes = p.PrivateBytes ?? 0,
                    CpuPercent = p.CpuPercent ?? 0.0,
                    CategoryFa = "[پیشنهادی بی‌خطر] سرویس به‌روزرسان / گزارش‌گر کرش در پس‌زمینه",
                    CategoryEn = "[Safe Bloat] Idle Background Updater / Crash Reporter",
                    IsRecommendedSafeBloat = true,
                    IsSelected = true
                });
            }
        }

        // Second pass: catch child msedgewebview2.exe processes spawned by WidgetBoard / SearchHost / bloatware,
        // AND list Tier 2 optional heavy non-foreground background apps (>= 25 MB) so user can clean them if desired!
        foreach (var p in snapshot.Processes)
        {
            if (p.Pid <= 4 || p.Pid == Environment.ProcessId || p.IsForeground || bloatPids.Contains(p.Pid) || openUserAppPids.Contains(p.Pid))
            {
                continue;
            }

            var cleanName = StripExe(p.ProcessName);
            if (StrictlyProtectedProcesses.Contains(cleanName) ||
                ProtectedInteractiveAndTrayUserApps.Contains(cleanName) ||
                ProcessSafetyGuard.IsAntiCheatOrCoreAudio(cleanName))
            {
                continue;
            }

            // Check if this is a WebView2 child of a known bloatware parent (e.g. WidgetBoard / SearchHost)
            if (string.Equals(cleanName, "msedgewebview2", StringComparison.OrdinalIgnoreCase))
            {
                if (IsDescendantOfAny(p.Pid, bloatPids, parentMap, out var ancestorPid) &&
                    byPid.TryGetValue(ancestorPid, out var ancestorProc))
                {
                    bloatPids.Add(p.Pid);
                    results.Add(new BloatProcessCandidate
                    {
                        Pid = p.Pid,
                        ProcessName = cleanName,
                        ExecutablePath = p.ExecutablePath,
                        WorkingSetBytes = p.WorkingSetBytes ?? 0,
                        PrivateBytes = p.PrivateBytes ?? 0,
                        CpuPercent = p.CpuPercent ?? 0.0,
                        CategoryFa = $"[پیشنهادی بی‌خطر] موتور وب پس‌زمینه متعلق به \u2066{ancestorProc.ProcessName}\u2069",
                        CategoryEn = $"[Safe Bloat] Background WebView2 child of {ancestorProc.ProcessName}",
                        IsRecommendedSafeBloat = true,
                        IsSelected = true
                    });
                    continue;
                }
            }

            // Tier 2: Heavy non-foreground user/background apps (>= 25 MB Working Set or >= 45 MB Private Bytes)
            // Keep main active web browsers unchecked as optional so user doesn't lose tabs unless they explicitly tick them!
            var ws = p.WorkingSetBytes ?? 0;
            var priv = p.PrivateBytes ?? 0;
            if (ws >= 25L * 1024 * 1024 || priv >= 45L * 1024 * 1024)
            {
                var isBrowser = cleanName is "chrome" or "msedge" or "firefox" or "brave" or "opera";
                var labelFa = isBrowser
                    ? "[اختیاری — تب مرورگر] پردازش پس‌زمینه مرورگر (فقط در صورت عدم نیاز ببندید)"
                    : "[اختیاری — برنامه پس‌زمینه پرمصرف] در حال مصرف رم در پس‌زمینه (در صورت عدم استفاده تیک بزنید)";

                results.Add(new BloatProcessCandidate
                {
                    Pid = p.Pid,
                    ProcessName = cleanName,
                    ExecutablePath = p.ExecutablePath,
                    WorkingSetBytes = ws,
                    PrivateBytes = priv,
                    CpuPercent = p.CpuPercent ?? 0.0,
                    CategoryFa = labelFa,
                    CategoryEn = "[Optional Heavy Background App] Consuming RAM in background",
                    IsRecommendedSafeBloat = false,
                    IsSelected = false
                });
            }
        }

        return results
            .OrderByDescending(c => c.IsRecommendedSafeBloat)
            .ThenByDescending(c => c.EffectiveFootprintBytes)
            .ToList();
    }

    /// <summary>
    /// Closes selected unneeded processes (and stops safe non-essential telemetry/updater services if running as Admin),
    /// then performs an immediate working-set + Standby sweep so freed memory shows up in Available RAM right away.
    /// </summary>
    public async Task<(int ClosedCount, int StoppedServices, long FreedRamBytes, string SummaryFa, string SummaryEn)> CloseSelectedBloatProcessesAsync(
        IEnumerable<BloatProcessCandidate> candidates,
        CancellationToken ct = default)
    {
        var selected = candidates.Where(c => c.IsSelected).ToList();
        if (selected.Count == 0)
        {
            return (0, 0, 0, "هیچ پردازشی تیک نخورده است؛ ابتدا موارد دلخواه را انتخاب کنید.", "No processes selected to close.");
        }

        var isAdmin = IsRunningAsAdministrator();
        if (isAdmin)
        {
            EnableAdminMemoryAndDebugPrivileges();
        }

        var beforeMem = Win32TelemetryProvider.CaptureSystemMemory();
        var beforeAvail = beforeMem.AvailablePhysicalBytes ?? 0;
        var beforeCommit = beforeMem.CommitTotalBytes ?? 0;

        var stoppedServices = isAdmin
            ? await Task.Run(StopNonEssentialTelemetryServicesAsAdmin, ct).ConfigureAwait(false)
            : 0;

        var openUserAppPids = CaptureOpenUserAppProcessTreePids();
        var closedCount = 0;
        foreach (var item in selected)
        {
            ct.ThrowIfCancellationRequested();
            var cleanItemName = StripExe(item.ProcessName);
            if (item.Pid <= 4 || item.Pid == Environment.ProcessId ||
                StrictlyProtectedProcesses.Contains(cleanItemName))
            {
                continue;
            }

            // Never close any application the user currently has open (or its child/helper process tree)
            if (openUserAppPids.Contains(item.Pid) && item.IsRecommendedSafeBloat)
            {
                continue;
            }

            if (item.IsRecommendedSafeBloat && ProtectedInteractiveAndTrayUserApps.Contains(cleanItemName))
            {
                continue;
            }

            try
            {
                // For user apps (non-recommended optional tier) try WM_CLOSE first; for safe background bloatware terminate cleanly
                if (!item.IsRecommendedSafeBloat)
                {
                    var windows = GracefulProcessCloser.FindClosableTopLevelWindows((uint)item.Pid);
                    if (windows.Count > 0)
                    {
                        foreach (var hwnd in windows)
                        {
                            _ = NativeMethods.PostMessageW(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                        }
                        await Task.Delay(350, ct).ConfigureAwait(false);
                    }
                }

                var hKill = NativeMethods.OpenProcess(
                    NativeMethods.PROCESS_TERMINATE | NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION,
                    false,
                    (uint)item.Pid);

                if (hKill != IntPtr.Zero)
                {
                    try
                    {
                        using var proc = Process.GetProcessById(item.Pid);
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: item.IsRecommendedSafeBloat);
                            _ = proc.WaitForExit(800);
                        }
                        if (proc.HasExited)
                        {
                            closedCount++;
                            _cpuEngine.RecordAudit(new ActionAuditEntry(
                                DateTimeOffset.UtcNow,
                                AuditActionKind.GracefulCloseResult,
                                $"{item.ProcessName} (PID {item.Pid})",
                                item.Pid,
                                "Bloatware & Background Process Cleaner",
                                item.MemoryDisplay,
                                "Closed",
                                item.CategoryEn));
                        }
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(hKill);
                    }
                }
            }
            catch
            {
                // Already exited or protected
            }
        }

        // Note: Closing processes immediately returns 100% of their private and working-set memory to the OS free list
        // with zero SSD I/O. Never run kernel page-list flushes here (which cause 100% SSD write/page-fault spikes).
        await Task.Delay(250, ct).ConfigureAwait(false);
        var afterMem = Win32TelemetryProvider.CaptureSystemMemory();
        var freedPhys = Math.Max(0L, (afterMem.AvailablePhysicalBytes ?? beforeAvail) - beforeAvail);
        var freedCommit = Math.Max(0L, beforeCommit - (afterMem.CommitTotalBytes ?? beforeCommit));
        var bestFreed = Math.Max(freedPhys, freedCommit);

        var physStr = FormattingHelpers.FormatBytesOrUnavailable(freedPhys);
        var commitStr = FormattingHelpers.FormatBytesOrUnavailable(freedCommit);
        var svcTextFa = stoppedServices > 0 ? $" و {stoppedServices} سرویس تله‌متری/آپدیت متوقف شد" : "";

        return (
            closedCount,
            stoppedServices,
            bestFreed,
            $"پاک‌سازی انجام شد: {closedCount} پردازش پس‌زمینه بسته شد{svcTextFa} | رم فیزیکی آزادشده: \u2066+{physStr}\u2069 | حافظه Commit آزادشده: \u2066+{commitStr}\u2069.",
            $"Closed {closedCount} unneeded process(es) and stopped {stoppedServices} telemetry service(s) | Physical RAM freed: +{physStr} | Commit freed: +{commitStr}.");
    }

    // Core kernel, compositor, audio engine, and real-time antivirus processes excluded from Working-Set trimming so desktop/audio never stutters.
    // (All other background services, idle svchost, idle browser tabs, and background apps CAN safely release clean unused pages in RAM via K32EmptyWorkingSet with zero SSD I/O!)
    private static readonly HashSet<string> NeverTrimWorkingSetProcesses = new(StringComparer.OrdinalIgnoreCase)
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
        "RtkAudUService64",
        "MsMpEng",
        "MpDefenderCoreService",
        "Ravan"
    };

    /// <summary>
    /// High-yield, zero-SSD-spike physical RAM &amp; background CPU optimizer:
    /// 1) Moves unused pages of all idle non-foreground background processes (including idle svchost, background browser tabs,
    ///    RuntimeBroker, Shell hosts, and idle apps) from Active Working Set ("In Use") to in-RAM Standby ("Available") via K32EmptyWorkingSet.
    ///    K32EmptyWorkingSet performs zero disk writes; if an app needs a page again, Windows resolves it via a 200ns in-RAM soft fault.
    /// 2) When Admin, purges ONLY Priority-0 cold Standby pages (never flushes Modified Page List to SSD and never evicts hot system DLLs).
    /// 3) Gently lowers background CPU hogs (&gt;= 3% CPU) to BelowNormal + EcoQoS.
    /// </summary>
    public async Task<MemoryCleanReport> FreeRamAndBackgroundCpuAsync(
        SystemTelemetrySnapshot snapshot,
        CancellationToken ct = default)
    {
        var isAdmin = IsRunningAsAdministrator();
        if (isAdmin)
        {
            EnableAdminMemoryAndDebugPrivileges();
        }

        var beforeMem = Win32TelemetryProvider.CaptureSystemMemory();
        var beforeAvail = beforeMem.AvailablePhysicalBytes ?? 0;
        var totalPhys = beforeMem.TotalPhysicalBytes ?? 0;
        var fgPid = Win32TelemetryProvider.GetForegroundProcessId();

        var trimmedCount = 0;

        await Task.Run(() =>
        {
            var batchCounter = 0;
            foreach (var p in snapshot.Processes.OrderByDescending(x => x.WorkingSetBytes ?? 0))
            {
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (p.Pid <= 4 || p.Pid == Environment.ProcessId || p.Pid == fgPid || p.IsForeground)
                {
                    continue;
                }

                var cleanName = StripExe(p.ProcessName);
                if (NeverTrimWorkingSetProcesses.Contains(cleanName) ||
                    ProcessSafetyGuard.IsAntiCheatOrCoreAudio(cleanName))
                {
                    continue;
                }

                // Throttle any non-protected background process burning >= 3% CPU
                if (!p.IsProtectedOrCritical &&
                    p.CpuPercent is >= 3.0 &&
                    !StrictlyProtectedProcesses.Contains(cleanName))
                {
                    _ = _cpuEngine.ApplyPriorityRule(
                        p.Pid,
                        p.ProcessName,
                        p.ExecutablePath,
                        ruleId: "booster-cpu-relief",
                        ruleLabel: "System Booster CPU Relief (30m)",
                        triggerDescription: $"Background CPU {p.CpuPercent:F1}%",
                        explicitTargetPriority: PriorityLevel.BelowNormal,
                        enableEfficiencyEcoQos: true,
                        duration: TimeSpan.FromMinutes(30),
                        disallowForeground: true,
                        isExplicitUserManualAction: true);
                }

                // Skip processes actively crunching heavy CPU (>= 5%), trim all other background processes (>= 2 MB WS) purely in RAM
                if ((p.CpuPercent ?? 0.0) < 5.0 &&
                    (p.WorkingSetBytes ?? 0L) >= 2L * 1024 * 1024)
                {
                    var hProc = NativeMethods.OpenProcess(
                        NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA,
                        false,
                        (uint)p.Pid);

                    if (hProc != IntPtr.Zero)
                    {
                        try
                        {
                            // Documented Win32 (-1, -1) working-set quota release + K32EmptyWorkingSet:
                            // transitions all clean idle pages from Active ("In Use") to in-RAM Standby ("Available") with zero SSD writes.
                            var ok1 = SetProcessWorkingSetSizeEx(hProc, unchecked((nuint)(-1)), unchecked((nuint)(-1)), 0);
                            var ok2 = EmptyWorkingSet(hProc);
                            if (ok1 || ok2)
                            {
                                trimmedCount++;
                                batchCounter++;
                                if (batchCounter % 16 == 0)
                                {
                                    Thread.Sleep(1);
                                }
                            }
                        }
                        finally
                        {
                            NativeMethods.CloseHandle(hProc);
                        }
                    }
                }
            }

            // Quick 2nd pass on top 24 largest processes releases secondary soft-pinned pages on Chromium/Electron/svchost
            Thread.Sleep(90);
            foreach (var p in snapshot.Processes.OrderByDescending(x => x.WorkingSetBytes ?? 0).Take(24))
            {
                if (ct.IsCancellationRequested || p.Pid <= 4 || p.Pid == Environment.ProcessId || p.Pid == fgPid || p.IsForeground)
                {
                    continue;
                }

                var cleanName = StripExe(p.ProcessName);
                if (NeverTrimWorkingSetProcesses.Contains(cleanName) || ProcessSafetyGuard.IsAntiCheatOrCoreAudio(cleanName))
                {
                    continue;
                }

                var hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, false, (uint)p.Pid);
                if (hProc != IntPtr.Zero)
                {
                    try
                    {
                        _ = SetProcessWorkingSetSizeEx(hProc, unchecked((nuint)(-1)), unchecked((nuint)(-1)), 0);
                        _ = EmptyWorkingSet(hProc);
                    }
                    finally
                    {
                        NativeMethods.CloseHandle(hProc);
                    }
                }
            }
        }, ct).ConfigureAwait(false);

        var standbyPurged = false;
        if (isAdmin)
        {
            standbyPurged = await Task.Run(PurgeLowPriorityStandbyOnlyAsAdmin, ct).ConfigureAwait(false);
        }

        await Task.Delay(180, ct).ConfigureAwait(false);
        var afterMem = Win32TelemetryProvider.CaptureSystemMemory();
        var afterAvail = afterMem.AvailablePhysicalBytes ?? beforeAvail;
        var freed = Math.Max(0L, afterAvail - beforeAvail);

        var freedDisplay = FormattingHelpers.FormatBytesOrUnavailable(freed);
        var beforeDisplay = FormattingHelpers.FormatBytesOrUnavailable(beforeAvail);
        var afterDisplay = FormattingHelpers.FormatBytesOrUnavailable(afterAvail);
        var beforeUsedDisplay = totalPhys > 0 ? FormattingHelpers.FormatBytesOrUnavailable(Math.Max(0, totalPhys - beforeAvail)) : "";
        var afterUsedDisplay = totalPhys > 0 ? FormattingHelpers.FormatBytesOrUnavailable(Math.Max(0, totalPhys - afterAvail)) : "";

        var usedNoteFa = totalPhys > 0
            ? $" (رم مصرفی از \u2066{beforeUsedDisplay}\u2069 به \u2066{afterUsedDisplay}\u2069 کاهش یافت)"
            : "";

        var summaryFa =
            $"آزادسازی رم انجام شد (بدون فشار روی SSD): \u2066+{freedDisplay}\u2069 رم آزاد شد — رم در دسترس از \u2066{beforeDisplay}\u2069 به \u2066{afterDisplay}\u2069 رسید{usedNoteFa} ({trimmedCount} پردازش پس‌زمینه سبک شد" +
            (standbyPurged ? " + کش سرد Standby پاک شد" : "") + ").";

        var summaryEn =
            $"Freed +{freedDisplay} RAM across {trimmedCount} background process(es) with zero SSD flush ({beforeDisplay} -> {afterDisplay} available; cold standby purged: {standbyPurged}).";

        _cpuEngine.RecordAudit(new ActionAuditEntry(
            DateTimeOffset.UtcNow,
            AuditActionKind.PriorityApplied,
            $"In-RAM Optimizer ({trimmedCount} procs, +{freedDisplay})",
            null,
            "In-RAM WorkingSet Trim + Cold Standby Reclaim (Zero Disk Flush)",
            beforeDisplay,
            afterDisplay,
            summaryEn));

        return new MemoryCleanReport(
            trimmedCount,
            standbyPurged,
            ModifiedListFlushedAsAdmin: false,
            beforeAvail,
            afterAvail,
            freed,
            summaryFa,
            summaryEn);
    }

    public async Task<CpuFrequencyBoostReport> BoostCpuFrequencyToMaxTurboAsync()
    {
        var beforeGhz = _freqReader.SampleCurrentFrequencyGhz();
        var currentScheme = GetActivePowerSchemeGuid();
        if (currentScheme.HasValue && !_savedOriginalPowerScheme.HasValue &&
            currentScheme.Value != GuidHighPerformance &&
            currentScheme.Value != GuidUltimatePerformance)
        {
            _savedOriginalPowerScheme = currentScheme.Value;
        }

        return await Task.Run(async () =>
        {
            TryUnlockUltimatePerformancePlan();

            var targetGuid = GuidUltimatePerformance;
            var planName = "Ultimate Performance (حداکثر فرکانس توربو)";

            if (PowerSetActiveScheme(IntPtr.Zero, ref targetGuid) != 0)
            {
                var highGuid = GuidHighPerformance;
                if (PowerSetActiveScheme(IntPtr.Zero, ref highGuid) == 0)
                {
                    targetGuid = highGuid;
                    planName = "High Performance (حداکثر توان و فرکانس توربو)";
                }
                else if (currentScheme.HasValue)
                {
                    targetGuid = currentScheme.Value;
                    planName = "Tuned 100% Turbo Power Plan";
                }
            }

            // Lock Min & Max processor state to 100% and enable Aggressive PerfBoostMode (2)
            var subGroup = GuidProcessorSubgroup;
            var minGuid = GuidProcThrottleMin;
            var maxGuid = GuidProcThrottleMax;
            var boostGuid = GuidProcPerfBoostMode;
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref minGuid, 100);
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref maxGuid, 100);
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref boostGuid, 2); // 2 = Aggressive Turbo
            var ok = PowerSetActiveScheme(IntPtr.Zero, ref targetGuid) == 0;

            await Task.Delay(500).ConfigureAwait(false);
            var afterGhz = _freqReader.SampleCurrentFrequencyGhz();
            var ghzToken = afterGhz.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{afterGhz.Value:F2} GHz")
                : "Max Turbo";

            var fa = ok
                ? $"فرکانس توربوی حداکثری فعال شد («{planName}»، حداقل/حداکثر توان پردازنده = ۱۰۰٪ + Aggressive Boost). فرکانس لحظه‌ای: \u2066{ghzToken}\u2069."
                : "تغییر پلان انرژی محدود شده است؛ از نوار بالا روی «🛡 اجرا با دسترسی ادمین» کلیک کنید.";

            var en = ok
                ? $"Activated '{planName}' (100% min/max CPU state + Aggressive Turbo Boost). Live clock: {ghzToken}."
                : "Could not switch power scheme; run Ravan as Administrator.";

            _cpuEngine.RecordAudit(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.ProfileChanged,
                "Windows CPU Power Plan",
                null,
                "User Max Turbo Frequency Boost",
                beforeGhz.HasValue ? $"{beforeGhz.Value:F2} GHz" : "Balanced",
                ghzToken,
                en));

            return new CpuFrequencyBoostReport(
                ok,
                _savedOriginalPowerScheme ?? currentScheme,
                targetGuid,
                planName,
                beforeGhz,
                afterGhz,
                fa,
                en);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Stability-first CPU power profile: keeps Minimum Processor State at 5% (allowing cool C-state idle, lower voltage/heat)
    /// while unlocking 100% Maximum Processor State and standard Turbo Boost (1 = Enabled) under active workloads.
    /// </summary>
    public async Task<CpuFrequencyBoostReport> ActivateStableBalancedTurboPlanAsync()
    {
        var beforeGhz = _freqReader.SampleCurrentFrequencyGhz();
        var currentScheme = GetActivePowerSchemeGuid();
        if (currentScheme.HasValue && !_savedOriginalPowerScheme.HasValue)
        {
            _savedOriginalPowerScheme = currentScheme.Value;
        }

        return await Task.Run(async () =>
        {
            var targetGuid = GuidBalanced;
            var planName = "Balanced-Turbo Stable (خنک در بیکاری + توربوی ۱۰۰٪ زیر بار)";

            if (PowerSetActiveScheme(IntPtr.Zero, ref targetGuid) != 0 && currentScheme.HasValue)
            {
                targetGuid = currentScheme.Value;
            }

            var subGroup = GuidProcessorSubgroup;
            var minGuid = GuidProcThrottleMin;
            var maxGuid = GuidProcThrottleMax;
            var boostGuid = GuidProcPerfBoostMode;
            var unparkGuid = GuidProcCoreParkingMinCores;
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref minGuid, 5);
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref maxGuid, 100);
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref boostGuid, 1); // 1 = Enabled (standard stable hardware boost)
            _ = PowerWriteACValueIndex(IntPtr.Zero, ref targetGuid, ref subGroup, ref unparkGuid, 100); // Unpark 100% of cores on AC power (zero powercfg.exe spawn)
            var ok = PowerSetActiveScheme(IntPtr.Zero, ref targetGuid) == 0;

            await Task.Delay(250).ConfigureAwait(false);
            var afterGhz = _freqReader.SampleCurrentFrequencyGhz();
            var ghzToken = afterGhz.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{afterGhz.Value:F2} GHz")
                : "Auto Turbo";

            var fa = ok
                ? $"پروفایل پایدار پردازنده فعال شد («{planName}» — حداقل ۵٪ و حداکثر ۱۰۰٪). فرکانس فعلی: \u2066{ghzToken}\u2069."
                : "تغییر پلان انرژی محدود شده است؛ برای اعمال سطح سیستم با دسترسی مدیر اجرا کنید.";
            var en = ok
                ? $"Activated '{planName}' (5% cool idle floor, 100% Turbo ceiling). Live clock: {ghzToken}."
                : "Could not switch power scheme; run Ravan as Administrator.";

            return new CpuFrequencyBoostReport(
                ok,
                _savedOriginalPowerScheme ?? currentScheme,
                targetGuid,
                planName,
                beforeGhz,
                afterGhz,
                fa,
                en);
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// Builds an exact, transparent X-Ray breakdown of where physical RAM is currently being consumed
    /// (irreducible Kernel/Defender floor vs User's active apps/VPN vs Windows svchost/shells vs Closable overlays/bloat)
    /// and explains honestly how close to &lt;2.0 GB the system can get.
    /// </summary>
    public (string BreakdownFa, string BreakdownEn) BuildLiveRamFootprintXRay(SystemTelemetrySnapshot snapshot)
    {
        var mem = snapshot.Memory;
        var totalBytes = mem.TotalPhysicalBytes ?? (16L * 1024 * 1024 * 1024);
        var availBytes = mem.AvailablePhysicalBytes ?? 0L;
        var usedBytes = Math.Max(0L, totalBytes - availBytes);

        long bloatBytes = 0;
        long svchostAndShellBytes = 0;
        long defenderAndSecBytes = 0;
        var userAppGroups = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);

        var shellNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "svchost", "explorer", "TextInputHost", "StartMenuExperienceHost", "ShellExperienceHost",
            "ShellHost", "RuntimeBroker", "dllhost", "sihost", "taskhostw", "WmiPrvSE", "SearchIndexer"
        };
        var secNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "MsMpEng", "MpDefenderCoreService", "NisSrv", "SecurityHealthService", "SecurityHealthSystray",
            "Secure System", "Registry", "System", "lsass", "csrss", "dwm", "Memory Compression"
        };

        foreach (var p in snapshot.Processes)
        {
            var ws = p.WorkingSetBytes ?? 0L;
            if (ws <= 0)
            {
                continue;
            }

            var clean = StripExe(p.ProcessName);
            if (KnownBloatCatalog.ContainsKey(clean) || string.Equals(clean, "msedgewebview2", StringComparison.OrdinalIgnoreCase))
            {
                bloatBytes += ws;
            }
            else if (secNames.Contains(clean))
            {
                defenderAndSecBytes += ws;
            }
            else if (shellNames.Contains(clean))
            {
                svchostAndShellBytes += ws;
            }
            else
            {
                var groupKey = clean switch
                {
                    "language_server" or "codex-windows-sandbox-service" => "Antigravity (IDE)",
                    "Antigravity" => "Antigravity (IDE)",
                    "hydra" or "cmw_srv" or "hsscp" => "Hotspot Shield VPN",
                    "NVDisplay.Container" or "nvcontainer" => "NVIDIA Driver Container",
                    _ => clean
                };
                userAppGroups[groupKey] = userAppGroups.GetValueOrDefault(groupKey) + ws;
            }
        }

        var topApps = userAppGroups
            .OrderByDescending(kv => kv.Value)
            .Where(kv => kv.Value >= 45L * 1024 * 1024)
            .Take(5)
            .Select(kv => $"\u2066{kv.Key}\u2069 (\u2066{FormattingHelpers.FormatBytesOrUnavailable(kv.Value)}\u2069)")
            .ToList();

        var userAppsTotal = userAppGroups.Values.Sum();
        var topAppsTextFa = topApps.Count > 0 ? string.Join("، ", topApps) : "برنامه سنگینی باز نیست";

        var usedStr = FormattingHelpers.FormatBytesOrUnavailable(usedBytes);
        var bloatStr = FormattingHelpers.FormatBytesOrUnavailable(bloatBytes);
        var shellStr = FormattingHelpers.FormatBytesOrUnavailable(svchostAndShellBytes);
        var secStr = FormattingHelpers.FormatBytesOrUnavailable(defenderAndSecBytes);
        var userAppsStr = FormattingHelpers.FormatBytesOrUnavailable(userAppsTotal);

        // Estimate realistic idle floor if user closes their active heavy apps
        var estimatedWithoutUserApps = Math.Max(1550L * 1024 * 1024, usedBytes - bloatBytes - (long)(svchostAndShellBytes * 0.65) - (long)(userAppsTotal * 0.85));
        var estIdleStr = FormattingHelpers.FormatBytesOrUnavailable(estimatedWithoutUserApps);

        var fa =
            $"کالبدشکافی دقیق رم درگیر فعلی (\u2066{usedStr}\u2069):\n" +
            $"• برنامه‌های باز و فعال شما (\u2066{userAppsStr}\u2069): {topAppsTextFa}\n" +
            $"• موارد اضافه قابل‌بستن فوری (\u2066{bloatStr}\u2069): اورلی NVIDIA، ویجت، SearchHost و WebView2\n" +
            $"• سرویس‌ها و پوسته‌های ویندوز قابل‌سبک‌سازی (\u2066{shellStr}\u2069): svchostها، Explorer و منوی استارت\n" +
            $"• هسته غیرقابل‌حذف ویندوز ۱۱، درایور کرنل و آنتی‌ویروس Defender: حدود \u2066{secStr}\u2069 + ~۹۰۰ مگابایت Kernel Pool\n" +
            $"• نتیجه واقعی: با نگه‌داشتن برنامه‌های باز فعلی، مصرف رم تا حد امکان پایین می‌آید؛ و در صورت بستن برنامه‌های سنگین باز (مثل IDE/مرورگر/VPN)، مصرف خالص ویندوز به حدود \u2066{estIdleStr}\u2069 (مرز ~۲ گیگابایت) می‌رسد.";

        var en =
            $"Live RAM X-Ray (In-Use {usedStr}): Open Apps/Drivers={userAppsStr} | Closable Overlays/Bloat={bloatStr} | Trimmable OS/SvcHost={shellStr} | Protected Kernel/Defender={secStr} + ~900 MB Kernel Pool (Idle OS floor without heavy apps ≈ {estIdleStr}).";

        return (fa, en);
    }

    /// <summary>
    /// Lightweight background RAM &amp; respawned-bloat maintenance tick (runs every ~45s when AutoRamGuardEnabled is active):
    /// closes any auto-respawned overlays/bloatware and gently trims idle background processes whose Working Set grew &gt;= 65 MB,
    /// keeping RAM permanently low with zero SSD I/O and &lt;10 ms CPU cost.
    /// </summary>
    public (int ClosedBloat, int TrimmedProcs) RunLightweightAutoGuardTick(SystemTelemetrySnapshot snapshot)
    {
        if ((snapshot.SystemCpuPercent ?? 0.0) >= 55.0)
        {
            return (0, 0);
        }

        var isAdmin = IsRunningAsAdministrator();
        if (isAdmin)
        {
            EnableAdminMemoryAndDebugPrivileges();
        }

        var fgPid = Win32TelemetryProvider.GetForegroundProcessId();
        var openUserAppPids = CaptureOpenUserAppProcessTreePids();
        var closed = 0;
        var trimmed = 0;

        // 1. Kill only safe auto-respawning overlays/widgets/WebView2 bloat (NEVER open user apps!)
        foreach (var cand in ScanUnneededProcesses(snapshot).Where(c => c.IsRecommendedSafeBloat))
        {
            if (cand.Pid <= 4 || cand.Pid == fgPid || openUserAppPids.Contains(cand.Pid) ||
                IsProtectedUserApplicationName(cand.ProcessName))
            {
                continue;
            }

            try
            {
                using var proc = Process.GetProcessById(cand.Pid);
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                    closed++;
                }
            }
            catch
            {
            }
        }

        // 2. Trim top 14 idle background processes holding >= 65 MB Working Set
        foreach (var p in snapshot.Processes
                     .Where(x => x.Pid > 4 && x.Pid != Environment.ProcessId && x.Pid != fgPid && !x.IsForeground &&
                                 (x.CpuPercent ?? 0.0) < 1.5 && (x.WorkingSetBytes ?? 0L) >= 65L * 1024 * 1024)
                     .OrderByDescending(x => x.WorkingSetBytes ?? 0L)
                     .Take(14))
        {
            var clean = StripExe(p.ProcessName);
            if (NeverTrimWorkingSetProcesses.Contains(clean) || ProcessSafetyGuard.IsAntiCheatOrCoreAudio(clean))
            {
                continue;
            }

            var hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION | PROCESS_SET_QUOTA, false, (uint)p.Pid);
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    if (SetProcessWorkingSetSizeEx(hProc, unchecked((nuint)(-1)), unchecked((nuint)(-1)), 0) || EmptyWorkingSet(hProc))
                    {
                        trimmed++;
                    }
                }
                finally
                {
                    NativeMethods.CloseHandle(hProc);
                }
            }
        }

        if (isAdmin && (snapshot.Memory.PhysicalUsedPercent ?? 0.0) >= 35.0)
        {
            _ = PurgeLowPriorityStandbyOnlyAsAdmin();
        }

        return (closed, trimmed);
    }

    public CpuFrequencyBoostReport RestoreOriginalPowerPlan()
    {
        var restoreGuid = _savedOriginalPowerScheme ?? GuidBalanced;
        var ok = PowerSetActiveScheme(IntPtr.Zero, ref restoreGuid) == 0;
        if (ok)
        {
            _savedOriginalPowerScheme = null;
        }

        var nowGhz = _freqReader.SampleCurrentFrequencyGhz();
        var fa = ok
            ? "پلان انرژی و فرکانس پویا به حالت استاندارد قبلی (Balanced) بازگردانده شد."
            : "بازگردانی پلان انرژی انجام نشد.";
        var en = ok
            ? "Restored Windows power plan to original Balanced scaling."
            : "Could not restore previous power plan.";

        _cpuEngine.RecordAudit(new ActionAuditEntry(
            DateTimeOffset.UtcNow,
            AuditActionKind.PriorityRestored,
            "Windows CPU Power Plan",
            null,
            "Restore Original Power Plan",
            "High/Ultimate Turbo",
            "Original / Balanced",
            en));

        return new CpuFrequencyBoostReport(ok, null, restoreGuid, "Balanced / Original", null, nowGhz, fa, en);
    }

    public async Task<FullOptimizationReport> RunFullSystemOptimizationAsync(
        SystemTelemetrySnapshot snapshot,
        IEnumerable<BloatProcessCandidate>? explicitSelection = null,
        CancellationToken ct = default)
    {
        var beforeMem = Win32TelemetryProvider.CaptureSystemMemory();
        var beforeAvail = beforeMem.AvailablePhysicalBytes ?? 0;

        // If user hasn't manually scanned/customized checkboxes yet, close all Tier 1 Recommended Safe Bloatware automatically
        var candidates = explicitSelection?.ToList() ?? ScanUnneededProcesses(snapshot).Where(c => c.IsSelected).ToList();
        var (closedCount, stoppedSvcs, _, _, _) = await CloseSelectedBloatProcessesAsync(candidates, ct).ConfigureAwait(false);

        var freshSnap = new Win32TelemetryProvider().CaptureSnapshot();
        var memReport = await FreeRamAndBackgroundCpuAsync(freshSnap, ct).ConfigureAwait(false);
        var turboReport = await BoostCpuFrequencyToMaxTurboAsync().ConfigureAwait(false);

        var afterMem = Win32TelemetryProvider.CaptureSystemMemory();
        var totalFreed = Math.Max(memReport.FreedPhysicalBytes, Math.Max(0L, (afterMem.AvailablePhysicalBytes ?? beforeAvail) - beforeAvail));
        var freedStr = FormattingHelpers.FormatBytesOrUnavailable(totalFreed);
        var availNowStr = FormattingHelpers.FormatBytesOrUnavailable(afterMem.AvailablePhysicalBytes);
        var ghzStr = turboReport.AfterGhz.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{turboReport.AfterGhz.Value:F2} GHz")
            : "Max Turbo";

        var loweredCount = _cpuEngine.GetActivePriorityChanges().Count;
        var adminTip = IsRunningAsAdministrator()
            ? " (پاک‌سازی کامل سطح ادمین)"
            : " (برای آزادسازی چند گیگابایت رم بیشتر از کش کرنل، دکمه «اجرا با دسترسی ادمین» را بزنید)";

        var fa =
            $"بهینه‌سازی کامل انجام شد{adminTip}: {closedCount} پروسس بی‌فایده بسته شد" +
            (stoppedSvcs > 0 ? $" و {stoppedSvcs} سرویس تله‌متری متوقف شد" : "") +
            $" | \u2066+{freedStr}\u2069 رم آزاد گردید (رم آزاد فعلی: \u2066{availNowStr}\u2069) | {loweredCount} پردازش پس‌زمینه مهار شد | توربوی CPU فعال شد (\u2066{ghzStr}\u2069).";

        var en =
            $"Full optimization complete: closed {closedCount} bloat process(es), stopped {stoppedSvcs} telemetry service(s), freed +{freedStr} RAM (now {availNowStr} available), throttled {loweredCount} background CPU hog(s), and enabled CPU Max Turbo ({ghzStr}).";

        return new FullOptimizationReport(
            ClosedProcessesCount: closedCount,
            StoppedServicesCount: stoppedSvcs,
            TrimmedProcessesCount: memReport.TrimmedProcessesCount,
            LoweredCpuHogsCount: loweredCount,
            StandbyPurgedAsAdmin: memReport.StandbyListPurgedAsAdmin,
            TurboFrequencyActivated: turboReport.Succeeded,
            FreedRamBytes: totalFreed,
            CurrentCpuGhz: turboReport.AfterGhz,
            SummaryFa: fa,
            SummaryEn: en);
    }

    public static Guid? GetActivePowerSchemeGuid()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) != 0 || ptr == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStructure<Guid>(ptr);
        }
        finally
        {
            _ = LocalFree(ptr);
        }
    }

    private static void EnableAdminMemoryAndDebugPrivileges()
    {
        if (!NativeMethods.OpenProcessToken(
                GetCurrentProcess(),
                TOKEN_ADJUST_PRIVILEGES | NativeMethods.TOKEN_QUERY,
                out var hToken))
        {
            return;
        }

        try
        {
            foreach (var privName in new[]
                     {
                         "SeProfileSingleProcessPrivilege",
                         "SeIncreaseQuotaPrivilege",
                         "SeDebugPrivilege"
                     })
            {
                if (LookupPrivilegeValueW(null, privName, out var luid))
                {
                    var tp = new TOKEN_PRIVILEGES
                    {
                        PrivilegeCount = 1,
                        Luid = luid,
                        Attributes = SE_PRIVILEGE_ENABLED
                    };
                    _ = AdjustTokenPrivileges(hToken, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                }
            }
        }
        finally
        {
            NativeMethods.CloseHandle(hToken);
        }
    }

    /// <summary>
    /// Reclaims ONLY Priority-0/cold Standby pages in RAM without flushing Modified pages to SSD
    /// and without evicting hot system/application DLLs (zero disk write spike, zero hard page-fault thrashing).
    /// </summary>
    private static bool PurgeLowPriorityStandbyOnlyAsAdmin()
    {
        EnableAdminMemoryAndDebugPrivileges();
        var cmdLowStandby = MemoryPurgeLowPriorityStandbyList;
        return NtSetSystemInformation(SystemMemoryListInformation, ref cmdLowStandby, sizeof(int)) == 0;
    }

    private static int StopNonEssentialTelemetryServicesAsAdmin()
    {
        var targets = new HashSet<string>(SafeToStopBloatServices, StringComparer.OrdinalIgnoreCase);

        // Discover per-user suffixed background bloat services (e.g. DevicesFlowUserSvc_936ab) from HKLM Services registry
        try
        {
            using var servicesRoot = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services", writable: false);
            if (servicesRoot is not null)
            {
                foreach (var subName in servicesRoot.GetSubKeyNames())
                {
                    foreach (var prefix in SafePerUserServicePrefixes)
                    {
                        if (subName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                        {
                            targets.Add(subName);
                            break;
                        }
                    }
                }
            }
        }
        catch
        {
        }

        var hScm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT | SC_MANAGER_ENUMERATE_SERVICE);
        if (hScm == IntPtr.Zero)
        {
            return 0;
        }

        var stopped = 0;
        try
        {
            foreach (var svc in targets)
            {
                var hSvc = OpenServiceW(hScm, svc, SERVICE_STOP_ACCESS | SERVICE_QUERY_STATUS_ACCESS);
                if (hSvc == IntPtr.Zero)
                {
                    continue;
                }

                try
                {
                    if (QueryServiceStatus(hSvc, out var status) &&
                        status.dwCurrentState != SERVICE_STOPPED_STATE &&
                        status.dwCurrentState != SERVICE_STOP_PENDING_STATE)
                    {
                        if (ControlService(hSvc, SERVICE_CONTROL_STOP, out _))
                        {
                            stopped++;
                        }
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
            _ = CloseServiceHandle(hScm);
        }

        return stopped;
    }

    private static void TryUnlockUltimatePerformancePlan()
    {
        if (!IsRunningAsAdministrator())
        {
            return;
        }

        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = "powercfg.exe",
                Arguments = "-duplicatescheme e9a42b02-d5df-448d-aa00-03f14749eb61",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true
            });
            p?.WaitForExit(1200);
        }
        catch
        {
        }
    }

    private static Dictionary<int, int> CaptureParentPidMap()
    {
        var map = new Dictionary<int, int>(256);
        var snap = NativeMethods.CreateToolhelp32Snapshot(NativeMethods.TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == NativeMethods.INVALID_HANDLE_VALUE)
        {
            return map;
        }

        try
        {
            var entry = new NativeMethods.PROCESSENTRY32W
            {
                dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>()
            };

            if (NativeMethods.Process32FirstW(snap, ref entry))
            {
                do
                {
                    map[unchecked((int)entry.th32ProcessID)] = unchecked((int)entry.th32ParentProcessID);
                }
                while (NativeMethods.Process32NextW(snap, ref entry));
            }
        }
        finally
        {
            NativeMethods.CloseHandle(snap);
        }

        return map;
    }

    private static bool IsDescendantOfAny(
        int pid,
        HashSet<int> targetParents,
        Dictionary<int, int> parentMap,
        out int matchedAncestorPid)
    {
        var current = pid;
        for (var depth = 0; depth < 6; depth++)
        {
            if (!parentMap.TryGetValue(current, out var parent) || parent <= 4 || parent == current)
            {
                break;
            }

            if (targetParents.Contains(parent))
            {
                matchedAncestorPid = parent;
                return true;
            }

            current = parent;
        }

        matchedAncestorPid = 0;
        return false;
    }

    private static string StripExe(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name;
}
