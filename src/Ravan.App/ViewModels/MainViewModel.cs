using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Data;
using Microsoft.Win32;
using Ravan.App.Infrastructure;
using Ravan.Core.Analysis;
using Ravan.Core.Booster;
using Ravan.Core.Control;
using Ravan.Core.Export;
using Ravan.Core.Localization;
using Ravan.Core.Memory;
using Ravan.Core.Models;
using Ravan.Core.Profiles;
using Ravan.Core.Sampling;
using Ravan.Core.Startup;
using Ravan.Core.Tweaks;

namespace Ravan.App.ViewModels;

public sealed class ProcessRowViewModel : ObservableObject
{
    private string _processName = "";
    private double? _cpuPercent;
    private double _cpuSortKey = -1;
    private string _cpuDisplay = "Warming up";
    private long? _workingSetBytes;
    private long _workingSetSortKey = -1;
    private string _workingSetDisplay = "Unavailable";
    private long? _privateBytes;
    private long _privateBytesSortKey = -1;
    private string _privateBytesDisplay = "Unavailable";
    private string _priorityDisplay = "Unavailable";
    private string _executablePath = "";
    private string _executablePathDisplay = "Unavailable";
    private bool _isForeground;
    private bool _isProtectedOrCritical;

    public ProcessRowViewModel(int pid, long? creationTimeFileTime)
    {
        Pid = pid;
        CreationTimeFileTime = creationTimeFileTime;
    }

    public int Pid { get; }

    public long? CreationTimeFileTime { get; private set; }

    public string ProcessName
    {
        get => _processName;
        private set => SetProperty(ref _processName, value);
    }

    public double? CpuPercent
    {
        get => _cpuPercent;
        private set => SetProperty(ref _cpuPercent, value);
    }

    public double CpuSortKey
    {
        get => _cpuSortKey;
        private set => SetProperty(ref _cpuSortKey, value);
    }

    public string CpuDisplay
    {
        get => _cpuDisplay;
        private set => SetProperty(ref _cpuDisplay, value);
    }

    public long? WorkingSetBytes
    {
        get => _workingSetBytes;
        private set => SetProperty(ref _workingSetBytes, value);
    }

    public long WorkingSetSortKey
    {
        get => _workingSetSortKey;
        private set => SetProperty(ref _workingSetSortKey, value);
    }

    public string WorkingSetDisplay
    {
        get => _workingSetDisplay;
        private set => SetProperty(ref _workingSetDisplay, value);
    }

    public long? PrivateBytes
    {
        get => _privateBytes;
        private set => SetProperty(ref _privateBytes, value);
    }

    public long PrivateBytesSortKey
    {
        get => _privateBytesSortKey;
        private set => SetProperty(ref _privateBytesSortKey, value);
    }

    public string PrivateBytesDisplay
    {
        get => _privateBytesDisplay;
        private set => SetProperty(ref _privateBytesDisplay, value);
    }

    public string PriorityDisplay
    {
        get => _priorityDisplay;
        private set => SetProperty(ref _priorityDisplay, value);
    }

    public string? RawExecutablePath => string.IsNullOrWhiteSpace(_executablePath) ? null : _executablePath;

    public string ExecutablePathDisplay
    {
        get => _executablePathDisplay;
        private set => SetProperty(ref _executablePathDisplay, value);
    }

    public bool IsForeground
    {
        get => _isForeground;
        private set => SetProperty(ref _isForeground, value);
    }

    public bool IsProtectedOrCritical
    {
        get => _isProtectedOrCritical;
        private set => SetProperty(ref _isProtectedOrCritical, value);
    }

    public string RoleBadge => IsForeground ? "Foreground" : IsProtectedOrCritical ? "Protected" : "Background";

    public string PickerDisplay => $"{ProcessName}.exe (PID {Pid} | CPU {CpuDisplay})";

    public void UpdateFrom(ProcessSample sample)
    {
        CreationTimeFileTime = sample.CreationTimeFileTime;
        ProcessName = sample.ProcessName;
        CpuPercent = sample.CpuPercent;
        CpuSortKey = sample.CpuPercent ?? (sample.IsFirstCpuSample ? -0.5 : -1.0);
        CpuDisplay = sample.CpuDisplay;
        WorkingSetBytes = sample.WorkingSetBytes;
        WorkingSetSortKey = sample.WorkingSetBytes ?? -1L;
        WorkingSetDisplay = sample.WorkingSetDisplay;
        PrivateBytes = sample.PrivateBytes;
        PrivateBytesSortKey = sample.PrivateBytes ?? -1L;
        PrivateBytesDisplay = sample.PrivateBytesDisplay;
        PriorityDisplay = sample.PriorityDisplay;
        _executablePath = sample.ExecutablePath ?? "";
        ExecutablePathDisplay = sample.ExecutablePathDisplay;
        var prevFg = IsForeground;
        var prevProt = IsProtectedOrCritical;
        IsForeground = sample.IsForeground;
        IsProtectedOrCritical = sample.IsProtectedOrCritical;
        if (prevFg != IsForeground || prevProt != IsProtectedOrCritical)
        {
            OnPropertyChanged(nameof(RoleBadge));
        }
        OnPropertyChanged(nameof(PickerDisplay));
    }
}

public sealed record ActiveChangeRowViewModel(
    bool IsJobCap,
    ProcessIdentity Identity,
    string TargetDisplay,
    string TriggerDisplay,
    string StartedAtLocalDisplay,
    string CurrentEffectDisplay);

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int ChartHistoryCapacity = 120;

    private readonly ITelemetryProvider _telemetryProvider;
    private readonly CpuControlEngine _controlEngine;
    private readonly ProfileRuleCoordinator _profileCoordinator;
    private readonly CpuFrequencyReader _frequencyReader = new();
    private readonly SystemBoosterEngine _boosterEngine;
    private readonly WindowsTweakingEngine _tweaksEngine = new();
    private readonly CommunityOptimizerEngine _communityEngine;
    private readonly MemoryDiagnosticsEngine _memoryEngine = new();
    private readonly CurrentUserStartupManager _startupManager = new();
    private readonly SystemAnalyzer _analyzer = new();
    private SystemTelemetrySnapshot? _latestSnapshot;
    private readonly BoundedRingBuffer<double> _cpuHistory = new(ChartHistoryCapacity);
    private readonly BoundedRingBuffer<double> _ramUsedHistory = new(ChartHistoryCapacity);
    private readonly BoundedRingBuffer<double> _commitUsedHistory = new(ChartHistoryCapacity);
    private readonly Dictionary<int, ProcessRowViewModel> _rowsByPid = new();
    private readonly CancellationTokenSource _backgroundLoopCts = new();

    private CancellationTokenSource? _analysisCts;
    private volatile bool _isWindowHiddenOrMinimized;
    private int _uiSortRefreshTickCounter;
    private int _lastAuditCount = -1;
    private int _lastActiveChangesCount = -1;
    private bool _isDisposed;

    private string _searchText = "";
    private int _selectedDurationSeconds = 15;
    private bool _isAnalyzing;
    private double _analysisProgressPercent;
    private string _analysisStatusText = "Ready — Click \"Analyze system\" to measure sustained resource activity without making changes.";
    private string _analysisHeadline = "System has not been analyzed in this session yet.";
    private string _analysisSummary = "Ravan runs as a standard user in read-only observation mode until you explicitly request a targeted action.";
    private string _analysisEvidence = "";
    private string _systemCpuText = "Warming up...";
    private string _availableRamText = "Unavailable";
    private string _totalRamText = "Unavailable";
    private string _commitChargeText = "Unavailable";
    private string _commitLimitText = "Unavailable";
    private string _samplingCadenceText = "1.0s active cadence";
    private string _controlFeedbackText = "No active modifications. All processes running at their default OS settings.";
    private int _processCount;
    private IReadOnlyList<double> _cpuSeries = Array.Empty<double>();
    private IReadOnlyList<double> _ramSeries = Array.Empty<double>();
    private IReadOnlyList<double> _commitSeries = Array.Empty<double>();
    private ProcessRowViewModel? _selectedProcess;

    // Phase 2 CPU Control & Job Cap properties
    private int _temporaryLeaseMinutes = 15;
    private bool _autoContentionEnabled;
    private double _sysStartThreshold = 55.0;
    private double _procStartThreshold = 15.0;
    private int _startSustainedSec = 5;
    private double _sysRecoveryThreshold = 35.0;
    private double _procRecoveryThreshold = 8.0;
    private int _recoverySustainedSec = 5;

    private string _jobLaunchPath = "";
    private string _jobLaunchArguments = "";
    private int _jobCapPercent = 25;
    private ActiveChangeRowViewModel? _selectedActiveChange;

    // Phase 3 Memory Diagnostics, Graceful Close & Startup Management properties
    private string _memoryDiagnosisHeadline = "Collecting initial memory observation window...";
    private string _memoryDiagnosisExplanation = "Distinguishing system-wide memory pressure from single-application footprints.";
    private string _memorySignalsText = "";
    private string _selectedProcessMemoryTrendText = "Select a process to inspect its sustained Private Bytes trend.";
    private string _snapshotComparisonSummaryText = "No baseline snapshot captured yet. Click \"Capture Baseline Snapshot\" to track per-process growth.";
    private string _gracefulCloseResultText = GracefulProcessCloser.PreActionUnsavedWorkWarning;
    private bool _isClosingProcess;
    private StartupAppEntry? _selectedStartupEntry;
    private string _startupFeedbackText = "Manage current-user startup apps safely with exact command & argument restoration.";

    // Phase 4 Profiles, Gaming, Battery & Rule Editor properties
    private RavanProfileKind _selectedProfile;
    private string _powerStatusText = "Checking power & EcoQoS support...";
    private string _gamingSessionStatusText = "Gaming session inactive — select Gaming profile and add game executables.";
    private string _newRuleExecutableInput = "";
    private string _newRuleNameInput = "";
    private PriorityLevel _newRulePriority = PriorityLevel.BelowNormal;
    private bool _newRuleEcoQos;
    private bool _newRuleEveryday = true;
    private bool _newRuleGaming = true;
    private bool _newRuleBattery = true;
    private SavedProcessRule? _selectedSavedRule;
    private string _customAppEntryInput = "";
    private ExecutableIdentity? _selectedGameExe;
    private ExecutableIdentity? _selectedGamingBgApp;
    private ExecutableIdentity? _selectedGamingCompanion;
    private ExecutableIdentity? _selectedBatteryApp;
    private ExecutableIdentity? _selectedExclusion;

    // Phase 5 Simple / Advanced UI, Persian RTL / English LTR, Light / Dark Theme, Follow-up Verification & CSV Export
    private bool _isAdvancedMode;
    private AppLanguage _currentLanguage = AppLanguage.English;
    private bool _isDarkTheme;
    private Dictionary<string, string> _ui = LocalizationCatalog.GetUiDictionary(AppLanguage.English);
    private AnalysisReport? _lastAnalysisReport;
    private SimpleRecommendation? _currentRecommendation;
    private string _postActionVerificationText = "";
    private bool _hasPostActionVerification;
    private ProcessRowViewModel? _selectedPickerApp;
    private bool _manualGamingSessionActive;
    private bool _allowBatteryOnAcPower;
    private string _cpuFrequencyText = "... GHz";
    private string _boosterResultText = "";
    private bool _isBoosterBusy;
    private bool _didInitialBloatScan;

    // OPeasy-compatible Windows Tweaking Utility state
    private string _tweakFeedbackText = "";
    private bool _tweakIncludeBcdTimers = true;
    private bool _tweakVisualEffects = true;
    private bool _tweakDisableTransparency = true;
    private bool _tweakDisableBackgroundUwp = true;
    private bool _tweakDisableTelemetry = true;
    private bool _tweakDisableHibernation;
    private bool _tweakRawMouse = true;
    private bool _tweakAudioDuckingOff = true;
    private bool _tweakGameModeHags = true;
    private bool _tweakGpuMaxFps = true;
    private bool _tweakGpuDisableMpo = true;
    private bool _tweakCleanupShaders = true;
    private bool _tweakCleanupWinUpdatePrefetch = true;
    private bool _tweakCleanupRecycleBin;
    private DnsPreset _selectedDnsPreset = WindowsTweakingEngine.DnsPresets[1];
    private string _pingTestResultText = "";
    private string _gameHighPriorityTargetInput = "";
    private MsiPciDeviceInfo? _selectedMsiDevice;

    // Community Optimizer Suite (WinUtil / ShutUp10++ / Process Lasso / ISLC / Blur Busters / Wintoys)
    private string _timerResolutionText = "... ms";
    private string _cpuTopologySummaryText = "";
    private string _vbsHvciStatusText = "";
    private string _memoryCompressionStatusText = "Memory Compression: Checking...";
    private bool _privDisableCopilotRecall = true;
    private bool _privDisableBingSuggest = true;
    private bool _privDisableAdActivity = true;
    private bool _privDisableFeedbackWer = true;
    private bool _islcAutoStandbyEnabled;
    private int _islcFreeThresholdMb = 1024;
    private int _islcPurgeCount;
    private DateTimeOffset _lastIslcPurgeUtc = DateTimeOffset.MinValue;
    private string _islcStatusText = "";
    private double _cpuPercentNumeric;
    private string _cpuGaugeTitle = "0%";
    private double _ramUsedPercentNumeric;
    private string _ramUsedPercentText = "0%";
    private double _commitPercentNumeric;
    private string _commitPercentText = "0%";

    public MainViewModel(
        ITelemetryProvider telemetryProvider,
        CpuControlEngine? controlEngine = null,
        ProfileRuleCoordinator? profileCoordinator = null)
    {
        _telemetryProvider = telemetryProvider;
        _controlEngine = controlEngine ?? new CpuControlEngine();
        _boosterEngine = new SystemBoosterEngine(_controlEngine, _frequencyReader);
        _communityEngine = new CommunityOptimizerEngine(_tweaksEngine.Backups);
        _profileCoordinator = profileCoordinator ?? new ProfileRuleCoordinator(_controlEngine);
        IsRunningAsAdmin = SystemBoosterEngine.IsRunningAsAdministrator();
        _selectedProfile = _profileCoordinator.ActiveProfile;
        _manualGamingSessionActive = _profileCoordinator.Settings.ManualGamingSessionActive;
        _allowBatteryOnAcPower = _profileCoordinator.Settings.AllowBatteryEfficiencyOnAcPower;
        _isAdvancedMode = _profileCoordinator.Settings.IsAdvancedMode;
        _currentLanguage = LocalizationCatalog.ParseLanguage(_profileCoordinator.Settings.LanguageCode);
        _isDarkTheme = _profileCoordinator.Settings.IsDarkTheme;
        _ui = LocalizationCatalog.GetUiDictionary(_currentLanguage);
        if (Application.Current is not null)
        {
            ThemeManager.ApplyTheme(Application.Current.Resources, _isDarkTheme, _profileCoordinator.Settings.CompactLayoutMode);
        }

        LogicalProcessorCount = Environment.ProcessorCount;
        SingleThreadSharePercent = 100.0 / LogicalProcessorCount;

        UpdateLocalizedExplanations();

        Processes = new ObservableCollection<ProcessRowViewModel>();
        ProcessesView = CollectionViewSource.GetDefaultView(Processes);
        ProcessesView.Filter = FilterProcessRow;
        ProcessesView.SortDescriptions.Add(new SortDescription(nameof(ProcessRowViewModel.CpuSortKey), ListSortDirection.Descending));
        ProcessesView.SortDescriptions.Add(new SortDescription(nameof(ProcessRowViewModel.WorkingSetSortKey), ListSortDirection.Descending));

        ActiveChanges = new ObservableCollection<ActiveChangeRowViewModel>();
        EligibleTargets = new ObservableCollection<ExecutableIdentity>();
        Exclusions = new ObservableCollection<ExecutableIdentity>();
        AuditTimeline = new ObservableCollection<ActionAuditEntry>();
        SnapshotDeltas = new ObservableCollection<ProcessSnapshotDeltaRow>();
        StartupEntries = new ObservableCollection<StartupAppEntry>();
        SavedRules = new ObservableCollection<SavedProcessRule>();
        GameExecutables = new ObservableCollection<ExecutableIdentity>();
        GamingBackgroundApps = new ObservableCollection<ExecutableIdentity>();
        GamingProtectedCompanions = new ObservableCollection<ExecutableIdentity>();
        BatteryApprovedApps = new ObservableCollection<ExecutableIdentity>();
        ProfileHistory = new ObservableCollection<ProfileHistoryEntry>();
        RunningUserApps = new ObservableCollection<ProcessRowViewModel>();
        BloatCandidates = new ObservableCollection<BloatProcessCandidate>();
        AppxBloatItems = new ObservableCollection<AppxBloatItem>();
        InstalledGpus = new ObservableCollection<InstalledGpuInfo>();
        MsiPciDevices = new ObservableCollection<MsiPciDeviceInfo>();
        UnwantedServices = new ObservableCollection<WindowsServiceItem>();
        ActiveNetworkAdapters = new ObservableCollection<NetworkAdapterInfo>();
        DnsPresetChoices = WindowsTweakingEngine.DnsPresets;
        InstalledAdobeApps = new ObservableCollection<InstalledAdobeApp>();
        CleanupBreakdown = new ObservableCollection<CleanupCategoryReport>();

        DurationChoices = new[] { 10, 15, 30, 60 };
        LeaseMinuteChoices = new[] { 5, 15, 30, 60 };
        ProfileChoices = new[] { RavanProfileKind.Everyday, RavanProfileKind.Gaming, RavanProfileKind.Battery };
        RulePriorityChoices = new[] { PriorityLevel.BelowNormal, PriorityLevel.Idle };

        AnalyzeSystemCommand = new RelayCommand(StartAnalysis, () => !IsAnalyzing);
        CancelAnalysisCommand = new RelayCommand(CancelAnalysis, () => IsAnalyzing);
        ClearSearchCommand = new RelayCommand(() => SearchText = "");

        LowerSelectedPriorityCommand = new RelayCommand(LowerSelectedPriority, () => SelectedProcess is not null);
        AddSelectedToEligibleCommand = new RelayCommand(AddSelectedToEligible, () => SelectedProcess is not null);
        AddSelectedToExclusionsCommand = new RelayCommand(AddSelectedToExclusions, () => SelectedProcess is not null);
        AttachJobCapToSelectedCommand = new RelayCommand(AttachJobCapToSelected, () => SelectedProcess is not null);

        BrowseJobExecutableCommand = new RelayCommand(BrowseJobExecutable);
        LaunchWithJobCapCommand = new RelayCommand(LaunchWithJobCap);
        UpdateSelectedJobCapCommand = new RelayCommand(UpdateSelectedJobCap, () => SelectedActiveChange is { IsJobCap: true });
        UndoSelectedActiveChangeCommand = new RelayCommand(UndoActiveChange, p => (p as ActiveChangeRowViewModel ?? SelectedActiveChange) is not null);

        ApplyHysteresisSettingsCommand = new RelayCommand(ApplyHysteresisSettings);
        TogglePauseCommand = new RelayCommand(TogglePause);
        StopRulesAndRestoreCommand = new RelayCommand(StopRulesAndRestore);

        CaptureMemorySnapshotCommand = new RelayCommand(CaptureMemorySnapshot, () => _latestSnapshot is not null);
        CompareMemorySnapshotCommand = new RelayCommand(CompareMemorySnapshot, () => _memoryEngine.SavedBaselineSnapshot is not null && _latestSnapshot is not null);
        GracefulCloseSelectedCommand = new RelayCommand(RequestGracefulCloseSelected, () => SelectedProcess is not null && !_isClosingProcess);

        RefreshStartupEntriesCommand = new RelayCommand(RefreshStartupEntries);
        DisableSelectedStartupCommand = new RelayCommand(DisableSelectedStartup, () => SelectedStartupEntry is { IsSupportedByRavan: true, IsEnabled: true });
        RestoreSelectedStartupCommand = new RelayCommand(RestoreSelectedStartup, () => SelectedStartupEntry is { IsSupportedByRavan: true, IsEnabled: false });
        OpenWindowsStartupSettingsCommand = new RelayCommand(OpenWindowsStartupSettings);

        AddSavedRuleCommand = new RelayCommand(AddSavedRule);
        ToggleSavedRuleEnabledCommand = new RelayCommand(ToggleSavedRuleEnabled, () => SelectedSavedRule is not null);
        DeleteSavedRuleCommand = new RelayCommand(DeleteSavedRule, () => SelectedSavedRule is not null);

        AddGameExeCommand = new RelayCommand(AddGameExe);
        RemoveGameExeCommand = new RelayCommand(() => { if (SelectedGameExe is not null) { _profileCoordinator.RemoveGameExecutable(SelectedGameExe); RefreshProfileCollections(); } });
        AddGamingBgCommand = new RelayCommand(AddGamingBg);
        RemoveGamingBgCommand = new RelayCommand(() => { if (SelectedGamingBgApp is not null) { _profileCoordinator.RemoveGamingBackgroundTarget(SelectedGamingBgApp); RefreshProfileCollections(); } });
        AddGamingCompanionCommand = new RelayCommand(AddGamingCompanion);
        RemoveGamingCompanionCommand = new RelayCommand(() => { if (SelectedGamingCompanion is not null) { _profileCoordinator.RemoveGamingProtectedCompanion(SelectedGamingCompanion); RefreshProfileCollections(); } });
        AddBatteryTargetCommand = new RelayCommand(AddBatteryTarget);
        RemoveBatteryTargetCommand = new RelayCommand(() => { if (SelectedBatteryApp is not null) { _profileCoordinator.RemoveBatteryTarget(SelectedBatteryApp); RefreshProfileCollections(); } });
        RemoveSelectedExclusionCommand = new RelayCommand(() => { if (SelectedExclusion is not null) { _profileCoordinator.RemoveExclusion(SelectedExclusion); RefreshControlCollections(); } });

        ToggleUiModeCommand = new RelayCommand(() => IsAdvancedMode = !IsAdvancedMode);
        ToggleLanguageCommand = new RelayCommand(ToggleLanguage);
        ToggleThemeCommand = new RelayCommand(() => IsDarkTheme = !IsDarkTheme);
        ApplyRecommendationCommand = new RelayCommand(ApplyCurrentRecommendation, () => CurrentRecommendation is { HasActionableRecommendation: true });
        UndoLatestChangeCommand = new RelayCommand(UndoLatestChange, () => ActiveChanges.Count > 0);
        ExportSnapshotCsvCommand = new RelayCommand(ExportSnapshotCsv, () => _latestSnapshot is not null);
        ExportTimelineCsvCommand = new RelayCommand(ExportTimelineCsv);

        SelectEverydayProfileCommand = new RelayCommand(() => SelectedProfile = RavanProfileKind.Everyday);
        SelectGamingProfileCommand = new RelayCommand(() => SelectedProfile = RavanProfileKind.Gaming);
        SelectBatteryProfileCommand = new RelayCommand(() => SelectedProfile = RavanProfileKind.Battery);
        BrowsePickerExeCommand = new RelayCommand(BrowsePickerExe);
        AcceptAndActivateGamingCommand = new RelayCommand(AcceptAndActivateGaming);
        AcceptAndActivateBatteryCommand = new RelayCommand(AcceptAndActivateBattery);

        RelaunchAsAdminCommand = new RelayCommand(RelaunchAsAdmin, () => !IsRunningAsAdmin);
        FullOptimizeSystemCommand = new RelayCommand(RunFullSystemOptimization, () => !_isBoosterBusy);
        FreeRamAndCpuCommand = new RelayCommand(RunFreeRamAndCpu, () => !_isBoosterBusy);
        BoostCpuFrequencyCommand = new RelayCommand(RunBoostCpuFrequency, () => !_isBoosterBusy);
        RestoreCpuFrequencyCommand = new RelayCommand(RunRestoreCpuFrequency, () => !_isBoosterBusy);
        ScanBloatProcessesCommand = new RelayCommand(RunScanBloatProcesses, () => !_isBoosterBusy);
        SelectHeavyBackgroundBloatCommand = new RelayCommand(SelectHeavyBackgroundBloat, () => !_isBoosterBusy && BloatCandidates.Count > 0);
        CloseSelectedBloatCommand = new RelayCommand(RunCloseSelectedBloat, () => !_isBoosterBusy && BloatCandidates.Count > 0);

        // OPeasy Tweaking Utility Commands
        CreateRestorePointCommand = new RelayCommand(RunCreateRestorePoint, () => !_isBoosterBusy);
        ScanAppxBloatCommand = new RelayCommand(RunScanAppxBloat, () => !_isBoosterBusy);
        RemoveAppxBloatCommand = new RelayCommand(RunRemoveAppxBloat, () => !_isBoosterBusy && AppxBloatItems.Count > 0);
        PauseWindowsUpdateCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.SetWindowsUpdatePolicy(true)));
        RestoreWindowsUpdateCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.SetWindowsUpdatePolicy(false)));
        ApplyRegBcdTweaksCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.ApplyGamingRegistryAndBcdTweaks(TweakIncludeBcdTimers)));
        RestoreRegBcdTweaksCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.RestoreRegistryAndBcdTweaks()));
        ApplyWinAndControlTweaksCommand = new RelayCommand(RunApplyWinAndControlTweaks);
        RestoreWinAndControlTweaksCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.RestoreWindowsAndControlPanelSettings()));
        ApplyThermalCoolPlanCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.ApplyThermalOptimizedCoolPowerPlan()));
        ApplyGpuTweaksCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.ApplyGpuDriverTweaks(TweakGpuMaxFps, TweakGpuDisableMpo, TweakGameModeHags)));
        RestoreGpuTweaksCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.RestoreGpuTweaks()));
        AutoOptimizeMsiAllCommand = new RelayCommand(RunAutoOptimizeMsi);
        ToggleSelectedMsiCommand = new RelayCommand(RunToggleSelectedMsi, () => SelectedMsiDevice is not null);
        SetSelectedMsiHighPrioCommand = new RelayCommand(RunSetSelectedMsiHighPrio, () => SelectedMsiDevice is not null);
        RunDeepCleanupCommand = new RelayCommand(ExecuteDeepCleanup, () => !_isBoosterBusy);
        RefreshServicesCommand = new RelayCommand(RefreshServicesList);
        DisableSelectedServicesCommand = new RelayCommand(RunDisableSelectedServices, () => !_isBoosterBusy);
        RestoreServicesCommand = new RelayCommand(RunRestoreServices, () => !_isBoosterBusy);
        ApplyNetworkTweaksCommand = new RelayCommand(RunApplyNetworkTweaks, () => !_isBoosterBusy);
        RestoreNetworkTweaksCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.RestoreNetworkTweaks()));
        RunPingTestCommand = new RelayCommand(ExecutePingTest);
        ApplyRamSvchostMergeCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.ApplyRamAndSvchostMergeTweaks()));
        RestoreRamSvchostMergeCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.RestoreRamAndSvchostTweaks()));
        ApplyAdobeHighPerfCommand = new RelayCommand(RunApplyAdobeHighPerf);
        ApplyGameHighPrioRegCommand = new RelayCommand(RunApplyGameHighPrioReg);
        ExportGameHighPrioRegFileCommand = new RelayCommand(RunExportGameHighPrioRegFile);
        RestoreAllTweaksBackupCommand = new RelayCommand(() => ApplyTweakResult(_tweaksEngine.RestoreAllTweaksToOriginal()));

        LockTimer05MsCommand = new RelayCommand(() => { ApplyTweakResult(_communityEngine.LockTimerResolution(0.5)); RefreshCommunityInspectors(); });
        LockTimer10MsCommand = new RelayCommand(() => { ApplyTweakResult(_communityEngine.LockTimerResolution(1.0)); RefreshCommunityInspectors(); });
        ReleaseTimerLockCommand = new RelayCommand(() => { ApplyTweakResult(_communityEngine.ReleaseTimerResolution()); RefreshCommunityInspectors(); });
        UnparkCpuCoresAcCommand = new RelayCommand(async () => ApplyTweakResult(await _communityEngine.UnparkCpuCoresAndDisableThrottlingOnAcAsync()));
        RestoreCoreParkingCommand = new RelayCommand(async () => ApplyTweakResult(await _communityEngine.RestoreCoreParkingAndThrottlingAsync()));
        PinSelectedProcessPCoresHighIoCommand = new RelayCommand(RunPinSelectedProcessPCoresHighIo, () => SelectedProcess is not null);
        ResetSelectedProcessAffinityCommand = new RelayCommand(RunResetSelectedProcessAffinity, () => SelectedProcess is not null);
        ApplyPrivacySuiteCommand = new RelayCommand(RunApplyPrivacySuite);
        RestorePrivacySuiteCommand = new RelayCommand(() => ApplyTweakResult(_communityEngine.RestorePrivacyAndTelemetrySuite()));
        DisableHvciCommand = new RelayCommand(() => { ApplyTweakResult(_communityEngine.SetHvciMemoryIntegrity(false)); RefreshCommunityInspectors(); });
        EnableHvciCommand = new RelayCommand(() => { ApplyTweakResult(_communityEngine.SetHvciMemoryIntegrity(true)); RefreshCommunityInspectors(); });
        ToggleMemoryCompressionCommand = new RelayCommand(RunToggleMemoryCompression);
        ApplyAdvancedTcpStackCommand = new RelayCommand(async () => ApplyTweakResult(await _communityEngine.ApplyAdvancedTcpStackAsync(true)));
        RestoreAdvancedTcpStackCommand = new RelayCommand(async () => ApplyTweakResult(await _communityEngine.ApplyAdvancedTcpStackAsync(false)));
        QuickRepairCommand = new RelayCommand(RunQuickRepairAction);
        TriggerIslcPurgeNowCommand = new RelayCommand(RunManualIslcPurgeNow);

        _ = Task.Run(RefreshTweakerHardwareAndListsAsync);
        RefreshCommunityInspectors();
        InitializeObsidianX();

        // Startup crash-recovery check for orphaned priority leases
        var recovered = _controlEngine.RecoverOrphanedLeasesOnStartup();
        if (recovered > 0)
        {
            ControlFeedbackText = $"Startup recovery: restored {recovered} orphaned priority lease(s) from a previous interrupted session.";
        }
        RefreshProfileCollections();
        RefreshControlCollections();
        RefreshStartupEntries();

        _ = RunBackgroundSamplingLoopAsync(_backgroundLoopCts.Token);
    }

    public int LogicalProcessorCount { get; }
    public double SingleThreadSharePercent { get; }
    public string CpuNormalizationExplanation { get; private set; } = "";
    public string MemoryMetricsExplanation { get; private set; } = "";
    public string JobCapTradeoffExplanation { get; private set; } = "";
    public string PriorityTradeoffExplanation { get; private set; } = "";

    private void UpdateLocalizedExplanations()
    {
        if (_currentLanguage == AppLanguage.Persian)
        {
            CpuNormalizationExplanation =
                $"مصرف \u2066100%\u2069 پردازنده یعنی هر \u2066{LogicalProcessorCount}\u2069 هسته منطقی هم‌زمان صددرصد مشغول هستند (یک حلقه تک‌رشته‌ای کامل حدود \u2066{SingleThreadSharePercent:F1}%\u2069 مصرف می‌کند). توجه: تسک‌منیجر ویندوز ۱۱ شاخص Processor Utility (مقیاس‌شده با فرکانس توربو) را نشان می‌دهد.";

            MemoryMetricsExplanation =
                "شاخص‌های حافظه هم‌پوشانی دارند و نباید با هم جمع شوند: Working Set حافظه فیزیکیِ حاضرِ هر پردازش (شامل DLLهای مشترک) است؛ Private Bytes حافظه اختصاصیِ آن پردازش است؛ و تعهد حافظه (Commit) کل حافظه مجازی وعده‌داده‌شده در RAM و Pagefile را نشان می‌دهد.";

            JobCapTradeoffExplanation =
                $"سقف سخت Windows Job Object: مخرج درصد برابر با کل {LogicalProcessorCount} پردازنده منطقی است (مثلاً ۲۵٪ معادل ۲٬۵۰۰ از ۱۰٬۰۰۰ سیکل). پردازش‌های فرزند نیز در همین بودجه شریک هستند. بده‌بستان: حتی در زمان بیکاری سیستم سقف را حفظ می‌کند و زمان تکمیل کار پس‌زمینه را افزایش می‌دهد.";

            PriorityTradeoffExplanation =
                "کاهش موقت اولویت پس‌زمینه: اولویت زمان‌بندی را ۱ پله کاهش می‌دهد (مثلاً Normal به Below Normal). در زمان آزاد بودن هسته‌ها سرعت را کم نمی‌کند، اما هنگام نیاز برنامه پیش‌زمینه، نوبت CPU را واگذار می‌کند.";

            if (_lastAnalysisReport is null)
            {
                AnalysisHeadline = "سیستم هنوز در این نشست تحلیل نشده است.";
                AnalysisSummary = "روان آماده پایش، آزادسازی حافظه رم، بستن پردازش‌های بی‌فایده و افزایش فرکانس توربوی CPU است.";
                AnalysisStatusText = "آماده — روی «بهینه‌سازی کامل سیستم» یا «تحلیل سیستم (F5)» کلیک کنید.";
                if (string.IsNullOrEmpty(_boosterResultText))
                {
                    BoosterResultText = IsRunningAsAdmin
                        ? "دسترسی ادمین فعال است: پاک‌سازی عمیق رم (Standby + Working Set)، بستن پردازش‌های اضافی و قفل فرکانس توربوی CPU آماده‌اند."
                        : "آماده بهینه‌سازی — برای پاک‌سازی عمیق‌تر کش کرنل (Standby RAM) می‌توانید برنامه را با دسترسی ادمین اجرا کنید.";
                }
            }

            if (string.IsNullOrWhiteSpace(_controlFeedbackText) ||
                _controlFeedbackText.StartsWith("No active modifications.", StringComparison.Ordinal))
            {
                ControlFeedbackText = "هیچ تغییری فعال نیست؛ تمام برنامه‌ها با تنظیمات پیش‌فرض ویندوز اجرا می‌شوند.";
            }
        }
        else
        {
            CpuNormalizationExplanation = string.Create(
                CultureInfo.InvariantCulture,
                $"100% CPU means all {LogicalProcessorCount} logical processors are 100% busy simultaneously (one full single-threaded loop = ~{SingleThreadSharePercent:F1}%). Note: Windows Task Manager displays \"% Processor Utility\" (turbo-frequency scaled), which reads higher than time-based \"% Processor Time\" during Turbo Boost.");

            MemoryMetricsExplanation =
                "Memory metrics overlap and must not be added together: Working Set is physical RAM mapped to a process (including shared DLLs); Private Bytes is memory committed exclusively for that process; System Commit Charge / Limit tracks total virtual memory promises across RAM + pagefile.";

            JobCapTradeoffExplanation = string.Create(
                CultureInfo.InvariantCulture,
                $"Windows Job Object Hard Cap: Denominator is 100% of all {LogicalProcessorCount} logical processors (e.g., 25% = 2,500/10,000 cycles ≈ {(LogicalProcessorCount * 0.25):F1} cores max). Child processes spawned by the target share the same CPU budget. Tradeoff: enforces the ceiling even when the PC is idle, increasing background task completion time.");

            PriorityTradeoffExplanation =
                "Temporary Background Priority: Lowers scheduling priority by 1 step (e.g., Normal -> Below Normal). Does not throttle throughput when spare cores exist, but yields CPU quanta immediately when your foreground app needs threads. Auto-restores on recovery, foreground focus, expiry, pause, or Undo.";

            if (_lastAnalysisReport is null)
            {
                AnalysisHeadline = "System has not been analyzed in this session yet.";
                AnalysisSummary = "Ravan is ready to analyze contention, close unneeded background bloat, reclaim RAM, and boost CPU Turbo frequency.";
                AnalysisStatusText = "Ready — Click \"Analyze system\" or use Smart System Booster below.";
                if (string.IsNullOrEmpty(_boosterResultText))
                {
                    BoosterResultText = IsRunningAsAdmin
                        ? "Administrator privileges active: full kernel Standby + Working Set RAM cleanup, bloatware closer, and max CPU Turbo power plan unlocked."
                        : "Ready — Run as Administrator to unlock deep kernel Standby List RAM purging alongside background optimization.";
                }
            }

            if (string.IsNullOrWhiteSpace(_controlFeedbackText) ||
                _controlFeedbackText.StartsWith("هیچ تغییری فعال نیست", StringComparison.Ordinal))
            {
                ControlFeedbackText = "No active modifications. All processes running at their default OS settings.";
            }
        }

        OnPropertyChanged(nameof(CpuNormalizationExplanation));
        OnPropertyChanged(nameof(MemoryMetricsExplanation));
        OnPropertyChanged(nameof(JobCapTradeoffExplanation));
        OnPropertyChanged(nameof(PriorityTradeoffExplanation));
    }
    public IReadOnlyList<int> DurationChoices { get; }
    public IReadOnlyList<int> LeaseMinuteChoices { get; }
    public IReadOnlyList<RavanProfileKind> ProfileChoices { get; }
    public IReadOnlyList<PriorityLevel> RulePriorityChoices { get; }

    public ObservableCollection<ProcessRowViewModel> Processes { get; }
    public ICollectionView ProcessesView { get; }
    public ObservableCollection<ActiveChangeRowViewModel> ActiveChanges { get; }
    public ObservableCollection<ExecutableIdentity> EligibleTargets { get; }
    public ObservableCollection<ExecutableIdentity> Exclusions { get; }
    public ObservableCollection<ActionAuditEntry> AuditTimeline { get; }
    public ObservableCollection<ProcessSnapshotDeltaRow> SnapshotDeltas { get; }
    public ObservableCollection<StartupAppEntry> StartupEntries { get; }
    public ObservableCollection<SavedProcessRule> SavedRules { get; }
    public ObservableCollection<ExecutableIdentity> GameExecutables { get; }
    public ObservableCollection<ExecutableIdentity> GamingBackgroundApps { get; }
    public ObservableCollection<ExecutableIdentity> GamingProtectedCompanions { get; }
    public ObservableCollection<ExecutableIdentity> BatteryApprovedApps { get; }
    public ObservableCollection<ProfileHistoryEntry> ProfileHistory { get; }
    public ObservableCollection<ProcessRowViewModel> RunningUserApps { get; }
    public ObservableCollection<BloatProcessCandidate> BloatCandidates { get; }
    public ObservableCollection<AppxBloatItem> AppxBloatItems { get; }
    public ObservableCollection<InstalledGpuInfo> InstalledGpus { get; }
    public ObservableCollection<MsiPciDeviceInfo> MsiPciDevices { get; }
    public ObservableCollection<WindowsServiceItem> UnwantedServices { get; }
    public ObservableCollection<NetworkAdapterInfo> ActiveNetworkAdapters { get; }
    public IReadOnlyList<DnsPreset> DnsPresetChoices { get; }
    public ObservableCollection<InstalledAdobeApp> InstalledAdobeApps { get; }
    public ObservableCollection<CleanupCategoryReport> CleanupBreakdown { get; }

    public RelayCommand AnalyzeSystemCommand { get; }
    public RelayCommand CancelAnalysisCommand { get; }
    public RelayCommand ClearSearchCommand { get; }
    public RelayCommand LowerSelectedPriorityCommand { get; }
    public RelayCommand AddSelectedToEligibleCommand { get; }
    public RelayCommand AddSelectedToExclusionsCommand { get; }
    public RelayCommand AttachJobCapToSelectedCommand { get; }
    public RelayCommand BrowseJobExecutableCommand { get; }
    public RelayCommand LaunchWithJobCapCommand { get; }
    public RelayCommand UpdateSelectedJobCapCommand { get; }
    public RelayCommand UndoSelectedActiveChangeCommand { get; }
    public RelayCommand ApplyHysteresisSettingsCommand { get; }
    public RelayCommand TogglePauseCommand { get; }
    public RelayCommand StopRulesAndRestoreCommand { get; }
    public RelayCommand CaptureMemorySnapshotCommand { get; }
    public RelayCommand CompareMemorySnapshotCommand { get; }
    public RelayCommand GracefulCloseSelectedCommand { get; }
    public RelayCommand RefreshStartupEntriesCommand { get; }
    public RelayCommand DisableSelectedStartupCommand { get; }
    public RelayCommand RestoreSelectedStartupCommand { get; }
    public RelayCommand OpenWindowsStartupSettingsCommand { get; }
    public RelayCommand AddSavedRuleCommand { get; }
    public RelayCommand ToggleSavedRuleEnabledCommand { get; }
    public RelayCommand DeleteSavedRuleCommand { get; }
    public RelayCommand AddGameExeCommand { get; }
    public RelayCommand RemoveGameExeCommand { get; }
    public RelayCommand AddGamingBgCommand { get; }
    public RelayCommand RemoveGamingBgCommand { get; }
    public RelayCommand AddGamingCompanionCommand { get; }
    public RelayCommand RemoveGamingCompanionCommand { get; }
    public RelayCommand AddBatteryTargetCommand { get; }
    public RelayCommand RemoveBatteryTargetCommand { get; }
    public RelayCommand RemoveSelectedExclusionCommand { get; }
    public RelayCommand ToggleUiModeCommand { get; }
    public RelayCommand ToggleLanguageCommand { get; }
    public RelayCommand ToggleThemeCommand { get; }
    public RelayCommand ApplyRecommendationCommand { get; }
    public RelayCommand UndoLatestChangeCommand { get; }
    public RelayCommand ExportSnapshotCsvCommand { get; }
    public RelayCommand ExportTimelineCsvCommand { get; }
    public RelayCommand SelectEverydayProfileCommand { get; }
    public RelayCommand SelectGamingProfileCommand { get; }
    public RelayCommand SelectBatteryProfileCommand { get; }
    public RelayCommand BrowsePickerExeCommand { get; }
    public RelayCommand AcceptAndActivateGamingCommand { get; }
    public RelayCommand AcceptAndActivateBatteryCommand { get; }
    public RelayCommand RelaunchAsAdminCommand { get; }
    public RelayCommand FullOptimizeSystemCommand { get; }
    public RelayCommand FreeRamAndCpuCommand { get; }
    public RelayCommand BoostCpuFrequencyCommand { get; }
    public RelayCommand RestoreCpuFrequencyCommand { get; }
    public RelayCommand ScanBloatProcessesCommand { get; }
    public RelayCommand SelectHeavyBackgroundBloatCommand { get; }
    public RelayCommand CloseSelectedBloatCommand { get; }
    public RelayCommand CreateRestorePointCommand { get; }
    public RelayCommand ScanAppxBloatCommand { get; }
    public RelayCommand RemoveAppxBloatCommand { get; }
    public RelayCommand PauseWindowsUpdateCommand { get; }
    public RelayCommand RestoreWindowsUpdateCommand { get; }
    public RelayCommand ApplyRegBcdTweaksCommand { get; }
    public RelayCommand RestoreRegBcdTweaksCommand { get; }
    public RelayCommand ApplyWinAndControlTweaksCommand { get; }
    public RelayCommand RestoreWinAndControlTweaksCommand { get; }
    public RelayCommand ApplyThermalCoolPlanCommand { get; }
    public RelayCommand ApplyGpuTweaksCommand { get; }
    public RelayCommand RestoreGpuTweaksCommand { get; }
    public RelayCommand AutoOptimizeMsiAllCommand { get; }
    public RelayCommand ToggleSelectedMsiCommand { get; }
    public RelayCommand SetSelectedMsiHighPrioCommand { get; }
    public RelayCommand RunDeepCleanupCommand { get; }
    public RelayCommand RefreshServicesCommand { get; }
    public RelayCommand DisableSelectedServicesCommand { get; }
    public RelayCommand RestoreServicesCommand { get; }
    public RelayCommand ApplyNetworkTweaksCommand { get; }
    public RelayCommand RestoreNetworkTweaksCommand { get; }
    public RelayCommand RunPingTestCommand { get; }
    public RelayCommand ApplyRamSvchostMergeCommand { get; }
    public RelayCommand RestoreRamSvchostMergeCommand { get; }
    public RelayCommand ApplyAdobeHighPerfCommand { get; }
    public RelayCommand ApplyGameHighPrioRegCommand { get; }
    public RelayCommand ExportGameHighPrioRegFileCommand { get; }
    public RelayCommand RestoreAllTweaksBackupCommand { get; }
    public RelayCommand LockTimer05MsCommand { get; }
    public RelayCommand LockTimer10MsCommand { get; }
    public RelayCommand ReleaseTimerLockCommand { get; }
    public RelayCommand UnparkCpuCoresAcCommand { get; }
    public RelayCommand RestoreCoreParkingCommand { get; }
    public RelayCommand PinSelectedProcessPCoresHighIoCommand { get; }
    public RelayCommand ResetSelectedProcessAffinityCommand { get; }
    public RelayCommand ApplyPrivacySuiteCommand { get; }
    public RelayCommand RestorePrivacySuiteCommand { get; }
    public RelayCommand DisableHvciCommand { get; }
    public RelayCommand EnableHvciCommand { get; }
    public RelayCommand ToggleMemoryCompressionCommand { get; }
    public RelayCommand ApplyAdvancedTcpStackCommand { get; }
    public RelayCommand RestoreAdvancedTcpStackCommand { get; }
    public RelayCommand QuickRepairCommand { get; }
    public RelayCommand TriggerIslcPurgeNowCommand { get; }

    public string TimerResolutionText { get => _timerResolutionText; private set => SetProperty(ref _timerResolutionText, value); }
    public string CpuTopologySummaryText { get => _cpuTopologySummaryText; private set => SetProperty(ref _cpuTopologySummaryText, value); }
    public string VbsHvciStatusText { get => _vbsHvciStatusText; private set => SetProperty(ref _vbsHvciStatusText, value); }
    public string MemoryCompressionStatusText { get => _memoryCompressionStatusText; private set => SetProperty(ref _memoryCompressionStatusText, value); }
    public bool PrivDisableCopilotRecall { get => _privDisableCopilotRecall; set => SetProperty(ref _privDisableCopilotRecall, value); }
    public bool PrivDisableBingSuggest { get => _privDisableBingSuggest; set => SetProperty(ref _privDisableBingSuggest, value); }
    public bool PrivDisableAdActivity { get => _privDisableAdActivity; set => SetProperty(ref _privDisableAdActivity, value); }
    public bool PrivDisableFeedbackWer { get => _privDisableFeedbackWer; set => SetProperty(ref _privDisableFeedbackWer, value); }
    public bool IslcAutoStandbyEnabled { get => _islcAutoStandbyEnabled; set { if (SetProperty(ref _islcAutoStandbyEnabled, value)) UpdateIslcStatusText(); } }
    public int IslcFreeThresholdMb { get => _islcFreeThresholdMb; set => SetProperty(ref _islcFreeThresholdMb, Math.Clamp(value, 256, 8192)); }
    public string IslcStatusText { get => _islcStatusText; private set => SetProperty(ref _islcStatusText, value); }
    public double CpuPercentNumeric { get => _cpuPercentNumeric; private set => SetProperty(ref _cpuPercentNumeric, value); }
    public string CpuGaugeTitle { get => _cpuGaugeTitle; private set => SetProperty(ref _cpuGaugeTitle, value); }
    public double RamUsedPercentNumeric { get => _ramUsedPercentNumeric; private set => SetProperty(ref _ramUsedPercentNumeric, value); }
    public string RamUsedPercentText { get => _ramUsedPercentText; private set => SetProperty(ref _ramUsedPercentText, value); }
    public double CommitPercentNumeric { get => _commitPercentNumeric; private set => SetProperty(ref _commitPercentNumeric, value); }
    public string CommitPercentText { get => _commitPercentText; private set => SetProperty(ref _commitPercentText, value); }

    public string TweakFeedbackText { get => _tweakFeedbackText; private set => SetProperty(ref _tweakFeedbackText, value); }
    public bool TweakIncludeBcdTimers { get => _tweakIncludeBcdTimers; set => SetProperty(ref _tweakIncludeBcdTimers, value); }
    public bool TweakVisualEffects { get => _tweakVisualEffects; set => SetProperty(ref _tweakVisualEffects, value); }
    public bool TweakDisableTransparency { get => _tweakDisableTransparency; set => SetProperty(ref _tweakDisableTransparency, value); }
    public bool TweakDisableBackgroundUwp { get => _tweakDisableBackgroundUwp; set => SetProperty(ref _tweakDisableBackgroundUwp, value); }
    public bool TweakDisableTelemetry { get => _tweakDisableTelemetry; set => SetProperty(ref _tweakDisableTelemetry, value); }
    public bool TweakDisableHibernation { get => _tweakDisableHibernation; set => SetProperty(ref _tweakDisableHibernation, value); }
    public bool TweakRawMouse { get => _tweakRawMouse; set => SetProperty(ref _tweakRawMouse, value); }
    public bool TweakAudioDuckingOff { get => _tweakAudioDuckingOff; set => SetProperty(ref _tweakAudioDuckingOff, value); }
    public bool TweakGameModeHags { get => _tweakGameModeHags; set => SetProperty(ref _tweakGameModeHags, value); }
    public bool TweakGpuMaxFps { get => _tweakGpuMaxFps; set => SetProperty(ref _tweakGpuMaxFps, value); }
    public bool TweakGpuDisableMpo { get => _tweakGpuDisableMpo; set => SetProperty(ref _tweakGpuDisableMpo, value); }
    public bool TweakCleanupShaders { get => _tweakCleanupShaders; set => SetProperty(ref _tweakCleanupShaders, value); }
    public bool TweakCleanupWinUpdatePrefetch { get => _tweakCleanupWinUpdatePrefetch; set => SetProperty(ref _tweakCleanupWinUpdatePrefetch, value); }
    public bool TweakCleanupRecycleBin { get => _tweakCleanupRecycleBin; set => SetProperty(ref _tweakCleanupRecycleBin, value); }
    public DnsPreset SelectedDnsPreset { get => _selectedDnsPreset; set => SetProperty(ref _selectedDnsPreset, value); }
    public string PingTestResultText { get => _pingTestResultText; private set => SetProperty(ref _pingTestResultText, value); }
    public string GameHighPriorityTargetInput { get => _gameHighPriorityTargetInput; set => SetProperty(ref _gameHighPriorityTargetInput, value); }

    public MsiPciDeviceInfo? SelectedMsiDevice
    {
        get => _selectedMsiDevice;
        set
        {
            if (SetProperty(ref _selectedMsiDevice, value))
            {
                ToggleSelectedMsiCommand.RaiseCanExecuteChanged();
                SetSelectedMsiHighPrioCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsRunningAsAdmin { get; }
    public bool IsNotRunningAsAdmin => !IsRunningAsAdmin;

    public string CpuFrequencyText
    {
        get => _cpuFrequencyText;
        private set => SetProperty(ref _cpuFrequencyText, value);
    }

    public string BoosterResultText
    {
        get => _boosterResultText;
        private set => SetProperty(ref _boosterResultText, value);
    }

    public bool HasBloatCandidates => BloatCandidates.Count > 0;

    public ProcessRowViewModel? SelectedPickerApp
    {
        get => _selectedPickerApp;
        set => SetProperty(ref _selectedPickerApp, value);
    }

    public bool IsGamingProfileSelected => _selectedProfile == RavanProfileKind.Gaming;
    public bool IsBatteryProfileSelected => _selectedProfile == RavanProfileKind.Battery;
    public bool IsEverydayProfileSelected => _selectedProfile == RavanProfileKind.Everyday;

    public bool ManualGamingSessionActive
    {
        get => _manualGamingSessionActive;
        set
        {
            if (SetProperty(ref _manualGamingSessionActive, value))
            {
                _profileCoordinator.SetManualGamingSession(value);
                EvaluateCurrentProfileNow();
            }
        }
    }

    public bool AllowBatteryOnAcPower
    {
        get => _allowBatteryOnAcPower;
        set
        {
            if (SetProperty(ref _allowBatteryOnAcPower, value))
            {
                _profileCoordinator.SetAllowBatteryEfficiencyOnAcPower(value);
                EvaluateCurrentProfileNow();
            }
        }
    }

    public Dictionary<string, string> Ui => _ui;

    public bool IsAdvancedMode
    {
        get => _isAdvancedMode;
        set
        {
            if (SetProperty(ref _isAdvancedMode, value))
            {
                _profileCoordinator.Settings.IsAdvancedMode = value;
                _profileCoordinator.SaveSettings();
                OnPropertyChanged(nameof(IsSimpleMode));
                OnPropertyChanged(nameof(ModeToggleButtonText));
            }
        }
    }

    public bool IsSimpleMode => !_isAdvancedMode;

    public AppLanguage CurrentLanguage
    {
        get => _currentLanguage;
        set
        {
            if (SetProperty(ref _currentLanguage, value))
            {
                _ui = LocalizationCatalog.GetUiDictionary(value);
                _profileCoordinator.Settings.LanguageCode = LocalizationCatalog.ToCode(value);
                _profileCoordinator.SaveSettings();
                UpdateLocalizedExplanations();
                UpdateLiveProfileStatusUi();
                RefreshCommunityInspectors();
                RefreshLocalizedOneClickTexts();
                RefreshExtendedLanguageDisplays();
                RefreshStartupAndErrorsLanguage();
                UpdateBloatSummaryText();
                OnPropertyChanged(nameof(ActivePageTitle));
                OnPropertyChanged(nameof(ActivePageSubtitle));
                if (_lastAnalysisReport is not null)
                {
                    CurrentRecommendation = RecommendationBuilder.Build(_lastAnalysisReport, value);
                    AnalysisHeadline = CurrentRecommendation.ObservedProblemHeadline;
                    AnalysisSummary = CurrentRecommendation.MeasuredEvidenceText;
                }
                OnPropertyChanged(nameof(Ui));
                OnPropertyChanged(nameof(WindowFlowDirection));
                OnPropertyChanged(nameof(ModeToggleButtonText));
                OnPropertyChanged(nameof(ThemeToggleButtonText));
                OnPropertyChanged(nameof(PauseButtonText));
            }
        }
    }

    public FlowDirection WindowFlowDirection =>
        _currentLanguage == AppLanguage.Persian ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public bool IsDarkTheme
    {
        get => _isDarkTheme;
        set
        {
            if (SetProperty(ref _isDarkTheme, value))
            {
                _profileCoordinator.Settings.IsDarkTheme = value;
                _profileCoordinator.SaveSettings();
                if (Application.Current is not null)
                {
                    ThemeManager.ApplyTheme(Application.Current.Resources, value, _compactLayoutMode);
                }
                OnPropertyChanged(nameof(ThemeToggleButtonText));
            }
        }
    }

    public string ModeToggleButtonText =>
        _isAdvancedMode ? _ui["ModeToggleButton_ToSimple"] : _ui["ModeToggleButton_ToAdvanced"];

    public string ThemeToggleButtonText =>
        _isDarkTheme ? _ui["ThemeToggle_ToLight"] : _ui["ThemeToggle_ToDark"];

    public SimpleRecommendation? CurrentRecommendation
    {
        get => _currentRecommendation;
        private set
        {
            if (SetProperty(ref _currentRecommendation, value))
            {
                OnPropertyChanged(nameof(HasActionableRecommendation));
                ApplyRecommendationCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool HasActionableRecommendation => CurrentRecommendation is { HasActionableRecommendation: true };

    public bool HasActiveChanges => ActiveChanges.Count > 0;

    public string PostActionVerificationText
    {
        get => _postActionVerificationText;
        private set => SetProperty(ref _postActionVerificationText, value);
    }

    public bool HasPostActionVerification
    {
        get => _hasPostActionVerification;
        private set => SetProperty(ref _hasPostActionVerification, value);
    }

    public bool IsPaused => _controlEngine.IsPaused;

    public RavanProfileKind SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (SetProperty(ref _selectedProfile, value))
            {
                _profileCoordinator.SwitchProfile(value);
                _manualGamingSessionActive = _profileCoordinator.Settings.ManualGamingSessionActive;
                _allowBatteryOnAcPower = _profileCoordinator.Settings.AllowBatteryEfficiencyOnAcPower;
                OnPropertyChanged(nameof(ManualGamingSessionActive));
                OnPropertyChanged(nameof(AllowBatteryOnAcPower));
                OnPropertyChanged(nameof(IsEverydayProfileSelected));
                OnPropertyChanged(nameof(IsGamingProfileSelected));
                OnPropertyChanged(nameof(IsBatteryProfileSelected));

                ControlFeedbackText = _currentLanguage == AppLanguage.Persian
                    ? $"پروفایل فعال به «{value}» تغییر یافت."
                    : $"Active profile switched to {value}.";

                EvaluateCurrentProfileNow();
            }
        }
    }

    public string PowerStatusText
    {
        get => _powerStatusText;
        private set => SetProperty(ref _powerStatusText, value);
    }

    public string GamingSessionStatusText
    {
        get => _gamingSessionStatusText;
        private set => SetProperty(ref _gamingSessionStatusText, value);
    }

    public string NewRuleExecutableInput
    {
        get => _newRuleExecutableInput;
        set => SetProperty(ref _newRuleExecutableInput, value);
    }

    public string NewRuleNameInput
    {
        get => _newRuleNameInput;
        set => SetProperty(ref _newRuleNameInput, value);
    }

    public PriorityLevel NewRulePriority
    {
        get => _newRulePriority;
        set => SetProperty(ref _newRulePriority, value);
    }

    public bool NewRuleEcoQos
    {
        get => _newRuleEcoQos;
        set => SetProperty(ref _newRuleEcoQos, value);
    }

    public bool NewRuleEveryday
    {
        get => _newRuleEveryday;
        set => SetProperty(ref _newRuleEveryday, value);
    }

    public bool NewRuleGaming
    {
        get => _newRuleGaming;
        set => SetProperty(ref _newRuleGaming, value);
    }

    public bool NewRuleBattery
    {
        get => _newRuleBattery;
        set => SetProperty(ref _newRuleBattery, value);
    }

    public SavedProcessRule? SelectedSavedRule
    {
        get => _selectedSavedRule;
        set
        {
            if (SetProperty(ref _selectedSavedRule, value))
            {
                ToggleSavedRuleEnabledCommand.RaiseCanExecuteChanged();
                DeleteSavedRuleCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string CustomAppEntryInput
    {
        get => _customAppEntryInput;
        set => SetProperty(ref _customAppEntryInput, value);
    }

    public ExecutableIdentity? SelectedGameExe
    {
        get => _selectedGameExe;
        set => SetProperty(ref _selectedGameExe, value);
    }

    public ExecutableIdentity? SelectedGamingBgApp
    {
        get => _selectedGamingBgApp;
        set => SetProperty(ref _selectedGamingBgApp, value);
    }

    public ExecutableIdentity? SelectedGamingCompanion
    {
        get => _selectedGamingCompanion;
        set => SetProperty(ref _selectedGamingCompanion, value);
    }

    public ExecutableIdentity? SelectedBatteryApp
    {
        get => _selectedBatteryApp;
        set => SetProperty(ref _selectedBatteryApp, value);
    }

    public ExecutableIdentity? SelectedExclusion
    {
        get => _selectedExclusion;
        set => SetProperty(ref _selectedExclusion, value);
    }

    public string MemoryDiagnosisHeadline
    {
        get => _memoryDiagnosisHeadline;
        private set => SetProperty(ref _memoryDiagnosisHeadline, value);
    }

    public string MemoryDiagnosisExplanation
    {
        get => _memoryDiagnosisExplanation;
        private set => SetProperty(ref _memoryDiagnosisExplanation, value);
    }

    public string MemorySignalsText
    {
        get => _memorySignalsText;
        private set => SetProperty(ref _memorySignalsText, value);
    }

    public string SelectedProcessMemoryTrendText
    {
        get => _selectedProcessMemoryTrendText;
        private set => SetProperty(ref _selectedProcessMemoryTrendText, value);
    }

    public string SnapshotComparisonSummaryText
    {
        get => _snapshotComparisonSummaryText;
        private set => SetProperty(ref _snapshotComparisonSummaryText, value);
    }

    public string GracefulCloseResultText
    {
        get => _gracefulCloseResultText;
        private set => SetProperty(ref _gracefulCloseResultText, value);
    }

    public StartupAppEntry? SelectedStartupEntry
    {
        get => _selectedStartupEntry;
        set
        {
            if (SetProperty(ref _selectedStartupEntry, value))
            {
                DisableSelectedStartupCommand.RaiseCanExecuteChanged();
                RestoreSelectedStartupCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string StartupFeedbackText
    {
        get => _startupFeedbackText;
        private set => SetProperty(ref _startupFeedbackText, value);
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                ProcessesView.Refresh();
            }
        }
    }

    public int SelectedDurationSeconds
    {
        get => _selectedDurationSeconds;
        set => SetProperty(ref _selectedDurationSeconds, value);
    }

    public bool IsAnalyzing
    {
        get => _isAnalyzing;
        private set
        {
            if (SetProperty(ref _isAnalyzing, value))
            {
                AnalyzeSystemCommand.RaiseCanExecuteChanged();
                CancelAnalysisCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public double AnalysisProgressPercent
    {
        get => _analysisProgressPercent;
        private set => SetProperty(ref _analysisProgressPercent, value);
    }

    public string AnalysisStatusText
    {
        get => _analysisStatusText;
        private set => SetProperty(ref _analysisStatusText, value);
    }

    public string AnalysisHeadline
    {
        get => _analysisHeadline;
        private set => SetProperty(ref _analysisHeadline, value);
    }

    public string AnalysisSummary
    {
        get => _analysisSummary;
        private set => SetProperty(ref _analysisSummary, value);
    }

    public string AnalysisEvidence
    {
        get => _analysisEvidence;
        private set => SetProperty(ref _analysisEvidence, value);
    }

    public string SystemCpuText
    {
        get => _systemCpuText;
        private set => SetProperty(ref _systemCpuText, value);
    }

    public string AvailableRamText
    {
        get => _availableRamText;
        private set => SetProperty(ref _availableRamText, value);
    }

    public string TotalRamText
    {
        get => _totalRamText;
        private set => SetProperty(ref _totalRamText, value);
    }

    public string CommitChargeText
    {
        get => _commitChargeText;
        private set => SetProperty(ref _commitChargeText, value);
    }

    public string CommitLimitText
    {
        get => _commitLimitText;
        private set => SetProperty(ref _commitLimitText, value);
    }

    public string SamplingCadenceText
    {
        get => _samplingCadenceText;
        private set => SetProperty(ref _samplingCadenceText, value);
    }

    public string ControlFeedbackText
    {
        get => _controlFeedbackText;
        private set => SetProperty(ref _controlFeedbackText, value);
    }

    public int ProcessCount
    {
        get => _processCount;
        private set => SetProperty(ref _processCount, value);
    }

    public IReadOnlyList<double> CpuSeries
    {
        get => _cpuSeries;
        private set => SetProperty(ref _cpuSeries, value);
    }

    public IReadOnlyList<double> RamSeries
    {
        get => _ramSeries;
        private set => SetProperty(ref _ramSeries, value);
    }

    public IReadOnlyList<double> CommitSeries
    {
        get => _commitSeries;
        private set => SetProperty(ref _commitSeries, value);
    }

    public ProcessRowViewModel? SelectedProcess
    {
        get => _selectedProcess;
        set
        {
            if (SetProperty(ref _selectedProcess, value))
            {
                LowerSelectedPriorityCommand.RaiseCanExecuteChanged();
                AddSelectedToEligibleCommand.RaiseCanExecuteChanged();
                AddSelectedToExclusionsCommand.RaiseCanExecuteChanged();
                AttachJobCapToSelectedCommand.RaiseCanExecuteChanged();
                GracefulCloseSelectedCommand.RaiseCanExecuteChanged();
                PinSelectedProcessPCoresHighIoCommand?.RaiseCanExecuteChanged();
                ResetSelectedProcessAffinityCommand?.RaiseCanExecuteChanged();
                UpdateSelectedProcessMemoryTrend();
                if (value?.RawExecutablePath is { Length: > 0 } path && string.IsNullOrWhiteSpace(JobLaunchPath))
                {
                    JobLaunchPath = path;
                }
            }
        }
    }

    public int TemporaryLeaseMinutes
    {
        get => _temporaryLeaseMinutes;
        set => SetProperty(ref _temporaryLeaseMinutes, value);
    }

    public bool AutoContentionEnabled
    {
        get => _autoContentionEnabled;
        set
        {
            if (SetProperty(ref _autoContentionEnabled, value))
            {
                _controlEngine.AutoContentionEnabled = value;
                ControlFeedbackText = value
                    ? "Automated contention priority management enabled for eligible background apps."
                    : "Automated contention priority management disabled; active contention grants restored.";
                RefreshControlCollections();
            }
        }
    }

    public double SysStartThreshold
    {
        get => _sysStartThreshold;
        set => SetProperty(ref _sysStartThreshold, Math.Clamp(value, 10, 99));
    }

    public double ProcStartThreshold
    {
        get => _procStartThreshold;
        set => SetProperty(ref _procStartThreshold, Math.Clamp(value, 2, 95));
    }

    public int StartSustainedSec
    {
        get => _startSustainedSec;
        set => SetProperty(ref _startSustainedSec, Math.Clamp(value, 1, 120));
    }

    public double SysRecoveryThreshold
    {
        get => _sysRecoveryThreshold;
        set => SetProperty(ref _sysRecoveryThreshold, Math.Clamp(value, 5, 90));
    }

    public double ProcRecoveryThreshold
    {
        get => _procRecoveryThreshold;
        set => SetProperty(ref _procRecoveryThreshold, Math.Clamp(value, 1, 80));
    }

    public int RecoverySustainedSec
    {
        get => _recoverySustainedSec;
        set => SetProperty(ref _recoverySustainedSec, Math.Clamp(value, 1, 120));
    }

    public string JobLaunchPath
    {
        get => _jobLaunchPath;
        set => SetProperty(ref _jobLaunchPath, value);
    }

    public string JobLaunchArguments
    {
        get => _jobLaunchArguments;
        set => SetProperty(ref _jobLaunchArguments, value);
    }

    public int JobCapPercent
    {
        get => _jobCapPercent;
        set => SetProperty(ref _jobCapPercent, Math.Clamp(value, 1, 99));
    }

    public ActiveChangeRowViewModel? SelectedActiveChange
    {
        get => _selectedActiveChange;
        set
        {
            if (SetProperty(ref _selectedActiveChange, value))
            {
                UpdateSelectedJobCapCommand.RaiseCanExecuteChanged();
                UndoSelectedActiveChangeCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string PauseButtonText =>
        _controlEngine.IsPaused ? _ui["ResumeRules"] : _ui["PauseRules"];

    public void SetWindowReducedActivityMode(bool isHiddenOrMinimized)
    {
        _isWindowHiddenOrMinimized = isHiddenOrMinimized;
        UpdateLocalizedCadenceText();
    }

    private void LowerSelectedPriority()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var res = _controlEngine.ApplyPriorityRule(
            pid: SelectedProcess.Pid,
            processName: SelectedProcess.ProcessName,
            executablePath: SelectedProcess.RawExecutablePath,
            ruleId: "manual-temp-priority",
            ruleLabel: $"Temporary Priority ({TemporaryLeaseMinutes}m)",
            triggerDescription: "User manual action",
            duration: TimeSpan.FromMinutes(TemporaryLeaseMinutes),
            disallowForeground: true,
            isExplicitUserManualAction: true);

        ControlFeedbackText = res.Message;
        RefreshControlCollections();
    }

    private void AddSelectedToEligible()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var id = ExecutableIdentity.FromProcess(SelectedProcess.ProcessName, SelectedProcess.RawExecutablePath);
        _controlEngine.AddEligibleContentionTarget(id);
        ControlFeedbackText = $"Added '{id.DisplayName}' to eligible background contention targets.";
        RefreshControlCollections();
    }

    private void AddSelectedToExclusions()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var id = ExecutableIdentity.FromProcess(SelectedProcess.ProcessName, SelectedProcess.RawExecutablePath);
        _profileCoordinator.AddExclusion(id);
        ControlFeedbackText = $"Added '{id.DisplayName}' to protected exclusions (any active Ravan priority lease restored).";
        RefreshControlCollections();
    }

    private void AttachJobCapToSelected()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var res = _controlEngine.JobController.AttachCpuCapToRunningProcess(
            SelectedProcess.Pid,
            SelectedProcess.ProcessName,
            SelectedProcess.RawExecutablePath,
            JobCapPercent,
            _controlEngine.GetUserExclusions());

        _controlEngine.RecordAudit(new ActionAuditEntry(
            DateTimeOffset.UtcNow,
            res.Succeeded ? AuditActionKind.JobCapApplied : AuditActionKind.ActionDenied,
            $"{SelectedProcess.ProcessName} (PID {SelectedProcess.Pid})",
            SelectedProcess.Pid,
            "Attach Job Object CPU Cap",
            "Uncapped",
            res.Succeeded ? $"{JobCapPercent}% hard cap" : "Unchanged",
            res.Message));

        ControlFeedbackText = res.Message;
        RefreshControlCollections();
    }

    private void BrowseJobExecutable()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*",
            Title = "Select Executable to Launch with CPU Cap"
        };
        if (dlg.ShowDialog() == true)
        {
            JobLaunchPath = dlg.FileName;
        }
    }

    private void LaunchWithJobCap()
    {
        var res = _controlEngine.JobController.LaunchWithCpuCap(
            JobLaunchPath.Trim().Trim('"'),
            string.IsNullOrWhiteSpace(JobLaunchArguments) ? null : JobLaunchArguments.Trim(),
            workingDirectory: null,
            capPercent: JobCapPercent);

        _controlEngine.RecordAudit(new ActionAuditEntry(
            DateTimeOffset.UtcNow,
            res.Succeeded ? AuditActionKind.JobCapApplied : AuditActionKind.ActionDenied,
            res.CapInfo is not null ? $"{res.CapInfo.ProcessName} (PID {res.CapInfo.Identity.Pid})" : JobLaunchPath,
            res.CapInfo?.Identity.Pid,
            "Launch with Job Object CPU Cap",
            "Not running",
            res.Succeeded ? $"{JobCapPercent}% hard cap" : "Launch failed",
            res.Message));

        ControlFeedbackText = res.Message;
        RefreshControlCollections();
    }

    private void UpdateSelectedJobCap()
    {
        if (SelectedActiveChange is not { IsJobCap: true } item)
        {
            return;
        }

        var res = _controlEngine.JobController.UpdateCpuCap(item.Identity, JobCapPercent);
        _controlEngine.RecordAudit(new ActionAuditEntry(
            DateTimeOffset.UtcNow,
            res.Succeeded ? AuditActionKind.JobCapUpdated : AuditActionKind.ActionDenied,
            item.TargetDisplay,
            item.Identity.Pid,
            "Live Job Object CPU Cap adjustment",
            item.CurrentEffectDisplay,
            res.Succeeded ? $"{JobCapPercent}% hard cap" : "Unchanged",
            res.Message));

        ControlFeedbackText = res.Message;
        RefreshControlCollections();
    }

    private void UndoActiveChange(object? param)
    {
        var item = param as ActiveChangeRowViewModel ?? SelectedActiveChange;
        if (item is null)
        {
            return;
        }

        if (item.IsJobCap)
        {
            var res = _controlEngine.JobController.RemoveCpuCap(item.Identity);
            _controlEngine.RecordAudit(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.JobCapRemoved,
                item.TargetDisplay,
                item.Identity.Pid,
                "User removed CPU cap",
                item.CurrentEffectDisplay,
                "Uncapped (running)",
                res.Message));
            ControlFeedbackText = res.Message;
        }
        else
        {
            var res = _controlEngine.UndoAllForProcess(item.Identity, "User clicked Undo");
            ControlFeedbackText = res.Message;
        }

        RefreshControlCollections();
    }

    private void ApplyHysteresisSettings()
    {
        _controlEngine.Hysteresis.UpdateThresholds(new ContentionThresholds(
            SysStartThreshold,
            ProcStartThreshold,
            StartSustainedSec,
            SysRecoveryThreshold,
            ProcRecoveryThreshold,
            RecoverySustainedSec));

        ControlFeedbackText = string.Create(
            CultureInfo.InvariantCulture,
            $"Updated contention hysteresis: start >= {SysStartThreshold:F0}% sys / {ProcStartThreshold:F0}% proc for {StartSustainedSec}s; recover <= {SysRecoveryThreshold:F0}% sys or {ProcRecoveryThreshold:F0}% proc for {RecoverySustainedSec}s.");
    }

    private void TogglePause()
    {
        if (_controlEngine.IsPaused)
        {
            _controlEngine.ResumeOptimizations();
            ControlFeedbackText = "Resumed optimization rules.";
        }
        else
        {
            _controlEngine.PauseOptimizations(TimeSpan.FromMinutes(15));
            ControlFeedbackText = "Paused rules for 15 minutes and restored all owned priority adjustments.";
        }

        OnPropertyChanged(nameof(PauseButtonText));
        RefreshControlCollections();
    }

    private void StopRulesAndRestore()
    {
        _autoContentionEnabled = false;
        _manualGamingSessionActive = false;
        _allowBatteryOnAcPower = false;
        OnPropertyChanged(nameof(AutoContentionEnabled));
        OnPropertyChanged(nameof(ManualGamingSessionActive));
        OnPropertyChanged(nameof(AllowBatteryOnAcPower));

        _profileCoordinator.StopAllActiveSessionsAndRules();
        if (_communityEngine.IsTimerLockedByRavan)
        {
            _ = _communityEngine.ReleaseTimerResolution();
        }
        IslcAutoStandbyEnabled = false;
        if (_boosterEngine.SavedOriginalPowerScheme.HasValue)
        {
            _ = _boosterEngine.RestoreOriginalPowerPlan();
        }
        var (prioCount, jobCount) = _controlEngine.StopRulesAndRestoreAll();
        OnPropertyChanged(nameof(PauseButtonText));
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"همه قواعد متوقف شد: {prioCount} تغییر اولویت بازگردانی و {jobCount} سقف CPU برداشته شد."
            : $"Stopped all rules: restored {prioCount} priority lease(s) and removed {jobCount} CPU cap(s).";
        RefreshProfileCollections();
        RefreshControlCollections();
    }

    private void RefreshControlCollections()
    {
        ActiveChanges.Clear();
        foreach (var prio in _controlEngine.GetActivePriorityChanges())
        {
            ActiveChanges.Add(new ActiveChangeRowViewModel(
                IsJobCap: false,
                Identity: prio.Identity,
                TargetDisplay: $"{prio.ProcessName} (PID {prio.Identity.Pid})",
                TriggerDisplay: prio.TriggerSummary,
                StartedAtLocalDisplay: prio.StartedAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                CurrentEffectDisplay: prio.CurrentEffectSummary));
        }

        foreach (var cap in _controlEngine.JobController.GetActiveCaps())
        {
            ActiveChanges.Add(new ActiveChangeRowViewModel(
                IsJobCap: true,
                Identity: cap.Identity,
                TargetDisplay: $"{cap.ProcessName} (PID {cap.Identity.Pid})",
                TriggerDisplay: cap.TriggerDescription,
                StartedAtLocalDisplay: cap.AppliedAtUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                CurrentEffectDisplay: cap.EffectSummary));
        }

        EligibleTargets.Clear();
        foreach (var t in _controlEngine.GetEligibleContentionTargets())
        {
            EligibleTargets.Add(t);
        }

        Exclusions.Clear();
        foreach (var e in _controlEngine.GetUserExclusions())
        {
            Exclusions.Add(e);
        }

        AuditTimeline.Clear();
        var fullAudit = _controlEngine.GetAuditTimeline();
        foreach (var entry in fullAudit.Reverse().Take(100))
        {
            AuditTimeline.Add(entry);
        }

        _lastActiveChangesCount = ActiveChanges.Count;
        _lastAuditCount = fullAudit.Count;
        OnPropertyChanged(nameof(HasActiveChanges));
        UndoLatestChangeCommand?.RaiseCanExecuteChanged();
    }

    private bool FilterProcessRow(object obj)
    {
        if (string.IsNullOrWhiteSpace(_searchText))
        {
            return true;
        }

        if (obj is not ProcessRowViewModel row)
        {
            return false;
        }

        var term = _searchText.Trim();
        return row.ProcessName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
               row.Pid.ToString(CultureInfo.InvariantCulture).Contains(term, StringComparison.OrdinalIgnoreCase) ||
               row.ExecutablePathDisplay.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunBackgroundSamplingLoopAsync(CancellationToken ct)
    {
        try
        {
            var first = await Task.Run(_telemetryProvider.CaptureSnapshot, ct).ConfigureAwait(false);
            await DispatchSnapshotAsync(first).ConfigureAwait(false);

            await Task.Delay(450, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                if (!IsAnalyzing)
                {
                    var snap = await Task.Run(() =>
                    {
                        var s = _telemetryProvider.CaptureSnapshot();
                        _profileCoordinator.EvaluateTick(s);
                        _memoryEngine.RecordTelemetryTick(s);
                        return s;
                    }, ct).ConfigureAwait(false);
                    await DispatchSnapshotAsync(snap).ConfigureAwait(false);
                    await DispatchExtendedTelemetryAsync(ct).ConfigureAwait(false);
                }

                var delayMs = _isWindowHiddenOrMinimized ? 3500 : _monitoringRefreshIntervalMs;
                await Task.Delay(delayMs, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task DispatchSnapshotAsync(SystemTelemetrySnapshot snapshot)
    {
        if (snapshot.SystemCpuPercent.HasValue)
        {
            _cpuHistory.Add(snapshot.SystemCpuPercent.Value);
        }

        if (snapshot.Memory.PhysicalUsedPercent.HasValue)
        {
            _ramUsedHistory.Add(snapshot.Memory.PhysicalUsedPercent.Value);
        }

        if (snapshot.Memory.CommitPercent.HasValue)
        {
            _commitUsedHistory.Add(snapshot.Memory.CommitPercent.Value);
        }

        var app = Application.Current;
        if (app is null)
        {
            return;
        }

        await app.Dispatcher.InvokeAsync(() => ApplySnapshotOnUiThread(snapshot));
    }

    private void ApplySnapshotOnUiThread(SystemTelemetrySnapshot snapshot)
    {
        if (_isDisposed)
        {
            return;
        }

        SystemCpuText = snapshot.SystemCpuPercent.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{snapshot.SystemCpuPercent.Value:F1}%")
            : "Warming up...";

        var ghz = _frequencyReader.SampleCurrentFrequencyGhz();
        CpuFrequencyText = _frequencyReader.FormatFrequencyDisplay(ghz);

        var timerInfo = _communityEngine.ReadTimerResolution();
        TimerResolutionText = timerInfo.IsLockedByRavan
            ? $"{timerInfo.CurrentMs:F2} ms (Locked)"
            : $"{timerInfo.CurrentMs:F2} ms";

        EvaluateIslcAutoStandbyGuard(snapshot);

        AvailableRamText = FormattingHelpers.FormatBytesOrUnavailable(snapshot.Memory.AvailablePhysicalBytes);
        TotalRamText = FormattingHelpers.FormatBytesOrUnavailable(snapshot.Memory.TotalPhysicalBytes);
        CommitChargeText = FormattingHelpers.FormatBytesOrUnavailable(snapshot.Memory.CommitTotalBytes);
        CommitLimitText = FormattingHelpers.FormatBytesOrUnavailable(snapshot.Memory.CommitLimitBytes);
        ProcessCount = snapshot.Processes.Count;

        UpdateSystemStatus(snapshot);
        OnPropertyChanged(nameof(TotalRamSubtitleText));
        OnPropertyChanged(nameof(CommitLimitSubtitleText));

        if (snapshot.SystemCpuPercent.HasValue)
        {
            var cpuPct = Math.Clamp(snapshot.SystemCpuPercent.Value, 0.0, 100.0);
            CpuPercentNumeric = cpuPct;
            CpuGaugeTitle = string.Create(CultureInfo.InvariantCulture, $"{cpuPct:F1}%");
        }
        if (snapshot.Memory.PhysicalUsedPercent.HasValue)
        {
            var ramPct = Math.Clamp(snapshot.Memory.PhysicalUsedPercent.Value, 0.0, 100.0);
            RamUsedPercentNumeric = ramPct;
            RamUsedPercentText = string.Create(CultureInfo.InvariantCulture, $"{ramPct:F0}%");
            OnPropertyChanged(nameof(RamUsedSubtitleText));
        }
        if (snapshot.Memory.CommitPercent.HasValue)
        {
            var cPct = Math.Clamp(snapshot.Memory.CommitPercent.Value, 0.0, 100.0);
            CommitPercentNumeric = cPct;
            CommitPercentText = string.Create(CultureInfo.InvariantCulture, $"{cPct:F0}%");
        }

        if (_isWindowHiddenOrMinimized)
        {
            return;
        }

        CpuSeries = _cpuHistory.ToArray();
        RamSeries = _ramUsedHistory.ToArray();
        CommitSeries = _commitUsedHistory.ToArray();

        var listStructureChanged = false;
        var seenPids = new HashSet<int>(snapshot.Processes.Count);
        foreach (var proc in snapshot.Processes)
        {
            seenPids.Add(proc.Pid);
            if (_rowsByPid.TryGetValue(proc.Pid, out var existingRow))
            {
                if (existingRow.CreationTimeFileTime != proc.CreationTimeFileTime)
                {
                    Processes.Remove(existingRow);
                    var replacement = new ProcessRowViewModel(proc.Pid, proc.CreationTimeFileTime);
                    replacement.UpdateFrom(proc);
                    _rowsByPid[proc.Pid] = replacement;
                    Processes.Add(replacement);
                    listStructureChanged = true;
                }
                else
                {
                    existingRow.UpdateFrom(proc);
                }
            }
            else
            {
                var row = new ProcessRowViewModel(proc.Pid, proc.CreationTimeFileTime);
                row.UpdateFrom(proc);
                _rowsByPid[proc.Pid] = row;
                Processes.Add(row);
                listStructureChanged = true;
            }
        }

        List<int>? exited = null;
        foreach (var kvp in _rowsByPid)
        {
            if (!seenPids.Contains(kvp.Key))
            {
                exited ??= new List<int>();
                exited.Add(kvp.Key);
            }
        }

        if (exited is not null)
        {
            foreach (var pid in exited)
            {
                if (_rowsByPid.Remove(pid, out var deadRow))
                {
                    Processes.Remove(deadRow);
                    listStructureChanged = true;
                }
            }
        }

        // Re-sort DataGrid view every 3s only when Process Manager or Memory view is active (lazy UI efficiency)
        _uiSortRefreshTickCounter++;
        var needsProcessSort = _isAdvancedMode && (_activePageIndex == 3 || _activePageIndex == 2);
        if (needsProcessSort && (listStructureChanged || (_uiSortRefreshTickCounter % 3 == 0)))
        {
            var prevSelectedPid = _selectedProcess?.Pid;
            ProcessesView.Refresh();
            if (prevSelectedPid.HasValue && _selectedProcess is null && _rowsByPid.TryGetValue(prevSelectedPid.Value, out var keepRow))
            {
                SelectedProcess = keepRow;
            }
        }

        if (!_isAdvancedMode || _activePageIndex == 4 || _activePageIndex == 6 || RunningUserApps.Count == 0)
        {
            if (listStructureChanged || RunningUserApps.Count == 0)
            {
                RefreshRunningUserAppsPicker();
            }
        }

        if (!_didInitialBloatScan && snapshot.Processes.Count > 10)
        {
            _didInitialBloatScan = true;
            PopulateBloatListFromSnapshot(snapshot);
        }

        var currentActiveCount = _controlEngine.GetActivePriorityChanges().Count + _controlEngine.JobController.GetActiveCaps().Count;
        var currentAuditCount = _controlEngine.GetAuditTimeline().Count;
        if (currentActiveCount != _lastActiveChangesCount || currentAuditCount != _lastAuditCount)
        {
            RefreshControlCollections();
        }

        RefreshMemoryDiagnosticsUi(snapshot);
        UpdateLiveProfileStatusUi();
        OnPropertyChanged(nameof(PauseButtonText));
    }

    public void NotifyOsPowerStatusChanged()
    {
        if (_latestSnapshot is not null)
        {
            _profileCoordinator.EvaluateTick(_latestSnapshot);
        }
        UpdateLiveProfileStatusUi();
        RefreshControlCollections();
    }

    private void UpdateLiveProfileStatusUi()
    {
        var power = _profileCoordinator.GetCurrentPowerState();
        if (_currentLanguage == AppLanguage.Persian)
        {
            var ecoFa = power.SupportsEcoQosEfficiencyMode ? "فعال" : "غیرفعال";
            if (!power.HasSystemBattery)
            {
                PowerStatusText = $"برق مستقیم دسکتاپ (باتری فیزیکی شناسایی نشد؛ پشتیبانی ویندوز ۱۱ از EcoQoS: {ecoFa})";
            }
            else if (power.IsOnBatteryPower)
            {
                PowerStatusText = $"در حال کار با باتری ({(power.BatteryLifePercent?.ToString(CultureInfo.InvariantCulture) ?? "?")}٪ باقی‌مانده؛ EcoQoS: {ecoFa})";
            }
            else
            {
                PowerStatusText = $"متصل به برق شهر ({(power.BatteryLifePercent?.ToString(CultureInfo.InvariantCulture) ?? "100")}٪ شارژ؛ EcoQoS: {ecoFa})";
            }
        }
        else
        {
            PowerStatusText = power.StatusSummary;
        }

        var gs = _profileCoordinator.GetGamingSessionStatus();
        if (gs.IsSessionActive)
        {
            GamingSessionStatusText = _currentLanguage == AppLanguage.Persian
                ? $"جلسه گیمینگ فعال است ({string.Join(", ", gs.RunningGameDescriptions)}) — {gs.ActiveBackgroundRulesCount} پردازش پس‌زمینه محدود شده است."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"GAMING SESSION ACTIVE ({string.Join(", ", gs.RunningGameDescriptions)}) — {gs.ActiveBackgroundRulesCount} background process rule(s) active.");
        }
        else
        {
            GamingSessionStatusText = SelectedProfile == RavanProfileKind.Gaming
                ? (_currentLanguage == AppLanguage.Persian
                    ? "پروفایل گیمینگ آماده است — برنامه پس‌زمینه را انتخاب کرده و روی «پذیرش و فعال‌سازی حالت گیمینگ» بزنید (یا بازی خود را به لیست بازی‌ها اضافه کنید)."
                    : "Gaming profile ready — pick a background app and click 'Accept & Activate Gaming Mode' (or add a game exe to auto-trigger).")
                : (_currentLanguage == AppLanguage.Persian
                    ? $"پروفایل فعال: {SelectedProfile}"
                    : $"Active Profile: {SelectedProfile}");
        }
    }

    private void RefreshRunningUserAppsPicker()
    {
        var previousPid = _selectedPickerApp?.Pid;
        var candidates = _rowsByPid.Values
            .Where(r => !r.IsProtectedOrCritical && r.Pid != Environment.ProcessId)
            .OrderBy(r => r.IsForeground ? 1 : 0)
            .ThenByDescending(r => r.CpuSortKey)
            .ThenByDescending(r => r.WorkingSetSortKey)
            .Take(60)
            .ToList();

        RunningUserApps.Clear();
        foreach (var c in candidates)
        {
            RunningUserApps.Add(c);
        }

        if (previousPid.HasValue)
        {
            _selectedPickerApp = RunningUserApps.FirstOrDefault(r => r.Pid == previousPid.Value);
        }

        _selectedPickerApp ??= RunningUserApps.FirstOrDefault(r => !r.IsForeground) ?? RunningUserApps.FirstOrDefault();
        OnPropertyChanged(nameof(SelectedPickerApp));
    }

    private void EvaluateCurrentProfileNow()
    {
        if (_latestSnapshot is not null)
        {
            _profileCoordinator.EvaluateTick(_latestSnapshot);
        }
        RefreshProfileCollections();
        RefreshControlCollections();
    }

    private void BrowsePickerExe()
    {
        var dlg = new OpenFileDialog
        {
            Filter = "Applications (*.exe)|*.exe|All files (*.*)|*.*",
            Title = _currentLanguage == AppLanguage.Persian
                ? "انتخاب فایل اجرایی برنامه یا بازی"
                : "Select Application or Game Executable"
        };
        if (dlg.ShowDialog() == true)
        {
            CustomAppEntryInput = dlg.FileName;
        }
    }

    private void AcceptAndActivateGaming()
    {
        if (_selectedProfile != RavanProfileKind.Gaming)
        {
            _selectedProfile = RavanProfileKind.Gaming;
            _profileCoordinator.SwitchProfile(RavanProfileKind.Gaming, "User accepted Gaming Mode");
            OnPropertyChanged(nameof(SelectedProfile));
            OnPropertyChanged(nameof(IsEverydayProfileSelected));
            OnPropertyChanged(nameof(IsGamingProfileSelected));
            OnPropertyChanged(nameof(IsBatteryProfileSelected));
        }

        var id = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (id is not null &&
            !_profileCoordinator.Settings.GameExecutables.Contains(id) &&
            !_profileCoordinator.Settings.GamingProtectedCompanionApps.Contains(id))
        {
            _profileCoordinator.AddGamingBackgroundTarget(id);
        }

        _manualGamingSessionActive = true;
        OnPropertyChanged(nameof(ManualGamingSessionActive));
        _profileCoordinator.SetManualGamingSession(true);
        EvaluateCurrentProfileNow();

        var activeCount = ActiveChanges.Count;
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"حالت گیمینگ پذیرفته و فعال شد ({activeCount} تغییر فعال؛ برنامه‌های بازی، صدا، ضدتقلب و استریم محافظت می‌شوند)."
            : $"Gaming mode accepted and activated ({activeCount} active rule(s) applied; games, audio, anti-cheat, and streaming apps protected).";
    }

    private void AcceptAndActivateBattery()
    {
        if (_selectedProfile != RavanProfileKind.Battery)
        {
            _selectedProfile = RavanProfileKind.Battery;
            _profileCoordinator.SwitchProfile(RavanProfileKind.Battery, "User accepted Battery Efficiency Mode");
            OnPropertyChanged(nameof(SelectedProfile));
            OnPropertyChanged(nameof(IsEverydayProfileSelected));
            OnPropertyChanged(nameof(IsGamingProfileSelected));
            OnPropertyChanged(nameof(IsBatteryProfileSelected));
        }

        var id = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (id is not null)
        {
            _profileCoordinator.AddBatteryTarget(id);
        }

        // Enable AC override automatically when accepted on a desktop / plugged-in PC so user sees immediate effect
        if (!_profileCoordinator.GetCurrentPowerState().IsOnBatteryPower)
        {
            _allowBatteryOnAcPower = true;
            OnPropertyChanged(nameof(AllowBatteryOnAcPower));
            _profileCoordinator.SetAllowBatteryEfficiencyOnAcPower(true);
        }

        EvaluateCurrentProfileNow();

        var activeCount = ActiveChanges.Count;
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"حالت باتری / بهره‌وری (EcoQoS) پذیرفته و فعال شد ({activeCount} تغییر فعال اعمال شد)."
            : $"Battery / Efficiency mode (EcoQoS) accepted and activated ({activeCount} active rule(s) applied).";
    }

    private ExecutableIdentity? ResolveInputOrSelectedIdentity(bool allowFallbackToPicker = true)
    {
        var typed = !string.IsNullOrWhiteSpace(CustomAppEntryInput)
            ? CustomAppEntryInput
            : NewRuleExecutableInput;

        if (!string.IsNullOrWhiteSpace(typed))
        {
            var raw = typed.Trim().Trim('"');
            var hasSlash = raw.Contains('\\') || raw.Contains('/');
            var id = hasSlash
                ? ExecutableIdentity.FromProcess(Path.GetFileNameWithoutExtension(raw), raw)
                : ExecutableIdentity.FromProcess(raw, null);
            CustomAppEntryInput = "";
            NewRuleExecutableInput = "";
            return id;
        }

        if (SelectedProcess is not null && !SelectedProcess.IsProtectedOrCritical)
        {
            return ExecutableIdentity.FromProcess(SelectedProcess.ProcessName, SelectedProcess.RawExecutablePath);
        }

        if (allowFallbackToPicker && SelectedPickerApp is not null)
        {
            return ExecutableIdentity.FromProcess(SelectedPickerApp.ProcessName, SelectedPickerApp.RawExecutablePath);
        }

        return SelectedGamingBgApp ?? SelectedBatteryApp ?? SelectedGameExe;
    }

    private void AddSavedRule()
    {
        var target = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (target is null)
        {
            ControlFeedbackText = _currentLanguage == AppLanguage.Persian
                ? "لطفاً یک برنامه را از لیست کشویی انتخاب کنید یا نام فایل اجرایی آن را وارد نمایید."
                : "Select a running application from the picker or enter an executable name/path.";
            return;
        }

        // Ensure at least the currently active profile is checked if user unchecked all three boxes
        if (!NewRuleEveryday && !NewRuleGaming && !NewRuleBattery)
        {
            NewRuleEveryday = _selectedProfile == RavanProfileKind.Everyday;
            NewRuleGaming = _selectedProfile == RavanProfileKind.Gaming;
            NewRuleBattery = _selectedProfile == RavanProfileKind.Battery;
        }

        var rule = new SavedProcessRule
        {
            Name = string.IsNullOrWhiteSpace(NewRuleNameInput)
                ? $"{target.DisplayName} -> {PriorityHelper.ToDisplayString(NewRulePriority)}"
                : NewRuleNameInput.Trim(),
            TargetExecutable = target,
            TargetPriority = NewRulePriority,
            EnableEfficiencyEcoQos = NewRuleEcoQos,
            ApplyInEveryday = NewRuleEveryday,
            ApplyInGaming = NewRuleGaming,
            ApplyInBattery = NewRuleBattery,
            AcceptedByUser = true,
            IsEnabled = true
        };

        _profileCoordinator.AddOrUpdateSavedRule(rule);
        NewRuleExecutableInput = "";
        NewRuleNameInput = "";
        EvaluateCurrentProfileNow();

        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"قانون «{rule.Name}» ذخیره، پذیرفته (Accept) و بلافاصله اعمال شد."
            : $"Saved, accepted, and applied rule '{rule.Name}'.";
    }

    private void ToggleSavedRuleEnabled()
    {
        if (SelectedSavedRule is null)
        {
            return;
        }

        SelectedSavedRule.IsEnabled = !SelectedSavedRule.IsEnabled;
        _profileCoordinator.AddOrUpdateSavedRule(SelectedSavedRule);
        ControlFeedbackText = $"Rule '{SelectedSavedRule.Name}' is now {(SelectedSavedRule.IsEnabled ? "Enabled" : "Disabled")}.";
        RefreshProfileCollections();
        RefreshControlCollections();
    }

    private void DeleteSavedRule()
    {
        if (SelectedSavedRule is null)
        {
            return;
        }

        var name = SelectedSavedRule.Name;
        if (_profileCoordinator.RemoveSavedRule(SelectedSavedRule.RuleId))
        {
            ControlFeedbackText = $"Deleted rule '{name}' and restored any owned priority grants.";
            RefreshProfileCollections();
            RefreshControlCollections();
        }
    }

    private void AddGameExe()
    {
        var id = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (id is null)
        {
            ControlFeedbackText = _currentLanguage == AppLanguage.Persian
                ? "لطفاً ابتدا یک برنامه/بازی را از لیست کشویی انتخاب کنید یا مسیر آن را وارد کنید."
                : "Select a running game process or type a game executable name/path first.";
            return;
        }
        _profileCoordinator.AddGameExecutable(id);
        EvaluateCurrentProfileNow();
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"«{id.DisplayName}» به فهرست بازی‌ها اضافه شد."
            : $"Added '{id.DisplayName}' to Game Executables.";
    }

    private void AddGamingBg()
    {
        var id = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (id is null)
        {
            ControlFeedbackText = _currentLanguage == AppLanguage.Persian
                ? "لطفاً یک برنامه پس‌زمینه را انتخاب کنید."
                : "Select a process or type an executable name/path to add to Gaming background apps.";
            return;
        }
        _profileCoordinator.AddGamingBackgroundTarget(id);
        EvaluateCurrentProfileNow();
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"«{id.DisplayName}» به برنامه‌های پس‌زمینه گیمینگ اضافه شد."
            : $"Added '{id.DisplayName}' to Gaming eligible background targets.";
    }

    private void AddGamingCompanion()
    {
        var id = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (id is null)
        {
            ControlFeedbackText = _currentLanguage == AppLanguage.Persian
                ? "لطفاً برنامه‌ای را برای محافظت در حالت بازی انتخاب کنید."
                : "Select a process or type an executable name/path to protect during Gaming.";
            return;
        }
        _profileCoordinator.AddGamingProtectedCompanion(id);
        EvaluateCurrentProfileNow();
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"«{id.DisplayName}» به برنامه‌های محافظت‌شده گیمینگ اضافه شد."
            : $"Protected '{id.DisplayName}' during Gaming sessions.";
    }

    private void AddBatteryTarget()
    {
        var id = ResolveInputOrSelectedIdentity(allowFallbackToPicker: true);
        if (id is null)
        {
            ControlFeedbackText = _currentLanguage == AppLanguage.Persian
                ? "لطفاً یک برنامه را برای حالت بهره‌وری باتری انتخاب کنید."
                : "Select a process or type an executable name/path for Battery efficiency mode.";
            return;
        }
        _profileCoordinator.AddBatteryTarget(id);
        EvaluateCurrentProfileNow();
        ControlFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"«{id.DisplayName}» به لیست بهره‌وری باتری اضافه شد."
            : $"Added '{id.DisplayName}' to Battery efficiency targets.";
    }

    private void RefreshProfileCollections()
    {
        var s = _profileCoordinator.Settings;

        SavedRules.Clear();
        foreach (var r in s.SavedRules)
        {
            SavedRules.Add(r);
        }

        GameExecutables.Clear();
        foreach (var g in s.GameExecutables)
        {
            GameExecutables.Add(g);
        }

        GamingBackgroundApps.Clear();
        foreach (var bg in s.GamingEligibleBackgroundApps)
        {
            GamingBackgroundApps.Add(bg);
        }

        GamingProtectedCompanions.Clear();
        foreach (var c in s.GamingProtectedCompanionApps)
        {
            GamingProtectedCompanions.Add(c);
        }

        BatteryApprovedApps.Clear();
        foreach (var b in s.BatteryApprovedBackgroundApps)
        {
            BatteryApprovedApps.Add(b);
        }

        ProfileHistory.Clear();
        foreach (var h in _profileCoordinator.GetProfileHistory().Reverse())
        {
            ProfileHistory.Add(h);
        }

        UpdateLiveProfileStatusUi();
    }

    private void RefreshMemoryDiagnosticsUi(SystemTelemetrySnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        CaptureMemorySnapshotCommand.RaiseCanExecuteChanged();
        CompareMemorySnapshotCommand.RaiseCanExecuteChanged();
        ExportSnapshotCsvCommand?.RaiseCanExecuteChanged();

        var diag = _memoryEngine.EvaluateCurrentWindow();
        MemoryDiagnosisHeadline = diag.Headline;
        MemoryDiagnosisExplanation = diag.Explanation;
        MemorySignalsText = string.Join("  |  ", diag.TriggeringSignals);
        UpdateSelectedProcessMemoryTrend();
    }

    private void UpdateSelectedProcessMemoryTrend()
    {
        if (SelectedProcess?.CreationTimeFileTime is not > 0)
        {
            SelectedProcessMemoryTrendText = SelectedProcess is null
                ? "Select a process to inspect its sustained Private Bytes trend."
                : $"'{SelectedProcess.ProcessName}' (PID {SelectedProcess.Pid}): Private Bytes trend unavailable (protected process).";
            return;
        }

        var id = new ProcessIdentity(SelectedProcess.Pid, SelectedProcess.CreationTimeFileTime.Value);
        var trend = _memoryEngine.EvaluateProcessTrend(id, SelectedProcess.ProcessName);
        SelectedProcessMemoryTrendText = $"{SelectedProcess.ProcessName} (PID {SelectedProcess.Pid}): {trend.Explanation}";
    }

    private void CaptureMemorySnapshot()
    {
        if (_latestSnapshot is null)
        {
            return;
        }

        var pt = _memoryEngine.CaptureBaselineSnapshot(_latestSnapshot);
        CompareMemorySnapshotCommand.RaiseCanExecuteChanged();
        SnapshotComparisonSummaryText = string.Create(
            CultureInfo.InvariantCulture,
            $"Baseline captured at {pt.CapturedAtUtc.ToLocalTime():HH:mm:ss} — Available RAM: {FormattingHelpers.FormatBytesOrUnavailable(pt.SystemMemory.AvailablePhysicalBytes)}, Commit: {FormattingHelpers.FormatBytesOrUnavailable(pt.SystemMemory.CommitTotalBytes)}. Click \"Compare with Current\" after running a workload.");
    }

    private void CompareMemorySnapshot()
    {
        var baseline = _memoryEngine.SavedBaselineSnapshot;
        if (baseline is null || _latestSnapshot is null)
        {
            return;
        }

        var diff = MemoryDiagnosticsEngine.CompareSnapshots(baseline, _latestSnapshot);
        SnapshotDeltas.Clear();
        foreach (var row in diff.ProcessDeltas.Take(35))
        {
            SnapshotDeltas.Add(row);
        }

        SnapshotComparisonSummaryText = string.Create(
            CultureInfo.InvariantCulture,
            $"Compared over {diff.Elapsed.TotalSeconds:F1}s: System Available RAM {FormattingHelpers.FormatSignedBytesDelta(diff.AvailablePhysicalDeltaBytes ?? 0)}, System Commit {FormattingHelpers.FormatSignedBytesDelta(diff.CommitChargeDeltaBytes ?? 0)}. Top process Private Bytes deltas listed below.");
    }

    private async void RequestGracefulCloseSelected()
    {
        if (SelectedProcess is null || _isClosingProcess)
        {
            return;
        }

        var targetPid = SelectedProcess.Pid;
        var targetName = SelectedProcess.ProcessName;
        var targetPath = SelectedProcess.RawExecutablePath;

        var confirm = MessageBox.Show(
            $"{GracefulProcessCloser.PreActionUnsavedWorkWarning}\n\nSend a graceful close request (WM_CLOSE) to '{targetName}' (PID {targetPid})?",
            "Confirm Graceful Close",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _isClosingProcess = true;
        GracefulCloseSelectedCommand.RaiseCanExecuteChanged();
        GracefulCloseResultText = $"Sent WM_CLOSE to '{targetName}' (PID {targetPid}); waiting up to 8s for save prompts or clean exit...";

        try
        {
            var report = await GracefulProcessCloser.RequestGracefulCloseAsync(
                targetPid,
                targetName,
                targetPath,
                waitForExitTimeout: TimeSpan.FromSeconds(8),
                postExitSettleDelay: TimeSpan.FromSeconds(1.5));

            GracefulCloseResultText = $"{report.PlainLanguageResult} {report.AttributionDisclaimer}";
            ControlFeedbackText = report.PlainLanguageResult;

            _controlEngine.RecordAudit(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.GracefulCloseResult,
                $"{targetName} (PID {targetPid})",
                targetPid,
                "User graceful close (WM_CLOSE)",
                $"Avail RAM {FormattingHelpers.FormatBytesOrUnavailable(report.BeforeMemory.AvailablePhysicalBytes)}, Commit {FormattingHelpers.FormatBytesOrUnavailable(report.BeforeMemory.CommitTotalBytes)}",
                $"{report.Outcome} (Avail {FormattingHelpers.FormatSignedBytesDelta(report.AvailablePhysicalDeltaBytes ?? 0)}, Commit {FormattingHelpers.FormatSignedBytesDelta(report.CommitChargeDeltaBytes ?? 0)})",
                report.PlainLanguageResult));

            RefreshControlCollections();
        }
        finally
        {
            _isClosingProcess = false;
            GracefulCloseSelectedCommand.RaiseCanExecuteChanged();
        }
    }

    private void RefreshStartupEntries()
    {
        StartupEntries.Clear();
        foreach (var entry in _startupManager.EnumerateEntries())
        {
            StartupEntries.Add(entry);
        }
    }

    private void DisableSelectedStartup()
    {
        if (SelectedStartupEntry is null)
        {
            return;
        }

        var entry = SelectedStartupEntry;
        var res = _startupManager.DisableEntry(entry.EntryId);
        StartupFeedbackText = res.Message;
        if (res.Succeeded)
        {
            _controlEngine.RecordAudit(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.StartupEntryChanged,
                entry.Name,
                null,
                "User disabled current-user startup entry",
                "Enabled",
                "Disabled (backed up)",
                res.Message));
        }

        RefreshStartupEntries();
        RefreshControlCollections();
    }

    private void RestoreSelectedStartup()
    {
        if (SelectedStartupEntry is null)
        {
            return;
        }

        var entry = SelectedStartupEntry;
        var res = _startupManager.RestoreEntry(entry.EntryId);
        StartupFeedbackText = res.Message;
        if (res.Succeeded)
        {
            _controlEngine.RecordAudit(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.StartupEntryChanged,
                entry.Name,
                null,
                "User restored startup entry",
                "Disabled (backed up)",
                "Enabled (exact original command)",
                res.Message));
        }

        RefreshStartupEntries();
        RefreshControlCollections();
    }

    private void OpenWindowsStartupSettings()
    {
        var res = CurrentUserStartupManager.OpenWindowsStartupSettings();
        StartupFeedbackText = res.Message;
    }

    private async void StartAnalysis()
    {
        if (IsAnalyzing)
        {
            return;
        }

        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _analysisCts = new CancellationTokenSource();
        var ct = _analysisCts.Token;

        IsAnalyzing = true;
        AnalysisProgressPercent = 0;
        var duration = TimeSpan.FromSeconds(SelectedDurationSeconds);
        AnalysisStatusText = string.Create(
            CultureInfo.InvariantCulture,
            $"Sampling system activity (0.0s / {duration.TotalSeconds:F0}s)... Cancel anytime.");

        var progress = new Progress<(TimeSpan Elapsed, TimeSpan Target, SystemTelemetrySnapshot Latest)>(p =>
        {
            _profileCoordinator.EvaluateTick(p.Latest);
            _memoryEngine.RecordTelemetryTick(p.Latest);
            ApplySnapshotOnUiThread(p.Latest);
            if (p.Latest.SystemCpuPercent.HasValue)
            {
                _cpuHistory.Add(p.Latest.SystemCpuPercent.Value);
                CpuSeries = _cpuHistory.ToArray();
            }
            if (p.Latest.Memory.PhysicalUsedPercent.HasValue)
            {
                _ramUsedHistory.Add(p.Latest.Memory.PhysicalUsedPercent.Value);
                RamSeries = _ramUsedHistory.ToArray();
            }
            if (p.Latest.Memory.CommitPercent.HasValue)
            {
                _commitUsedHistory.Add(p.Latest.Memory.CommitPercent.Value);
                CommitSeries = _commitUsedHistory.ToArray();
            }

            AnalysisProgressPercent = Math.Clamp((p.Elapsed.TotalSeconds / p.Target.TotalSeconds) * 100.0, 0.0, 100.0);
            AnalysisStatusText = string.Create(
                CultureInfo.InvariantCulture,
                $"Sampling system activity ({p.Elapsed.TotalSeconds:F1}s / {p.Target.TotalSeconds:F0}s) — read-only...");
        });

        try
        {
            var report = await _analyzer.RunSessionAsync(
                _telemetryProvider,
                duration,
                TimeSpan.FromSeconds(1),
                progress,
                ct);

            _lastAnalysisReport = report;
            CurrentRecommendation = RecommendationBuilder.Build(report, _currentLanguage);
            HasPostActionVerification = false;
            PostActionVerificationText = "";

            AnalysisProgressPercent = 100.0;
            AnalysisHeadline = CurrentRecommendation.ObservedProblemHeadline;
            AnalysisSummary = CurrentRecommendation.MeasuredEvidenceText;
            AnalysisEvidence = report.EvidenceDetails;
            AnalysisStatusText = _currentLanguage == AppLanguage.Persian
                ? $"تحلیل {report.ActualDuration.TotalSeconds:F1} ثانیه‌ای کامل شد ({report.SampleCount} نمونه). هیچ تغییری بدون تأیید شما اعمال نشد."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Completed {report.ActualDuration.TotalSeconds:F1}s analysis ({report.SampleCount} samples). System left unchanged.");

            if (report.PrimaryCpuConsumer is not null &&
                _rowsByPid.TryGetValue(report.PrimaryCpuConsumer.Pid, out var targetRow))
            {
                SelectedProcess = targetRow;
            }
        }
        catch (OperationCanceledException)
        {
            AnalysisStatusText = "Analysis session cancelled by user. System left unchanged.";
            AnalysisProgressPercent = 0;
        }
        finally
        {
            IsAnalyzing = false;
        }
    }

    private void CancelAnalysis() => _analysisCts?.Cancel();

    private void ToggleLanguage()
    {
        CurrentLanguage = _currentLanguage == AppLanguage.English
            ? AppLanguage.Persian
            : AppLanguage.English;
    }

    private async void ApplyCurrentRecommendation()
    {
        var rec = CurrentRecommendation;
        if (rec is not { HasActionableRecommendation: true } || !rec.TargetPid.HasValue)
        {
            return;
        }

        // Verify target process identity still exists before acting (handles disappearing process cleanly!)
        if (rec.TargetCreationTimeFileTime is > 0)
        {
            var expectedId = new ProcessIdentity(rec.TargetPid.Value, rec.TargetCreationTimeFileTime.Value);
            if (!JobObjectCpuCapController.IsIdentityStillAlive(expectedId))
            {
                var msg = _currentLanguage == AppLanguage.Persian
                    ? $"پردازش هدف ({rec.TargetProcessName}، PID {rec.TargetPid}) پیش از اعمال اقدام بسته شده است؛ هیچ تغییری لازم نبود."
                    : $"Target process '{rec.TargetProcessName}' (PID {rec.TargetPid}) exited before the action was applied; no system modification was needed.";
                ControlFeedbackText = msg;
                PostActionVerificationText = msg;
                HasPostActionVerification = true;
                CurrentRecommendation = rec with { HasActionableRecommendation = false };
                return;
            }
        }

        if (rec.ActionKind == RecommendedActionKind.LowerBackgroundPriority)
        {
            var applyRes = _controlEngine.ApplyPriorityRule(
                pid: rec.TargetPid.Value,
                processName: rec.TargetProcessName ?? $"PID {rec.TargetPid.Value}",
                executablePath: rec.TargetExecutablePath,
                ruleId: "simple-guided-recommendation",
                ruleLabel: "Guided Temporary Priority (15m)",
                triggerDescription: "Simple Mode user-approved recommendation",
                duration: TimeSpan.FromMinutes(15),
                disallowForeground: true,
                isExplicitUserManualAction: true);

            ControlFeedbackText = applyRes.Message;
            RefreshControlCollections();

            if (!applyRes.Succeeded)
            {
                PostActionVerificationText = applyRes.Message;
                HasPostActionVerification = true;
                return;
            }

            PostActionVerificationText = _currentLanguage == AppLanguage.Persian
                ? "اقدام اعمال شد — در حال اندازه‌گیری اثر پس از اقدام (۳ ثانیه)..."
                : "Action applied — measuring post-action responsiveness and CPU share (3 seconds)...";
            HasPostActionVerification = true;

            // Measure follow-up window off the UI thread
            var followUpSamples = new List<double>();
            for (var i = 0; i < 3; i++)
            {
                await Task.Delay(1000);
                var snap = await Task.Run(_telemetryProvider.CaptureSnapshot);
                var p = snap.Processes.FirstOrDefault(x => x.Pid == rec.TargetPid.Value);
                if (p?.CpuPercent is { } cpu)
                {
                    followUpSamples.Add(cpu);
                }
            }

            var afterAvg = followUpSamples.Count > 0 ? followUpSamples.Average() : 0.0;
            var targetToken = LocalizationCatalog.IsolateLtr($"{rec.TargetProcessName} (PID {rec.TargetPid})", _currentLanguage);
            var beforeCpuToken = LocalizationCatalog.IsolateLtr($"{rec.BaselineProcessCpuPercent:F1}%", _currentLanguage);
            var afterCpuToken = LocalizationCatalog.IsolateLtr($"{afterAvg:F1}%", _currentLanguage);

            PostActionVerificationText = _currentLanguage == AppLanguage.Persian
                ? $"سنجش قبل و بعد برای {targetToken}: میانگین مصرف CPU قبل از اقدام {beforeCpuToken} بود و پس از کاهش اولویت به {afterCpuToken} رسید. زمان‌بند ویندوز اکنون در زمان رقابت، اولویت پاسخ‌گویی را به برنامه پیش‌زمینه می‌دهد. در هر لحظه می‌توانید با «بازگردانی» به حالت قبل برگردید."
                : string.Create(
                    CultureInfo.InvariantCulture,
                    $"Before-and-after check for {rec.TargetProcessName} (PID {rec.TargetPid}): CPU share was {rec.BaselineProcessCpuPercent:F1}% before and {afterAvg:F1}% over 3s after lowering scheduling priority. Windows now prioritizes your foreground threads whenever contention occurs. Press Undo anytime to restore.");
        }
        else if (rec.ActionKind == RecommendedActionKind.GracefulCloseMemoryConsumer)
        {
            var confirm = MessageBox.Show(
                $"{GracefulProcessCloser.PreActionUnsavedWorkWarning}\n\nSend WM_CLOSE to '{rec.TargetProcessName}' (PID {rec.TargetPid})?",
                "Confirm Graceful Close",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            var closeRes = await GracefulProcessCloser.RequestGracefulCloseAsync(
                rec.TargetPid.Value,
                rec.TargetProcessName ?? $"PID {rec.TargetPid.Value}",
                rec.TargetExecutablePath,
                TimeSpan.FromSeconds(8),
                TimeSpan.FromSeconds(1.5));

            PostActionVerificationText = $"{closeRes.PlainLanguageResult} {closeRes.AttributionDisclaimer}";
            HasPostActionVerification = true;
            ControlFeedbackText = closeRes.PlainLanguageResult;
            RefreshControlCollections();
        }
    }

    private void UndoLatestChange()
    {
        var target = SelectedActiveChange ?? ActiveChanges.FirstOrDefault();
        if (target is not null)
        {
            UndoActiveChange(target);
            if (HasPostActionVerification)
            {
                PostActionVerificationText = _currentLanguage == AppLanguage.Persian
                    ? "تغییر بازگردانی شد و تنظیمات اصلی پردازش احیا گردید."
                    : "Action undone — target process restored to its original OS setting.";
            }
        }
    }

    private void ExportSnapshotCsv()
    {
        var snap = _latestSnapshot;
        if (snap is null)
        {
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = "CSV Report (*.csv)|*.csv",
            FileName = $"Ravan_Snapshot_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            Title = "Export Local Telemetry Snapshot CSV"
        };

        if (dlg.ShowDialog() == true)
        {
            var csv = CsvReportExporter.BuildTelemetrySnapshotCsv(snap);
            CsvReportExporter.WriteUtf8CsvFile(dlg.FileName, csv);
            ControlFeedbackText = $"Exported telemetry snapshot CSV locally to '{dlg.FileName}'.";
        }
    }

    private void ExportTimelineCsv()
    {
        var dlg = new SaveFileDialog
        {
            Filter = "CSV Report (*.csv)|*.csv",
            FileName = $"Ravan_ActionTimeline_{DateTime.Now:yyyyMMdd_HHmmss}.csv",
            Title = "Export Local Action & Comparison Timeline CSV"
        };

        if (dlg.ShowDialog() == true)
        {
            var csv = CsvReportExporter.BuildAuditTimelineCsv(_controlEngine.GetAuditTimeline());
            CsvReportExporter.WriteUtf8CsvFile(dlg.FileName, csv);
            ControlFeedbackText = $"Exported action timeline CSV locally to '{dlg.FileName}'.";
        }
    }

    private void SetBoosterBusy(bool busy)
    {
        _isBoosterBusy = busy;
        OneClickOptimizeCommand?.RaiseCanExecuteChanged();
        MasterCircularOptimizeCommand?.RaiseCanExecuteChanged();
        DeepLeanProcessesCommand?.RaiseCanExecuteChanged();
        VerifyStabilityCommand?.RaiseCanExecuteChanged();
        FullOptimizeSystemCommand.RaiseCanExecuteChanged();
        FreeRamAndCpuCommand.RaiseCanExecuteChanged();
        BoostCpuFrequencyCommand.RaiseCanExecuteChanged();
        RestoreCpuFrequencyCommand.RaiseCanExecuteChanged();
        ScanBloatProcessesCommand.RaiseCanExecuteChanged();
        SelectHeavyBackgroundBloatCommand.RaiseCanExecuteChanged();
        CloseSelectedBloatCommand.RaiseCanExecuteChanged();
    }

    private void RelaunchAsAdmin()
    {
        if (SystemBoosterEngine.TryRelaunchAsAdministrator())
        {
            Application.Current?.Shutdown();
        }
        else
        {
            BoosterResultText = _currentLanguage == AppLanguage.Persian
                ? "ارتقا به دسترسی ادمین لغو شد؛ برنامه در سطح کاربر استاندارد به کار خود ادامه می‌دهد."
                : "Administrator elevation prompt was cancelled; continuing as standard user.";
        }
    }

    private void RunScanBloatProcesses()
    {
        var snap = _latestSnapshot ?? _telemetryProvider.CaptureSnapshot();
        PopulateBloatListFromSnapshot(snap);
        ControlFeedbackText = BoosterResultText;
    }

    private void PopulateBloatListFromSnapshot(SystemTelemetrySnapshot snap)
    {
        var found = _boosterEngine.ScanUnneededProcesses(snap);
        BloatCandidates.Clear();
        foreach (var item in found)
        {
            BloatCandidates.Add(item);
        }

        OnPropertyChanged(nameof(HasBloatCandidates));
        SelectHeavyBackgroundBloatCommand.RaiseCanExecuteChanged();
        CloseSelectedBloatCommand.RaiseCanExecuteChanged();
        UpdateBloatSummaryText();
    }

    private void UpdateBloatSummaryText()
    {
        if (BloatCandidates.Count == 0)
        {
            BoosterResultText = _currentLanguage == AppLanguage.Persian
                ? "اسکن کامل شد: هیچ پردازش بی‌فایده یا آپدیتر اضافی در پس‌زمینه یافت نشد."
                : "Scan complete: no unneeded background processes found.";
        }
        else
        {
            var safeCount = BloatCandidates.Count(x => x.IsRecommendedSafeBloat);
            var optionalCount = BloatCandidates.Count - safeCount;
            var safeBytes = BloatCandidates.Where(x => x.IsSelected).Sum(x => x.EffectiveFootprintBytes);
            var allBytes = BloatCandidates.Sum(x => x.EffectiveFootprintBytes);
            var safeStr = FormattingHelpers.FormatBytesOrUnavailable(safeBytes);
            var allStr = FormattingHelpers.FormatBytesOrUnavailable(allBytes);

            BoosterResultText = _currentLanguage == AppLanguage.Persian
                ? $"شناسایی شد: {safeCount} پروسس بی‌فایده پیشنهادی (\u2066{safeStr}\u2069 تیک‌خورده) + {optionalCount} برنامه سنگین پس‌زمینه (مجموع کل \u2066{allStr}\u2069). می‌توانید تیک‌ها را تغییر دهید و دکمه بستن را بزنید."
                : $"Found {safeCount} safe bloat process(es) ({safeStr} checked) + {optionalCount} heavy background app(s) ({allStr} total).";
        }
    }

    private void SelectHeavyBackgroundBloat()
    {
        foreach (var item in BloatCandidates)
        {
            if (SystemBoosterEngine.IsProtectedUserApplicationName(item.ProcessName))
            {
                item.IsSelected = false;
                continue;
            }

            var isBrowser = item.ProcessName is "chrome" or "msedge" or "firefox" or "brave" or "opera";
            if (!isBrowser)
            {
                item.IsSelected = true;
            }
        }

        var checkedBytes = BloatCandidates.Where(x => x.IsSelected).Sum(x => x.EffectiveFootprintBytes);
        var memStr = FormattingHelpers.FormatBytesOrUnavailable(checkedBytes);
        BoosterResultText = _currentLanguage == AppLanguage.Persian
            ? $"همه پروسس‌های بی‌فایده و برنامه‌های سنگین پس‌زمینه (به جز مرورگرها) انتخاب شدند — آماده آزادسازی \u2066{memStr}\u2069."
            : $"Selected all bloatware and heavy non-browser background apps ({memStr} footprint).";
    }

    private async void RunCloseSelectedBloat()
    {
        if (_isBoosterBusy || BloatCandidates.Count == 0)
        {
            return;
        }

        SetBoosterBusy(true);
        try
        {
            var res = await _boosterEngine.CloseSelectedBloatProcessesAsync(BloatCandidates.ToList());
            BoosterResultText = _currentLanguage == AppLanguage.Persian ? res.SummaryFa : res.SummaryEn;
            ControlFeedbackText = BoosterResultText;

            var fresh = await Task.Run(_telemetryProvider.CaptureSnapshot);
            ApplySnapshotOnUiThread(fresh);
            PopulateBloatListFromSnapshot(fresh);
            BoosterResultText = _currentLanguage == AppLanguage.Persian ? res.SummaryFa : res.SummaryEn;
            RefreshControlCollections();
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunFreeRamAndCpu()
    {
        if (_isBoosterBusy)
        {
            return;
        }

        SetBoosterBusy(true);
        BoosterResultText = _currentLanguage == AppLanguage.Persian
            ? "در حال خالی کردن صفحات غیرفعال حافظه رم و مهار پردازش‌های سنگین پس‌زمینه..."
            : "Reclaiming physical RAM from idle background processes and throttling CPU hogs...";
        try
        {
            var beforeSnap = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var beforeTotal = beforeSnap.Memory.TotalPhysicalBytes ?? 0L;
            var beforeAvail = beforeSnap.Memory.AvailablePhysicalBytes ?? 0L;

            // 1) Close safe Tier-1 RAM bloatware (NVIDIA Overlay CEF 450MB, SearchHost+WebView2 540MB, LockApp 100MB, Widgets, CrossDeviceResume)
            var safeRamBloat = await Task.Run(() => _boosterEngine.ScanUnneededProcesses(beforeSnap).Where(c => c.IsRecommendedSafeBloat && c.IsSelected).ToList());
            var closedBloat = 0;
            if (safeRamBloat.Count > 0)
            {
                var closeRes = await _boosterEngine.CloseSelectedBloatProcessesAsync(safeRamBloat);
                closedBloat = closeRes.ClosedCount;
            }

            // 2) Dual SetProcessWorkingSetSizeEx(-1,-1) + K32EmptyWorkingSet + cold Standby reclaim (zero SSD write spike)
            var midSnap = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var rep = await _boosterEngine.FreeRamAndBackgroundCpuAsync(midSnap);

            var fresh = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var afterAvail = fresh.Memory.AvailablePhysicalBytes ?? beforeAvail;
            var totalFreed = Math.Max(rep.FreedPhysicalBytes, Math.Max(0L, afterAvail - beforeAvail));
            var xray = _boosterEngine.BuildLiveRamFootprintXRay(fresh);

            if (beforeTotal > 0)
            {
                UsedRamText = FormattingHelpers.FormatBytesOrUnavailable(Math.Max(0L, beforeTotal - afterAvail));
            }

            var beforeUsedStr = beforeTotal > 0 ? FormattingHelpers.FormatBytesOrUnavailable(Math.Max(0L, beforeTotal - beforeAvail)) : "";
            var afterUsedStr = beforeTotal > 0 ? FormattingHelpers.FormatBytesOrUnavailable(Math.Max(0L, beforeTotal - afterAvail)) : "";
            var freedStr = FormattingHelpers.FormatBytesOrUnavailable(totalFreed);

            var headerMsg = _currentLanguage == AppLanguage.Persian
                ? $"رم بهینه شد: رم درگیر از \u2066{beforeUsedStr}\u2069 به \u2066{afterUsedStr}\u2069 کاهش یافت (\u2066+{freedStr}\u2069 آزاد شد | {closedBloat} پردازش اضافه بسته شد و {rep.TrimmedProcessesCount} پردازش سبک شد)."
                : $"RAM optimized: In-Use RAM dropped from {beforeUsedStr} to {afterUsedStr} (+{freedStr} freed | {closedBloat} bloat closed, {rep.TrimmedProcessesCount} trimmed).";

            var fullMsg = _currentLanguage == AppLanguage.Persian
                ? $"{headerMsg}\n{xray.BreakdownFa}"
                : $"{headerMsg}\n{xray.BreakdownEn}";

            BoosterResultText = headerMsg;
            ControlFeedbackText = headerMsg;
            OneClickHeadline = _currentLanguage == AppLanguage.Persian ? "بهینه‌سازی و کالبدشکافی رم انجام شد" : "RAM Optimized & Analyzed";
            OneClickResultText = fullMsg;
            HasOneClickResult = true;

            PopulateBloatListFromSnapshot(fresh);
            ApplySnapshotOnUiThread(fresh);
            RefreshControlCollections();
            PushNotification(
                T("RAM Optimized (Zero SSD Thrash)", "رم آزاد و بهینه شد (بدون فشار SSD)"),
                headerMsg,
                "Success");
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunBoostCpuFrequency()
    {
        if (_isBoosterBusy)
        {
            return;
        }

        SetBoosterBusy(true);
        BoosterResultText = _currentLanguage == AppLanguage.Persian
            ? "در حال فعال‌سازی پلان حداکثر توان و قفل فرکانس توربوی CPU روی ۱۰۰٪..."
            : "Activating High/Ultimate Performance power plan for maximum CPU Turbo Boost frequency...";
        try
        {
            var rep = await _boosterEngine.BoostCpuFrequencyToMaxTurboAsync();
            CpuFrequencyText = _frequencyReader.FormatFrequencyDisplay(rep.AfterGhz ?? _frequencyReader.SampleCurrentFrequencyGhz());
            BoosterResultText = _currentLanguage == AppLanguage.Persian ? rep.SummaryFa : rep.SummaryEn;
            ControlFeedbackText = BoosterResultText;
            RefreshControlCollections();
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private void RunRestoreCpuFrequency()
    {
        var rep = _boosterEngine.RestoreOriginalPowerPlan();
        CpuFrequencyText = _frequencyReader.FormatFrequencyDisplay(rep.AfterGhz ?? _frequencyReader.SampleCurrentFrequencyGhz());
        BoosterResultText = _currentLanguage == AppLanguage.Persian ? rep.SummaryFa : rep.SummaryEn;
        ControlFeedbackText = BoosterResultText;
        RefreshControlCollections();
    }

    private async void RunFullSystemOptimization()
    {
        await ExecuteOptimizationPipelineAsync(includeHeavyNonBrowserBackgroundApps: false);
    }

    private async Task RefreshTweakerHardwareAndListsAsync()
    {
        var gpus = await Task.Run(WindowsTweakingEngine.DetectInstalledGpus).ConfigureAwait(false);
        var pci = await Task.Run(() => _tweaksEngine.MsiManager.EnumeratePciDevices()).ConfigureAwait(false);
        var adapters = await Task.Run(WindowsTweakingEngine.EnumerateActiveNetworkAdapters).ConfigureAwait(false);
        var services = await Task.Run(() => _tweaksEngine.EnumerateUnwantedServices()).ConfigureAwait(false);
        var adobe = await Task.Run(() => _tweaksEngine.ScanInstalledAdobeApps()).ConfigureAwait(false);

        var app = Application.Current;
        if (app is null || _isDisposed)
        {
            return;
        }

        await app.Dispatcher.InvokeAsync(() =>
        {
            if (_isDisposed)
            {
                return;
            }

            InstalledGpus.Clear();
            foreach (var g in gpus)
            {
                InstalledGpus.Add(g);
            }

            MsiPciDevices.Clear();
            foreach (var m in pci)
            {
                MsiPciDevices.Add(m);
            }

            ActiveNetworkAdapters.Clear();
            foreach (var n in adapters)
            {
                ActiveNetworkAdapters.Add(n);
            }

            UnwantedServices.Clear();
            foreach (var s in services)
            {
                UnwantedServices.Add(s);
            }

            InstalledAdobeApps.Clear();
            foreach (var a in adobe)
            {
                InstalledAdobeApps.Add(a);
            }
        });
    }

    private void RefreshTweakerHardwareAndLists() => _ = RefreshTweakerHardwareAndListsAsync();

    private void RefreshServicesList()
    {
        UnwantedServices.Clear();
        foreach (var s in _tweaksEngine.EnumerateUnwantedServices())
        {
            UnwantedServices.Add(s);
        }
    }

    private void ApplyTweakResult(TweakActionResult res)
    {
        var msg = _currentLanguage == AppLanguage.Persian ? res.MessageFa : res.MessageEn;
        TweakFeedbackText = msg;
        ControlFeedbackText = msg;
        BoosterResultText = msg;
        PushNotification(
            res.Succeeded ? "Optimization Applied" : "Action Blocked",
            msg,
            res.Succeeded ? "Success" : (res.Kind == TweakResultKind.RequiresAdmin ? "Warning" : "Critical"));
        _controlEngine.RecordAudit(new ActionAuditEntry(
            DateTimeOffset.UtcNow,
            res.Succeeded ? AuditActionKind.ProfileChanged : AuditActionKind.ActionDenied,
            "Windows Tweaker",
            null,
            "OPeasy Tweaking Engine",
            res.Kind.ToString(),
            res.Succeeded ? "Applied" : "Blocked/Failed",
            res.MessageEn));
        RefreshControlCollections();
    }

    private async void RunCreateRestorePoint()
    {
        SetBoosterBusy(true);
        TweakFeedbackText = _currentLanguage == AppLanguage.Persian
            ? "در حال ساخت نقطه بازیابی ویندوز (System Restore Point) و پشتیبان رجیستری..."
            : "Creating Windows System Restore Point and local registry backup...";
        try
        {
            var res = await _tweaksEngine.CreateWindowsRestorePointAsync();
            ApplyTweakResult(res);
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunScanAppxBloat()
    {
        SetBoosterBusy(true);
        TweakFeedbackText = _currentLanguage == AppLanguage.Persian
            ? "در حال اسکن اپلیکیشن‌های پیش‌فرض غیرضروری ویندوز..."
            : "Scanning installed Windows bloatware packages...";
        try
        {
            var found = await _tweaksEngine.ScanRemovableWindowsBloatAppsAsync();
            AppxBloatItems.Clear();
            foreach (var item in found)
            {
                AppxBloatItems.Add(item);
            }
            RemoveAppxBloatCommand.RaiseCanExecuteChanged();
            TweakFeedbackText = _currentLanguage == AppLanguage.Persian
                ? $"تعداد {found.Count} اپلیکیشن پیش‌فرض غیرضروری یافت شد."
                : $"Found {found.Count} removable Windows bloatware package(s).";
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunRemoveAppxBloat()
    {
        SetBoosterBusy(true);
        try
        {
            var res = await _tweaksEngine.RemoveSelectedAppxBloatAsync(AppxBloatItems.ToList());
            ApplyTweakResult(res);
            var remaining = await _tweaksEngine.ScanRemovableWindowsBloatAppsAsync();
            AppxBloatItems.Clear();
            foreach (var r in remaining)
            {
                AppxBloatItems.Add(r);
            }
            RemoveAppxBloatCommand.RaiseCanExecuteChanged();
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private void RunApplyWinAndControlTweaks()
    {
        var r1 = _tweaksEngine.ApplyWindowsPerformanceSettings(
            TweakVisualEffects,
            TweakDisableTransparency,
            TweakDisableBackgroundUwp,
            TweakDisableTelemetry,
            TweakDisableHibernation);
        var r2 = _tweaksEngine.ApplyControlPanelMouseAudioDisplayTweaks(
            TweakRawMouse,
            TweakAudioDuckingOff,
            TweakGameModeHags);

        TweakFeedbackText = _currentLanguage == AppLanguage.Persian
            ? $"{r1.MessageFa} | {r2.MessageFa}"
            : $"{r1.MessageEn} | {r2.MessageEn}";
        ControlFeedbackText = TweakFeedbackText;
    }

    private void RunAutoOptimizeMsi()
    {
        var res = _tweaksEngine.MsiManager.OptimizeGpuAndStorageMsiAuto(MsiPciDevices);
        TweakFeedbackText = _currentLanguage == AppLanguage.Persian ? res.MessageFa : res.MessageEn;
        ControlFeedbackText = TweakFeedbackText;
    }

    private void RunToggleSelectedMsi()
    {
        if (SelectedMsiDevice is null)
        {
            return;
        }
        var res = _tweaksEngine.MsiManager.ApplyMsiDeviceSettings(
            SelectedMsiDevice,
            enableMsi: !SelectedMsiDevice.MsiSupported,
            SelectedMsiDevice.InterruptPriority);
        TweakFeedbackText = _currentLanguage == AppLanguage.Persian ? res.MessageFa : res.MessageEn;
        ControlFeedbackText = TweakFeedbackText;
    }

    private void RunSetSelectedMsiHighPrio()
    {
        if (SelectedMsiDevice is null)
        {
            return;
        }
        var res = _tweaksEngine.MsiManager.ApplyMsiDeviceSettings(
            SelectedMsiDevice,
            enableMsi: true,
            InterruptPriorityLevel.High);
        TweakFeedbackText = _currentLanguage == AppLanguage.Persian ? res.MessageFa : res.MessageEn;
        ControlFeedbackText = TweakFeedbackText;
    }

    private async void ExecuteDeepCleanup()
    {
        SetBoosterBusy(true);
        TweakFeedbackText = _currentLanguage == AppLanguage.Persian
            ? "در حال پاک‌سازی فایل‌های موقت، کش آپدیت، کش شیدر و تخلیه DNS..."
            : "Cleaning temporary files, update cache, shader caches, and flushing DNS...";
        try
        {
            var rep = await _tweaksEngine.RunDeepCleanupAsync(
                TweakCleanupShaders,
                TweakCleanupWinUpdatePrefetch,
                TweakCleanupRecycleBin);
            CleanupBreakdown.Clear();
            foreach (var row in rep.Breakdown)
            {
                CleanupBreakdown.Add(row);
            }
            TweakFeedbackText = _currentLanguage == AppLanguage.Persian ? rep.SummaryFa : rep.SummaryEn;
            ControlFeedbackText = TweakFeedbackText;
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunDisableSelectedServices()
    {
        SetBoosterBusy(true);
        try
        {
            var res = await _tweaksEngine.DisableSelectedServicesAsync(UnwantedServices);
            ApplyTweakResult(res);
            RefreshServicesList();
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunRestoreServices()
    {
        SetBoosterBusy(true);
        try
        {
            var res = await _tweaksEngine.RestoreDisabledServicesAsync(UnwantedServices);
            ApplyTweakResult(res);
            RefreshServicesList();
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void RunApplyNetworkTweaks()
    {
        SetBoosterBusy(true);
        try
        {
            var res = await _tweaksEngine.ApplyLowPingNetworkTweaksAsync(SelectedDnsPreset);
            ApplyTweakResult(res);
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    private async void ExecutePingTest()
    {
        PingTestResultText = _currentLanguage == AppLanguage.Persian ? "در حال سنجش پینگ..." : "Measuring ping...";
        var res = await _tweaksEngine.MeasureLivePingAsync("1.1.1.1");
        PingTestResultText = _currentLanguage == AppLanguage.Persian ? res.SummaryFa : res.SummaryEn;
    }

    private void RunApplyAdobeHighPerf()
    {
        var res = _tweaksEngine.ApplyAdobeHighPerformanceProfile();
        ApplyTweakResult(res);
        InstalledAdobeApps.Clear();
        foreach (var a in _tweaksEngine.ScanInstalledAdobeApps())
        {
            InstalledAdobeApps.Add(a);
        }
    }

    private void RunApplyGameHighPrioReg()
    {
        var candidate = !string.IsNullOrWhiteSpace(GameHighPriorityTargetInput)
            ? GameHighPriorityTargetInput
            : SelectedPickerApp?.RawExecutablePath ?? SelectedPickerApp?.ProcessName ?? SelectedProcess?.ProcessName ?? "";
        var res = _tweaksEngine.ApplyGameHighPriorityReg(candidate);
        ApplyTweakResult(res);
    }

    private void RunExportGameHighPrioRegFile()
    {
        var games = new List<string>();
        if (!string.IsNullOrWhiteSpace(GameHighPriorityTargetInput))
        {
            games.Add(GameHighPriorityTargetInput);
        }
        foreach (var g in _profileCoordinator.Settings.GameExecutables)
        {
            games.Add(g.DisplayName);
        }
        if (games.Count == 0 && SelectedPickerApp is not null)
        {
            games.Add(SelectedPickerApp.ProcessName + ".exe");
        }
        if (games.Count == 0)
        {
            games.Add("ExampleGame.exe");
        }

        var dlg = new SaveFileDialog
        {
            Filter = "Windows Registry File (*.reg)|*.reg",
            FileName = "GameHighPriority.reg",
            Title = "Export GameHighPriority.reg"
        };
        if (dlg.ShowDialog() == true)
        {
            File.WriteAllText(dlg.FileName, _tweaksEngine.BuildGameHighPriorityRegFileContent(games), new System.Text.UnicodeEncoding(false, true));
            TweakFeedbackText = _currentLanguage == AppLanguage.Persian
                ? $"فایل \u2066{dlg.FileName}\u2069 با موفقیت ساخته شد."
                : $"Exported GameHighPriority.reg to '{dlg.FileName}'.";
        }
    }

    private void RefreshCommunityInspectors()
    {
        var timer = _communityEngine.ReadTimerResolution();
        TimerResolutionText = timer.IsLockedByRavan
            ? $"{timer.CurrentMs:F2} ms (Locked)"
            : $"{timer.CurrentMs:F2} ms";

        var topo = _communityEngine.ReadCpuTopologySummary();
        CpuTopologySummaryText = _currentLanguage == AppLanguage.Persian ? topo.SummaryFa : topo.SummaryEn;

        var vbs = _communityEngine.ReadVbsHvciStatus();
        VbsHvciStatusText = _currentLanguage == AppLanguage.Persian ? vbs.SummaryFa : vbs.SummaryEn;

        UpdateIslcStatusText();

        _ = Task.Run(async () =>
        {
            var mm = await _communityEngine.ReadMemoryCompressionStatusAsync();
            var app = Application.Current;
            if (app is not null)
            {
                await app.Dispatcher.InvokeAsync(() =>
                {
                    MemoryCompressionStatusText = _currentLanguage == AppLanguage.Persian ? mm.TextFa : mm.TextEn;
                });
            }
        });
    }

    private void UpdateIslcStatusText()
    {
        IslcStatusText = _islcAutoStandbyEnabled
            ? (_currentLanguage == AppLanguage.Persian
                ? $"نگهبان ISLC فعال (آستانه رم آزاد < {IslcFreeThresholdMb} MB) | دفعات پاک‌سازی خودکار: {_islcPurgeCount}"
                : $"ISLC Guard Active (Purge when Free RAM < {IslcFreeThresholdMb} MB) | Auto purges: {_islcPurgeCount}")
            : (_currentLanguage == AppLanguage.Persian
                ? $"نگهبان خودکار Standby غیرفعال است | دفعات پاک‌سازی: {_islcPurgeCount}"
                : $"ISLC Auto Standby Guard OFF | Purges run: {_islcPurgeCount}");
    }

    private void EvaluateIslcAutoStandbyGuard(SystemTelemetrySnapshot snapshot)
    {
        if (!_islcAutoStandbyEnabled || snapshot.Memory.AvailablePhysicalBytes is not { } availBytes)
        {
            return;
        }

        if (DateTimeOffset.UtcNow - _lastIslcPurgeUtc < TimeSpan.FromSeconds(5))
        {
            return;
        }

        var availMb = availBytes / (1024.0 * 1024.0);
        if (availMb < IslcFreeThresholdMb)
        {
            _lastIslcPurgeUtc = DateTimeOffset.UtcNow;
            _ = Task.Run(async () =>
            {
                await _boosterEngine.FreeRamAndBackgroundCpuAsync(snapshot);
                _islcPurgeCount++;
                var app = Application.Current;
                if (app is not null)
                {
                    await app.Dispatcher.InvokeAsync(UpdateIslcStatusText);
                }
            });
        }
    }

    private async void RunManualIslcPurgeNow()
    {
        var snap = _latestSnapshot ?? await Task.Run(_telemetryProvider.CaptureSnapshot);
        var res = await _boosterEngine.FreeRamAndBackgroundCpuAsync(snap);
        _islcPurgeCount++;
        UpdateIslcStatusText();
        BoosterResultText = _currentLanguage == AppLanguage.Persian ? res.SummaryFa : res.SummaryEn;
        ControlFeedbackText = BoosterResultText;
    }

    private void RunPinSelectedProcessPCoresHighIo()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var res = _communityEngine.AssignProcessPerformanceTuning(
            SelectedProcess.Pid,
            SelectedProcess.ProcessName,
            pinToPerformanceCoresOnly: true,
            setHighIoPriority: true);
        ApplyTweakResult(res);
    }

    private void RunResetSelectedProcessAffinity()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var res = _communityEngine.AssignProcessPerformanceTuning(
            SelectedProcess.Pid,
            SelectedProcess.ProcessName,
            pinToPerformanceCoresOnly: false,
            setHighIoPriority: false);
        ApplyTweakResult(res);
    }

    private void RunApplyPrivacySuite()
    {
        var opts = new PrivacyOptions(
            DisableCopilotAndRecall: PrivDisableCopilotRecall,
            DisableBingStartAndSuggestions: PrivDisableBingSuggest,
            DisableAdvertisingAndActivity: PrivDisableAdActivity,
            DisableFeedbackAndWer: PrivDisableFeedbackWer);
        ApplyTweakResult(_communityEngine.ApplyPrivacyAndTelemetrySuite(opts));
    }

    private async void RunToggleMemoryCompression()
    {
        var cur = await _communityEngine.ReadMemoryCompressionStatusAsync();
        var res = await _communityEngine.SetMemoryCompressionAsync(!cur.IsEnabled);
        ApplyTweakResult(res);
        RefreshCommunityInspectors();
    }

    private async void RunQuickRepairAction(object? param)
    {
        if (param is not string actionKey)
        {
            return;
        }

        SetBoosterBusy(true);
        try
        {
            var res = await _communityEngine.RunQuickRepairAsync(actionKey);
            ApplyTweakResult(res);
        }
        finally
        {
            SetBoosterBusy(false);
        }
    }

    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        _ = _communityEngine.ReleaseTimerResolution();
        _extendedReader.Dispose();
        _analysisCts?.Cancel();
        _analysisCts?.Dispose();
        _backgroundLoopCts.Cancel();
        _backgroundLoopCts.Dispose();
        _frequencyReader.Dispose();
        _controlEngine.Dispose();
    }
}
