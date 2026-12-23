using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Ravan.App.Infrastructure;
using Ravan.Core.Localization;
using Ravan.Core.Models;
using Ravan.Core.Sampling;

namespace Ravan.App.ViewModels;

public sealed record AppNotificationItem(
    string Id,
    DateTimeOffset TimestampUtc,
    string Title,
    string Message,
    string Severity,
    Brush AccentBrush)
{
    public string TimestampLocal => TimestampUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture);
}

public sealed record CommandPaletteEntry(
    string Title,
    string Category,
    string ShortcutHint,
    Action ExecuteAction);

public sealed class PerCoreBarRow : ObservableObject
{
    private double _utilizationPercent;
    private string _percentDisplay = "0%";

    public PerCoreBarRow(int coreIndex, string label)
    {
        CoreIndex = coreIndex;
        Label = label;
    }

    public int CoreIndex { get; }
    public string Label { get; }

    public double UtilizationPercent
    {
        get => _utilizationPercent;
        set => SetProperty(ref _utilizationPercent, value);
    }

    public string PercentDisplay
    {
        get => _percentDisplay;
        set => SetProperty(ref _percentDisplay, value);
    }
}

public sealed partial class MainViewModel
{
    public const string OfficialGitHubRepoUrl = "https://github.com/ChilitoTools/Ravan";
    public const string OfficialCreatorUrl = "https://github.com/ChilitoTools";
    public const string OfficialReleasesUrl = "https://github.com/ChilitoTools/Ravan/releases";
    public const string OfficialIssuesUrl = "https://github.com/ChilitoTools/Ravan/issues";

    private readonly ExtendedHardwareTelemetryReader _extendedReader = new();
    private readonly BoundedRingBuffer<double> _netDownHistory = new(ChartHistoryCapacity);
    private readonly BoundedRingBuffer<double> _diskHistory = new(ChartHistoryCapacity);

    private int _activePageIndex;
    private bool _isSidebarCollapsed;
    private int _monitoringRefreshIntervalMs = 1000;
    private bool _reducedMotionEnabled;
    private bool _compactLayoutMode;

    private string _cachedRamText = "Unavailable";
    private string _usedRamText = "Unavailable";
    private string _networkThroughputText = "↓ 0 KB/s  ↑ 0 KB/s";
    private string _diskActivityText = "Unavailable";
    private string _gpuTelemetryText = "Unavailable";
    private string _cpuTemperatureText = "Unavailable";
    private string _systemUptimeText = "00:00:00";
    private double _gpuPercentNumeric;
    private string _gpuGaugeTitle = "N/A";
    private string _primaryGpuName = "Graphics Adapter";
    private double _diskPercentNumeric;
    private IReadOnlyList<double> _netThroughputSeries = Array.Empty<double>();
    private IReadOnlyList<double> _diskActivitySeries = Array.Empty<double>();

    // Global Command Palette, Notification Center, and Confirm Dialog state
    private bool _isCommandPaletteOpen;
    private string _commandPaletteQuery = "";
    private CommandPaletteEntry? _selectedPaletteItem;
    private bool _isNotificationDrawerOpen;
    private bool _hasActiveToast;
    private AppNotificationItem? _latestToast;
    private string _globalSearchQuery = "";

    private bool _isConfirmDialogOpen;
    private string _confirmDialogTitle = "";
    private string _confirmDialogPreview = "";
    private string _confirmDialogRiskNote = "";
    private string _confirmDialogButtonText = "Confirm";
    private Action? _pendingConfirmedAction;

    public ObservableCollection<PerCoreBarRow> PerCoreBars { get; } = new();
    public ObservableCollection<DriveCapacitySample> FixedDrives { get; } = new();
    public ObservableCollection<AppNotificationItem> Notifications { get; } = new();
    public ObservableCollection<CommandPaletteEntry> FilteredCommandPaletteItems { get; } = new();
    public IReadOnlyList<int> RefreshIntervalChoices { get; } = new[] { 1000, 2000, 3000 };

    public RelayCommand<object?> SelectPageCommand { get; private set; } = null!;
    public RelayCommand ToggleSidebarCommand { get; private set; } = null!;
    public RelayCommand OpenCommandPaletteCommand { get; private set; } = null!;
    public RelayCommand CloseCommandPaletteCommand { get; private set; } = null!;
    public RelayCommand ExecuteSelectedPaletteCommand { get; private set; } = null!;
    public RelayCommand ToggleNotificationDrawerCommand { get; private set; } = null!;
    public RelayCommand DismissToastCommand { get; private set; } = null!;
    public RelayCommand ClearNotificationsCommand { get; private set; } = null!;
    public RelayCommand ConfirmDialogAcceptCommand { get; private set; } = null!;
    public RelayCommand ConfirmDialogCancelCommand { get; private set; } = null!;
    public RelayCommand ResetInterfacePreferencesCommand { get; private set; } = null!;
    public RelayCommand RequestGracefulCloseConfirmCommand { get; private set; } = null!;
    public RelayCommand RequestRestoreAllTweaksConfirmCommand { get; private set; } = null!;
    public RelayCommand OpenGitHubRepoCommand { get; private set; } = null!;
    public RelayCommand OpenCreatorGitHubCommand { get; private set; } = null!;
    public RelayCommand OpenGitHubReleasesCommand { get; private set; } = null!;
    public RelayCommand OpenGitHubIssuesCommand { get; private set; } = null!;
    public RelayCommand StarOnGitHubCommand { get; private set; } = null!;
    public RelayCommand CopyShareInviteCommand { get; private set; } = null!;
    public RelayCommand CopyGitHubUrlCommand { get; private set; } = null!;

    public int ActivePageIndex
    {
        get => _activePageIndex;
        set
        {
            if (SetProperty(ref _activePageIndex, Math.Clamp(value, 0, 8)))
            {
                if (!_isAdvancedMode && value > 0)
                {
                    IsAdvancedMode = true;
                }
                OnPropertyChanged(nameof(ActivePageTitle));
                OnPropertyChanged(nameof(ActivePageSubtitle));
                OnPropertyChanged(nameof(IsDashboardPage));
                OnPropertyChanged(nameof(IsCpuPage));
                OnPropertyChanged(nameof(IsMemoryPage));
                OnPropertyChanged(nameof(IsProcessPage));
                OnPropertyChanged(nameof(IsGamingPage));
                OnPropertyChanged(nameof(IsOptimizationPage));
                OnPropertyChanged(nameof(IsNetworkSettingsPage));
                OnPropertyChanged(nameof(IsStartupErrorsPage));
                OnPropertyChanged(nameof(IsAboutSupportPage));
                EnsureStartupAndErrorsLoadedWhenPageSelected();
            }
        }
    }

    public bool IsDashboardPage => _activePageIndex == 0;
    public bool IsCpuPage => _activePageIndex == 1;
    public bool IsMemoryPage => _activePageIndex == 2;
    public bool IsProcessPage => _activePageIndex == 3;
    public bool IsGamingPage => _activePageIndex == 4;
    public bool IsOptimizationPage => _activePageIndex == 5;
    public bool IsNetworkSettingsPage => _activePageIndex == 6;
    public bool IsAboutSupportPage => _activePageIndex == 8;

    public bool IsSidebarCollapsed
    {
        get => _isSidebarCollapsed;
        set
        {
            if (SetProperty(ref _isSidebarCollapsed, value))
            {
                _profileCoordinator.Settings.SidebarCollapsed = value;
                _profileCoordinator.SaveSettings();
                OnPropertyChanged(nameof(SidebarWidth));
            }
        }
    }

    public double SidebarWidth => _isSidebarCollapsed ? 64 : 230;

    public int MonitoringRefreshIntervalMs
    {
        get => _monitoringRefreshIntervalMs;
        set
        {
            var clamped = value is 1000 or 2000 or 3000 ? value : 1000;
            if (SetProperty(ref _monitoringRefreshIntervalMs, clamped))
            {
                _profileCoordinator.Settings.MonitoringRefreshIntervalMs = clamped;
                _profileCoordinator.SaveSettings();
                UpdateLocalizedCadenceText();
                PushNotification(T("Telemetry Cadence", "سرعت به‌روزرسانی"), T($"Sampling interval set to {clamped} ms.", $"فاصله پایش روی {clamped} میلی‌ثانیه تنظیم شد."), "Info");
            }
        }
    }

    public bool ReducedMotionEnabled
    {
        get => _reducedMotionEnabled;
        set
        {
            if (SetProperty(ref _reducedMotionEnabled, value))
            {
                _profileCoordinator.Settings.ReducedMotionEnabled = value;
                _profileCoordinator.SaveSettings();
            }
        }
    }

    public bool CompactLayoutMode
    {
        get => _compactLayoutMode;
        set
        {
            if (SetProperty(ref _compactLayoutMode, value))
            {
                _profileCoordinator.Settings.CompactLayoutMode = value;
                _profileCoordinator.SaveSettings();
                if (Application.Current is not null)
                {
                    ThemeManager.ApplyTheme(Application.Current.Resources, _isDarkTheme, value);
                }
            }
        }
    }

    public string ActivePageTitle => (_activePageIndex, _currentLanguage) switch
    {
        (0, AppLanguage.Persian) => "خانه و بهینه‌سازی سریع",
        (1, AppLanguage.Persian) => "موتور پردازنده (CPU)",
        (2, AppLanguage.Persian) => "موتور حافظه رم",
        (3, AppLanguage.Persian) => "مدیریت برنامه‌های در حال اجرا",
        (4, AppLanguage.Persian) => "حالت بازی و کارت گرافیک",
        (5, AppLanguage.Persian) => "بهینه‌سازی ویندوز",
        (6, AppLanguage.Persian) => "شبکه و تنظیمات ظاهر",
        (7, AppLanguage.Persian) => "برنامه‌های شروع خودکار و خطاهای سیستم",
        (8, AppLanguage.Persian) => "درباره ما و حمایت از پروژه",
        (0, _) => "Home & One-Click Optimize",
        (1, _) => "CPU Engine",
        (2, _) => "Memory Engine",
        (3, _) => "Process Manager",
        (4, _) => "Gaming Mode & GPU",
        (5, _) => "Windows Optimization",
        (7, _) => "Startup Apps & System Errors",
        (8, _) => "About Us & Support",
        _ => "Network & Settings"
    };

    public string ActivePageSubtitle => (_activePageIndex, _currentLanguage) switch
    {
        (0, AppLanguage.Persian) => "وضعیت زنده سیستم، بهینه‌سازی بدون فشار روی SSD و بررسی پایداری؛ همه‌چیز قابل بازگردانی است",
        (1, AppLanguage.Persian) => "مصرف هر هسته، فرکانس پردازنده و کنترل توان حرارتی",
        (2, AppLanguage.Persian) => "رم مصرف‌شده، آزاد و کش سیستم؛ تشخیص فشار حافظه بدون آسیب به SSD",
        (3, AppLanguage.Persian) => "فهرست زنده تمام پردازش‌ها با جستجو و کنترل امن اولویت",
        (4, AppLanguage.Persian) => "محافظت از بازی، تنظیمات کارت گرافیک و حالت MSI",
        (5, AppLanguage.Persian) => "سرویس‌ها، حریم خصوصی و پاک‌سازی فایل‌های موقت با نسخه پشتیبان",
        (6, AppLanguage.Persian) => "سرعت شبکه، DNS، پینگ و تنظیمات ظاهر برنامه",
        (7, AppLanguage.Persian) => "مشاهده و غیرفعال‌سازی تمام برنامه‌های شروع ویندوز (Auto-Start) + عیب‌یاب خطاهای سیستمی",
        (8, AppLanguage.Persian) => "معرفی سازنده، مخزن متن‌باز گیت‌هاب و حمایت با ⭐ Star و معرفی به دوستان",
        (0, _) => "Live system status, zero-SSD-spike optimization and stability verification",
        (1, _) => "Per-core load, clock speed and thermal power control",
        (2, _) => "Used, free and cached RAM; SSD-safe memory pressure diagnosis",
        (3, _) => "Live process list with search and safe priority control",
        (4, _) => "Game protection, GPU settings and MSI mode",
        (5, _) => "Services, privacy and cleanup — all backed up",
        (7, _) => "View & disable any Windows auto-start program + inspect recent System & App errors",
        (8, _) => "Creator info, open-source repository, and support Ravan with a GitHub Star",
        _ => "Network speed, DNS, ping and interface preferences"
    };

    public string RamUsedSubtitleText => T($"{RamUsedPercentText} of Total RAM", $"{RamUsedPercentText} از کل رم");
    public string TotalRamSubtitleText => T($"Total: {TotalRamText}", $"کل: {TotalRamText}");
    public string CommitLimitSubtitleText => T($"Limit: {CommitLimitText}", $"سقف: {CommitLimitText}");

    private void UpdateLocalizedCadenceText()
    {
        if (_isWindowHiddenOrMinimized)
        {
            SamplingCadenceText = T("3.5s reduced background cadence (window hidden)", "بروزرسانی کُند ۳.۵ ثانیه‌ای (پنجره پنهان)");
        }
        else
        {
            var sec = _monitoringRefreshIntervalMs / 1000.0;
            SamplingCadenceText = T($"{sec:F0}s active cadence", $"پایش زنده هر {sec:F0} ثانیه");
        }
    }

    private void RefreshExtendedLanguageDisplays()
    {
        UpdateLocalizedCadenceText();
        if (InstalledGpus.Count == 0)
        {
            PrimaryGpuName = T("Graphics Adapter", "کارت گرافیک");
        }
        CachedRamText = LocalizeSensorText(_cachedRamText);
        DiskActivityText = LocalizeSensorText(_diskActivityText);
        GpuTelemetryText = LocalizeSensorText(_gpuTelemetryText);
        CpuTemperatureText = LocalizeSensorText(_cpuTemperatureText);
        OnPropertyChanged(nameof(RamUsedSubtitleText));
        OnPropertyChanged(nameof(TotalRamSubtitleText));
        OnPropertyChanged(nameof(CommitLimitSubtitleText));
        if (_latestSnapshot is not null)
        {
            UpdateSystemStatus(_latestSnapshot);
        }
    }
    public string CachedRamText { get => _cachedRamText; private set => SetProperty(ref _cachedRamText, value); }
    public string UsedRamText { get => _usedRamText; private set => SetProperty(ref _usedRamText, value); }
    public string NetworkThroughputText { get => _networkThroughputText; private set => SetProperty(ref _networkThroughputText, value); }
    public string DiskActivityText { get => _diskActivityText; private set => SetProperty(ref _diskActivityText, value); }
    public string GpuTelemetryText { get => _gpuTelemetryText; private set => SetProperty(ref _gpuTelemetryText, value); }
    public string CpuTemperatureText { get => _cpuTemperatureText; private set => SetProperty(ref _cpuTemperatureText, value); }
    public string SystemUptimeText { get => _systemUptimeText; private set => SetProperty(ref _systemUptimeText, value); }
    public double GpuPercentNumeric { get => _gpuPercentNumeric; private set => SetProperty(ref _gpuPercentNumeric, value); }
    public string GpuGaugeTitle { get => _gpuGaugeTitle; private set => SetProperty(ref _gpuGaugeTitle, value); }
    public string PrimaryGpuName { get => _primaryGpuName; private set => SetProperty(ref _primaryGpuName, value); }
    public double DiskPercentNumeric { get => _diskPercentNumeric; private set => SetProperty(ref _diskPercentNumeric, value); }
    public IReadOnlyList<double> NetThroughputSeries { get => _netThroughputSeries; private set => SetProperty(ref _netThroughputSeries, value); }
    public IReadOnlyList<double> DiskActivitySeries { get => _diskActivitySeries; private set => SetProperty(ref _diskActivitySeries, value); }

    public string GlobalSearchQuery
    {
        get => _globalSearchQuery;
        set
        {
            if (SetProperty(ref _globalSearchQuery, value) && !string.IsNullOrWhiteSpace(value))
            {
                SearchText = value;
                if (IsAdvancedMode)
                {
                    ActivePageIndex = 3;
                }
            }
        }
    }

    public bool IsCommandPaletteOpen
    {
        get => _isCommandPaletteOpen;
        set
        {
            if (SetProperty(ref _isCommandPaletteOpen, value) && value)
            {
                RebuildCommandPaletteItems();
            }
        }
    }

    public string CommandPaletteQuery
    {
        get => _commandPaletteQuery;
        set
        {
            if (SetProperty(ref _commandPaletteQuery, value))
            {
                RebuildCommandPaletteItems();
            }
        }
    }

    public CommandPaletteEntry? SelectedPaletteItem
    {
        get => _selectedPaletteItem;
        set => SetProperty(ref _selectedPaletteItem, value);
    }

    public bool IsNotificationDrawerOpen
    {
        get => _isNotificationDrawerOpen;
        set => SetProperty(ref _isNotificationDrawerOpen, value);
    }

    public bool HasNotifications => Notifications.Count > 0;
    public int NotificationCount => Notifications.Count;
    public bool HasActiveToast { get => _hasActiveToast; private set => SetProperty(ref _hasActiveToast, value); }
    public AppNotificationItem? LatestToast { get => _latestToast; private set => SetProperty(ref _latestToast, value); }

    public bool IsConfirmDialogOpen { get => _isConfirmDialogOpen; private set => SetProperty(ref _isConfirmDialogOpen, value); }
    public string ConfirmDialogTitle { get => _confirmDialogTitle; private set => SetProperty(ref _confirmDialogTitle, value); }
    public string ConfirmDialogPreview { get => _confirmDialogPreview; private set => SetProperty(ref _confirmDialogPreview, value); }
    public string ConfirmDialogRiskNote { get => _confirmDialogRiskNote; private set => SetProperty(ref _confirmDialogRiskNote, value); }
    public string ConfirmDialogButtonText { get => _confirmDialogButtonText; private set => SetProperty(ref _confirmDialogButtonText, value); }

    private void InitializeObsidianX()
    {
        var s = _profileCoordinator.Settings;
        _isSidebarCollapsed = s.SidebarCollapsed;
        _monitoringRefreshIntervalMs = s.MonitoringRefreshIntervalMs is 1000 or 2000 or 3000 ? s.MonitoringRefreshIntervalMs : 1000;
        _reducedMotionEnabled = s.ReducedMotionEnabled || !SystemParameters.ClientAreaAnimation;
        _compactLayoutMode = s.CompactLayoutMode;

        for (var i = 0; i < Environment.ProcessorCount; i++)
        {
            PerCoreBars.Add(new PerCoreBarRow(i, $"C{i}"));
        }

        SelectPageCommand = new RelayCommand<object?>(param =>
        {
            if (param is not null && int.TryParse(param.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
            {
                if (!_isAdvancedMode)
                {
                    IsAdvancedMode = true;
                }
                ActivePageIndex = idx;
            }
        });
        ToggleSidebarCommand = new RelayCommand(() => IsSidebarCollapsed = !IsSidebarCollapsed);
        OpenCommandPaletteCommand = new RelayCommand(() =>
        {
            CommandPaletteQuery = "";
            IsCommandPaletteOpen = true;
        });
        CloseCommandPaletteCommand = new RelayCommand(() => IsCommandPaletteOpen = false);
        ExecuteSelectedPaletteCommand = new RelayCommand(ExecuteSelectedPaletteItem);
        ToggleNotificationDrawerCommand = new RelayCommand(() => IsNotificationDrawerOpen = !IsNotificationDrawerOpen);
        DismissToastCommand = new RelayCommand(() => HasActiveToast = false);
        ClearNotificationsCommand = new RelayCommand(() =>
        {
            Notifications.Clear();
            HasActiveToast = false;
            OnPropertyChanged(nameof(HasNotifications));
            OnPropertyChanged(nameof(NotificationCount));
        });
        ConfirmDialogAcceptCommand = new RelayCommand(() =>
        {
            var act = _pendingConfirmedAction;
            _pendingConfirmedAction = null;
            IsConfirmDialogOpen = false;
            act?.Invoke();
        });
        ConfirmDialogCancelCommand = new RelayCommand(() =>
        {
            _pendingConfirmedAction = null;
            IsConfirmDialogOpen = false;
        });
        ResetInterfacePreferencesCommand = new RelayCommand(ResetInterfacePreferences);
        RequestGracefulCloseConfirmCommand = new RelayCommand(PromptGracefulCloseSelectedConfirm, () => SelectedProcess is not null && !_isClosingProcess);
        RequestRestoreAllTweaksConfirmCommand = new RelayCommand(PromptRestoreAllTweaksConfirm);

        OpenGitHubRepoCommand = new RelayCommand(() => OpenExternalUrl(OfficialGitHubRepoUrl));
        OpenCreatorGitHubCommand = new RelayCommand(() => OpenExternalUrl(OfficialCreatorUrl));
        OpenGitHubReleasesCommand = new RelayCommand(() => OpenExternalUrl(OfficialReleasesUrl));
        OpenGitHubIssuesCommand = new RelayCommand(() => OpenExternalUrl(OfficialIssuesUrl));
        StarOnGitHubCommand = new RelayCommand(() =>
        {
            OpenExternalUrl(OfficialGitHubRepoUrl);
            PushNotification(
                T("Thank You for Your Support!", "سپاس از حمایت ارزشمند شما! ⭐"),
                T("GitHub opened — click the ⭐ Star button at the top-right of the repository page.", "صفحه گیت‌هاب باز شد — از گوشه بالا سمت راست روی دکمه ⭐ Star بزنید."),
                "Success");
        });
        CopyShareInviteCommand = new RelayCommand(() =>
        {
            var inviteText = T(
                "Check out Ravan — a free, open-source Windows 10/11 portable optimizer with zero SSD strain & Smart App Shield:\nhttps://github.com/ChilitoTools/Ravan/releases/latest",
                "نرم‌افزار رایگان و متن‌باز روان (بهینه‌ساز کلاسیک و پایدار ویندوز ۱۰/۱۱ بدون فشار روی SSD و با محافظ هوشمند برنامه‌های باز):\nhttps://github.com/ChilitoTools/Ravan/releases/latest");
            TryCopyTextToClipboard(inviteText,
                T("Share Invite Copied!", "لینک دانلود و متن معرفی کپی شد!"),
                T("Paste and share the download link with your friends.", "لینک دانلود و متن معرفی برنامه در کلیپ‌بورد کپی شد — برای دوستانتان بفرستید."));
        });
        CopyGitHubUrlCommand = new RelayCommand(() =>
        {
            TryCopyTextToClipboard(OfficialGitHubRepoUrl,
                T("GitHub URL Copied!", "آدرس گیت‌هاب کپی شد!"),
                OfficialGitHubRepoUrl);
        });

        InitializeOneClick();
        InitializeStartupAndErrors();
        RefreshExtendedLanguageDisplays();

        PushNotification(
            T("Ready", "آماده"),
            T("Live monitoring is running. Nothing is changed until you ask.", "پایش زنده فعال است. تا وقتی شما نخواهید، چیزی تغییر نمی‌کند."),
            "Success",
            showToast: false);
    }

    public void ShowConfirmationPreview(string title, string previewDetails, string riskNote, string confirmBtnLabel, Action onConfirm)
    {
        ConfirmDialogTitle = title;
        ConfirmDialogPreview = previewDetails;
        ConfirmDialogRiskNote = riskNote;
        ConfirmDialogButtonText = confirmBtnLabel;
        _pendingConfirmedAction = onConfirm;
        IsConfirmDialogOpen = true;
    }

    public void PushNotification(string title, string message, string severity = "Info", bool showToast = true)
    {
        var accent = severity switch
        {
            "Success" => TryFindBrush("SuccessBrush", Brushes.Goldenrod),
            "Warning" => TryFindBrush("WarningBrush", Brushes.Goldenrod),
            "Critical" => TryFindBrush("CriticalBrush", Brushes.IndianRed),
            _ => TryFindBrush("AccentPrimaryBrush", Brushes.Goldenrod)
        };

        var item = new AppNotificationItem(Guid.NewGuid().ToString("N")[..8], DateTimeOffset.UtcNow, title, message, severity, accent);
        Notifications.Insert(0, item);
        while (Notifications.Count > 30)
        {
            Notifications.RemoveAt(Notifications.Count - 1);
        }

        OnPropertyChanged(nameof(HasNotifications));
        OnPropertyChanged(nameof(NotificationCount));

        if (!showToast)
        {
            return;
        }

        LatestToast = item;
        HasActiveToast = true;

        // Auto-dismiss the floating toast after 5 seconds (it stays in the Notification Center)
        _ = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            var app = Application.Current;
            if (app is null || _isDisposed)
            {
                return;
            }

            await app.Dispatcher.InvokeAsync(() =>
            {
                if (ReferenceEquals(LatestToast, item))
                {
                    HasActiveToast = false;
                }
            });
        });
    }

    private string LocalizeSensorText(string text)
    {
        if (_currentLanguage != AppLanguage.Persian)
        {
            return text switch
            {
                "سنسور موجود نیست" => "Unavailable (no GPU sensor)",
                "در دسترس نیست" => "Unavailable",
                _ => text.Replace("در حال آماده‌سازی", "Warming up", StringComparison.Ordinal)
            };
        }

        if (text.StartsWith("Unavailable", StringComparison.OrdinalIgnoreCase))
        {
            return text.Contains("GPU", StringComparison.OrdinalIgnoreCase) ? "سنسور موجود نیست" : "در دسترس نیست";
        }

        return text.Replace("Warming up", "در حال آماده‌سازی", StringComparison.OrdinalIgnoreCase);
    }

    private static Brush TryFindBrush(string key, Brush fallback)
    {
        return Application.Current?.Resources[key] as Brush ?? fallback;
    }

    private async Task DispatchExtendedTelemetryAsync(CancellationToken ct)
    {
        var probeGpu = !_isWindowHiddenOrMinimized && (_isAdvancedMode && (_activePageIndex == 0 || _activePageIndex == 4));
        var ext = await Task.Run(() => _extendedReader.Capture(probeGpu), ct).ConfigureAwait(false);
        var memSnap = _latestSnapshot?.Memory;

        if (ext.NetworkDownloadBytesPerSec.HasValue || ext.NetworkUploadBytesPerSec.HasValue)
        {
            // Scale throughput softly into 0..100 visual range (10 MB/s = 100% scale indicator)
            var totalBps = (ext.NetworkDownloadBytesPerSec ?? 0) + (ext.NetworkUploadBytesPerSec ?? 0);
            _netDownHistory.Add(Math.Clamp(totalBps / (10.0 * 1024 * 1024) * 100.0, 0.0, 100.0));
        }
        if (ext.DiskActivityPercent.HasValue)
        {
            _diskHistory.Add(ext.DiskActivityPercent.Value);
        }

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

            SystemUptimeText = ext.SystemUptimeDisplay;
            NetworkThroughputText = ext.NetworkThroughputDisplay;
            DiskActivityText = LocalizeSensorText(ext.DiskActivityDisplay);
            DiskPercentNumeric = ext.DiskActivityPercent ?? 0.0;
            GpuTelemetryText = LocalizeSensorText(ext.GpuTelemetryDisplay);
            GpuPercentNumeric = ext.GpuUtilizationPercent ?? 0.0;
            GpuGaugeTitle = ext.GpuUtilizationPercent.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"{ext.GpuUtilizationPercent.Value:F0}%")
                : "N/A";
            if (InstalledGpus.Count > 0)
            {
                PrimaryGpuName = InstalledGpus[0].Name;
            }
            CpuTemperatureText = LocalizeSensorText(ext.CpuTemperatureDisplay);

            if (memSnap is not null)
            {
                CachedRamText = LocalizeSensorText(FormattingHelpers.FormatBytesOrUnavailable(memSnap.SystemCacheBytes));
                if (memSnap.TotalPhysicalBytes is > 0 && memSnap.AvailablePhysicalBytes.HasValue)
                {
                    UsedRamText = FormattingHelpers.FormatBytesOrUnavailable(memSnap.TotalPhysicalBytes.Value - memSnap.AvailablePhysicalBytes.Value);
                }
            }

            if (_isWindowHiddenOrMinimized)
            {
                return;
            }

            if (_isAdvancedMode && _activePageIndex == 6)
            {
                NetThroughputSeries = _netDownHistory.ToArray();
            }

            if (_isAdvancedMode && _activePageIndex == 0)
            {
                DiskActivitySeries = _diskHistory.ToArray();
            }

            if (_isAdvancedMode && _activePageIndex == 1)
            {
                for (var i = 0; i < ext.PerCoreCpu.Count && i < PerCoreBars.Count; i++)
                {
                    var c = ext.PerCoreCpu[i];
                    PerCoreBars[i].UtilizationPercent = c.UtilizationPercent;
                    PerCoreBars[i].PercentDisplay = string.Create(CultureInfo.InvariantCulture, $"{c.UtilizationPercent:F0}%");
                }
            }

            if (_isAdvancedMode && _activePageIndex == 5 && ext.FixedDrives.Count > 0 && FixedDrives.Count != ext.FixedDrives.Count)
            {
                FixedDrives.Clear();
                foreach (var d in ext.FixedDrives)
                {
                    FixedDrives.Add(d);
                }
            }
        });
    }

    private void PromptGracefulCloseSelectedConfirm()
    {
        if (SelectedProcess is null)
        {
            return;
        }

        var proc = SelectedProcess;
        ShowConfirmationPreview(
            _currentLanguage == AppLanguage.Persian ? "پیش‌نمایش بستن ایمن پردازش" : "Confirm Graceful Application Close",
            _currentLanguage == AppLanguage.Persian
                ? $"پروسس هدف: {proc.ProcessName} (PID {proc.Pid})\nمسیر: {proc.ExecutablePathDisplay}\nاقدام: ارسال پیام استاندارد WM_CLOSE به پنجره اصلی تا در صورت داشتن فایل ذخیره‌نشده، پنجره ذخیره توسط خود برنامه نمایش داده شود."
                : $"Target: {proc.ProcessName} (PID {proc.Pid})\nPath: {proc.ExecutablePathDisplay}\nAction: Send WM_CLOSE gracefully so the app can prompt you to save open work.",
            _currentLanguage == AppLanguage.Persian
                ? "هشدار: بازگشایی مجدد برنامه نمی‌تواند داده‌های ذخیره‌نشده را برگرداند. هیچ اجباری (TerminateProcess) در این اقدام انجام نمی‌شود."
                : "Notice: Reopening the app cannot restore unsaved work if discarded.",
            _currentLanguage == AppLanguage.Persian ? "ارسال WM_CLOSE" : "Send WM_CLOSE",
            () => GracefulCloseSelectedCommand.Execute(null));
    }

    private void PromptRestoreAllTweaksConfirm()
    {
        ShowConfirmationPreview(
            _currentLanguage == AppLanguage.Persian ? "بازگردانی کامل تمام تنظیمات بکاپ‌شده" : "Restore All Backed-Up System Tweaks",
            _currentLanguage == AppLanguage.Persian
                ? "تمام کلیدهای رجیستری، سرویس‌ها و تنظیمات شبکه که توسط روان تغییر داده شده‌اند از فایل پشتیبان (%LOCALAPPDATA%\\Ravan\\tweak-backups.json) به مقدار دقیق قبل برمی‌گردند."
                : "Restores every Registry key, Windows service startup state, and network setting changed by Ravan back to its recorded original value.",
            _currentLanguage == AppLanguage.Persian
                ? "اقدام کاملاً ایمن و برگشت‌پذیر است؛ برخی تنظیمات کرنل مانند MSI پس از ریستارت اعمال می‌شوند."
                : "Safe rollback using your saved backup journal. Kernel-level MSI changes take effect after reboot.",
            _currentLanguage == AppLanguage.Persian ? "بازگردانی کامل" : "Restore All",
            () => RestoreAllTweaksBackupCommand.Execute(null));
    }

    private void ResetInterfacePreferences()
    {
        IsDarkTheme = true;
        CompactLayoutMode = false;
        ReducedMotionEnabled = false;
        IsSidebarCollapsed = false;
        MonitoringRefreshIntervalMs = 1000;
        PushNotification(
            T("Preferences Reset", "بازنشانی تنظیمات ظاهر"),
            T("Interface theme, layout density, motion, and refresh cadence restored to defaults.", "تم، چیدمان، انیمیشن و سرعت به‌روزرسانی به حالت پیش‌فرض برگشت."),
            "Info");
    }

    private void RebuildCommandPaletteItems()
    {
        var items = new List<CommandPaletteEntry>
        {
            new(T("One-Click Optimize & Stabilize", "بهینه‌سازی و پایداری یک‌کلیکی"), T("Boost", "بهینه‌سازی"), "F6", () => OneClickOptimizeCommand.Execute(null)),
            new(T("Deep Process Reduction (<80)", "کاهش عمیق پروسس‌ها + تجمیع SvcHost"), T("Boost", "بهینه‌سازی"), "", () => DeepLeanProcessesCommand.Execute(null)),
            new(T("Verify System Stability (6 Pillars)", "تست و تثبیت پایداری سیستم"), T("Safety", "ایمنی"), "", () => VerifyStabilityCommand.Execute(null)),
            new(T("All Startup Programs (Auto-Start Manager)", "مدیریت تمام برنامه‌های شروع خودکار"), T("Navigation", "صفحه‌ها"), "", () => OpenStartupManagerPageCommand.Execute(null)),
            new(T("Windows System Errors & Crash Log", "گزارش خطاهای سیستمی و کرش‌ها"), T("Safety", "ایمنی"), "", () => OpenSystemErrorsPageCommand.Execute(null)),
            new(T("Home", "خانه"), T("Navigation", "صفحه‌ها"), "1", () => { IsAdvancedMode = true; ActivePageIndex = 0; }),
            new(T("CPU Engine", "پردازنده"), T("Navigation", "صفحه‌ها"), "2", () => { IsAdvancedMode = true; ActivePageIndex = 1; }),
            new(T("Memory Engine", "حافظه (رم)"), T("Navigation", "صفحه‌ها"), "3", () => { IsAdvancedMode = true; ActivePageIndex = 2; }),
            new(T("Process Manager", "مدیریت برنامه‌ها"), T("Navigation", "صفحه‌ها"), "4", () => { IsAdvancedMode = true; ActivePageIndex = 3; }),
            new(T("Gaming Mode & GPU", "حالت بازی و گرافیک"), T("Navigation", "صفحه‌ها"), "5", () => { IsAdvancedMode = true; ActivePageIndex = 4; }),
            new(T("Windows Optimization", "بهینه‌سازی ویندوز"), T("Navigation", "صفحه‌ها"), "6", () => { IsAdvancedMode = true; ActivePageIndex = 5; }),
            new(T("Network & Settings", "شبکه و تنظیمات"), T("Navigation", "صفحه‌ها"), "7", () => { IsAdvancedMode = true; ActivePageIndex = 6; }),
            new(T("About Us & Support", "درباره ما و حمایت از ما"), T("Navigation", "صفحه‌ها"), "8", () => { IsAdvancedMode = true; ActivePageIndex = 8; }),
            new(T("Support Us — Star on GitHub", "حمایت از ما — ستاره در گیت‌هاب"), T("Support", "حمایت"), "★", () => StarOnGitHubCommand.Execute(null)),
            new(T("Analyze System", "تحلیل سیستم"), T("Action", "اقدام"), "F5", () => AnalyzeSystemCommand.Execute(null)),
            new(T("Toggle Simple / Pro View", "تغییر نمای ساده / حرفه‌ای"), T("View", "نما"), "Ctrl+M", () => ToggleUiModeCommand.Execute(null)),
            new(T("Switch Language", "تغییر زبان (فارسی / English)"), T("View", "نما"), "Ctrl+L", () => ToggleLanguageCommand.Execute(null)),
            new(T("Toggle Dark / Light Theme", "تغییر حالت تیره / روشن"), T("View", "نما"), "Ctrl+T", () => ToggleThemeCommand.Execute(null)),
            new(T("Stop All Rules & Restore Settings", "توقف و بازگردانی همه‌چیز"), T("Safety", "ایمنی"), "Ctrl+Shift+R", () => StopRulesAndRestoreCommand.Execute(null)),
            new(T("Export Snapshot CSV", "خروجی CSV از وضعیت فعلی"), T("Export", "خروجی"), "Ctrl+E", () => ExportSnapshotCsvCommand.Execute(null)),
            new(T("Lock Timer Resolution (0.50 ms)", "قفل تایمر روی ۰.۵ میلی‌ثانیه"), T("Latency", "تاخیر"), "", () => LockTimer05MsCommand.Execute(null)),
            new(T("Release Timer Lock", "آزاد کردن قفل تایمر"), T("Latency", "تاخیر"), "", () => ReleaseTimerLockCommand.Execute(null)),
            new(T("Flush DNS + Reset ARP & Winsock", "پاک‌کردن DNS و ریست شبکه"), T("Repair", "تعمیر"), "", () => QuickRepairCommand.Execute("flush_network"))
        };

        var q = (_commandPaletteQuery ?? "").Trim();
        if (!string.IsNullOrEmpty(q))
        {
            // Also include live matching processes in Command Palette global search!
            foreach (var proc in Processes.Where(p => p.ProcessName.Contains(q, StringComparison.OrdinalIgnoreCase)).Take(6))
            {
                var captured = proc;
                items.Add(new CommandPaletteEntry(
                    $"Inspect {captured.ProcessName} (PID {captured.Pid} · {captured.CpuDisplay} · {captured.WorkingSetDisplay})",
                    "Running Process",
                    "Jump",
                    () =>
                    {
                        IsAdvancedMode = true;
                        ActivePageIndex = 3;
                        SearchText = captured.ProcessName;
                        SelectedProcess = captured;
                    }));
            }

            items = items
                .Where(x => x.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                            x.Category.Contains(q, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        FilteredCommandPaletteItems.Clear();
        foreach (var item in items)
        {
            FilteredCommandPaletteItems.Add(item);
        }
        SelectedPaletteItem = FilteredCommandPaletteItems.FirstOrDefault();
    }

    private void ExecuteSelectedPaletteItem()
    {
        var item = SelectedPaletteItem ?? FilteredCommandPaletteItems.FirstOrDefault();
        IsCommandPaletteOpen = false;
        item?.ExecuteAction();
    }

    private void OpenExternalUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true
            });
        }
        catch
        {
            TryCopyTextToClipboard(
                url,
                T("Link Copied", "لینک در کلیپ‌بورد کپی شد"),
                T($"Could not open browser automatically. Copied: {url}", $"مرورگر به‌صورت خودکار باز نشد. آدرس کپی شد: \u2066{url}\u2069"));
        }
    }

    private void TryCopyTextToClipboard(string text, string successTitle, string successMessage)
    {
        try
        {
            Clipboard.SetText(text);
            ControlFeedbackText = successTitle;
            PushNotification(successTitle, successMessage, "Success");
        }
        catch (Exception ex)
        {
            PushNotification(
                T("Clipboard Unavailable", "دسترسی به کلیپ‌بورد ناموفق بود"),
                ex.Message,
                "Warning");
        }
    }
}

public sealed class RelayCommand<T> : System.Windows.Input.ICommand
{
    private readonly Action<T?> _execute;
    private readonly Func<T?, bool>? _canExecute;

    public RelayCommand(Action<T?> execute, Func<T?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) =>
        _canExecute is null || _canExecute(parameter is T t ? t : default);

    public void Execute(object? parameter) =>
        _execute(parameter is T t ? t : default);

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
