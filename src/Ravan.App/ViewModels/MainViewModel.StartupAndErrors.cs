using System.Collections.ObjectModel;
using Ravan.App.Infrastructure;
using Ravan.Core.Booster;
using Ravan.Core.Localization;
using Ravan.Core.Startup;
using Ravan.Core.Tweaks;

namespace Ravan.App.ViewModels;

public sealed partial class MainViewModel
{
    private UniversalStartupManager? _universalStartupManager;
    private readonly SystemErrorDiagnosticEngine _errorDiagnosticEngine = new();
    private readonly List<UniversalStartupItem> _allStartupMaster = new();

    private bool _isStartupSubTabSelected = true;
    private bool _isScanningUniversalStartup;
    private bool _isScanningSystemErrors;
    private bool _hasLoadedUniversalStartupOnce;
    private bool _hasLoadedSystemErrorsOnce;
    private string _universalStartupSearchText = "";
    private int _universalStartupFilterMode; // 0=All, 1=Enabled, 2=Disabled, 3=Apps/Registry/UWP, 4=Tasks, 5=Services
    private string _universalStartupSummaryText = "";
    private string _systemErrorsSummaryText = "";
    private SystemErrorRecord? _selectedSystemError;

    public ObservableCollection<UniversalStartupItem> FilteredUniversalStartupItems { get; } = new();
    public ObservableCollection<SystemErrorRecord> SystemErrorRecords { get; } = new();

    public RelayCommand OpenStartupManagerPageCommand { get; private set; } = null!;
    public RelayCommand OpenSystemErrorsPageCommand { get; private set; } = null!;
    public RelayCommand SelectStartupSubTabCommand { get; private set; } = null!;
    public RelayCommand SelectErrorsSubTabCommand { get; private set; } = null!;
    public RelayCommand RefreshUniversalStartupCommand { get; private set; } = null!;
    public RelayCommand<object?> FilterStartupModeCommand { get; private set; } = null!;
    public RelayCommand<UniversalStartupItem?> ToggleUniversalStartupItemCommand { get; private set; } = null!;
    public RelayCommand ScanSystemErrorsCommand { get; private set; } = null!;

    public bool IsStartupErrorsPage => _activePageIndex == 7;

    public bool IsStartupSubTabSelected
    {
        get => _isStartupSubTabSelected;
        set
        {
            if (SetProperty(ref _isStartupSubTabSelected, value))
            {
                OnPropertyChanged(nameof(IsErrorsSubTabSelected));
                if (value && !_hasLoadedUniversalStartupOnce)
                {
                    _ = RefreshUniversalStartupItemsAsync();
                }
                else if (!value && !_hasLoadedSystemErrorsOnce)
                {
                    _ = ScanRecentSystemErrorsAsync();
                }
            }
        }
    }

    public bool IsErrorsSubTabSelected => !_isStartupSubTabSelected;

    public bool IsScanningUniversalStartup
    {
        get => _isScanningUniversalStartup;
        private set => SetProperty(ref _isScanningUniversalStartup, value);
    }

    public bool IsScanningSystemErrors
    {
        get => _isScanningSystemErrors;
        private set => SetProperty(ref _isScanningSystemErrors, value);
    }

    public string UniversalStartupSearchText
    {
        get => _universalStartupSearchText;
        set
        {
            if (SetProperty(ref _universalStartupSearchText, value))
            {
                RebuildFilteredUniversalStartupList();
            }
        }
    }

    public int UniversalStartupFilterMode
    {
        get => _universalStartupFilterMode;
        set
        {
            if (SetProperty(ref _universalStartupFilterMode, value))
            {
                RebuildFilteredUniversalStartupList();
            }
        }
    }

    public string UniversalStartupSummaryText
    {
        get => _universalStartupSummaryText;
        private set => SetProperty(ref _universalStartupSummaryText, value);
    }

    public string SystemErrorsSummaryText
    {
        get => _systemErrorsSummaryText;
        private set => SetProperty(ref _systemErrorsSummaryText, value);
    }

    public SystemErrorRecord? SelectedSystemError
    {
        get => _selectedSystemError;
        set
        {
            if (SetProperty(ref _selectedSystemError, value))
            {
                OnPropertyChanged(nameof(HasSelectedSystemError));
                OnPropertyChanged(nameof(SelectedErrorPlainTitle));
                OnPropertyChanged(nameof(SelectedErrorFixGuidance));
                OnPropertyChanged(nameof(SelectedErrorRawDetails));
            }
        }
    }

    public bool HasSelectedSystemError => _selectedSystemError is not null;

    public string SelectedErrorPlainTitle => _selectedSystemError is null
        ? ""
        : (_currentLanguage == AppLanguage.Persian ? _selectedSystemError.PlainTitleFa : _selectedSystemError.PlainTitleEn);

    public string SelectedErrorFixGuidance => _selectedSystemError is null
        ? ""
        : (_currentLanguage == AppLanguage.Persian ? _selectedSystemError.FixGuidanceFa : _selectedSystemError.FixGuidanceEn);

    public string SelectedErrorRawDetails => _selectedSystemError?.RawDetails ?? "";

    private void InitializeStartupAndErrors()
    {
        _universalStartupManager = new UniversalStartupManager(_tweaksEngine.Backups);

        OpenStartupManagerPageCommand = new RelayCommand(() =>
        {
            IsAdvancedMode = true;
            ActivePageIndex = 7;
            IsStartupSubTabSelected = true;
            if (!_hasLoadedUniversalStartupOnce)
            {
                _ = RefreshUniversalStartupItemsAsync();
            }
        });

        OpenSystemErrorsPageCommand = new RelayCommand(() =>
        {
            IsAdvancedMode = true;
            ActivePageIndex = 7;
            IsStartupSubTabSelected = false;
            if (!_hasLoadedSystemErrorsOnce)
            {
                _ = ScanRecentSystemErrorsAsync();
            }
        });

        SelectStartupSubTabCommand = new RelayCommand(() => IsStartupSubTabSelected = true);
        SelectErrorsSubTabCommand = new RelayCommand(() => IsStartupSubTabSelected = false);

        RefreshUniversalStartupCommand = new RelayCommand(() => _ = RefreshUniversalStartupItemsAsync(), () => !_isScanningUniversalStartup);
        FilterStartupModeCommand = new RelayCommand<object?>(param =>
        {
            if (param is not null && int.TryParse(param.ToString(), out var mode))
            {
                UniversalStartupFilterMode = mode;
            }
        });

        ToggleUniversalStartupItemCommand = new RelayCommand<UniversalStartupItem?>(item =>
        {
            if (item is not null)
            {
                _ = ToggleUniversalStartupItemAsync(item);
            }
        });

        ScanSystemErrorsCommand = new RelayCommand(() => _ = ScanRecentSystemErrorsAsync(), () => !_isScanningSystemErrors);

        UniversalStartupSummaryText = T(
            "Click 'Scan All Startup Apps' to inspect every program, Store app, task, and service that runs at boot.",
            "فهرست تمام برنامه‌ها، اپ‌های استور، وظایف زمان‌بندی و سرویس‌هایی که هنگام روشن‌شدن ویندوز اجرا می‌شوند.");
        SystemErrorsSummaryText = T(
            "Click 'Scan System Errors' to inspect Windows System & Application crash/error logs.",
            "گزارش خطاهای واقعی ثبت‌شده در ویندوز همراه با توضیح ساده فارسی و راهکار رفع هر خطا.");
    }

    private void EnsureStartupAndErrorsLoadedWhenPageSelected()
    {
        if (_activePageIndex != 7)
        {
            return;
        }

        if (_isStartupSubTabSelected && !_hasLoadedUniversalStartupOnce)
        {
            _ = RefreshUniversalStartupItemsAsync();
        }
        else if (!_isStartupSubTabSelected && !_hasLoadedSystemErrorsOnce)
        {
            _ = ScanRecentSystemErrorsAsync();
        }
    }

    private static void RunOnUi(Action action)
    {
        var disp = System.Windows.Application.Current?.Dispatcher;
        if (disp is not null && !disp.CheckAccess())
        {
            disp.Invoke(action);
        }
        else
        {
            action();
        }
    }

    private Task? _activeStartupScanTask;
    private Task? _activeErrorScanTask;

    public Task RefreshUniversalStartupItemsAsync()
    {
        if (_activeStartupScanTask is { IsCompleted: false } running)
        {
            return running;
        }

        _activeStartupScanTask = RefreshUniversalStartupItemsCoreAsync();
        return _activeStartupScanTask;
    }

    private async Task RefreshUniversalStartupItemsCoreAsync()
    {
        if (_universalStartupManager is null)
        {
            return;
        }

        RunOnUi(() =>
        {
            IsScanningUniversalStartup = true;
            RefreshUniversalStartupCommand?.RaiseCanExecuteChanged();
            UniversalStartupSummaryText = T("Scanning all Windows startup locations…", "در حال اسکن تمام مسیرهای شروع خودکار ویندوز (رجیستری، پوشه‌ها، اپ‌های استور، زمان‌بندی و سرویس‌ها)…");
        });

        try
        {
            // Phase 1 (~15ms): instant Registry, Folders, UWP StartupTasks, and Boot Services
            var fastItems = await _universalStartupManager.ScanAllStartupItemsAsync(includeScheduledTasks: false).ConfigureAwait(false);
            RunOnUi(() =>
            {
                _allStartupMaster.Clear();
                _allStartupMaster.AddRange(fastItems);
                RebuildFilteredUniversalStartupList();
            });

            // Phase 2: full scan including Scheduled Tasks
            var allItems = await _universalStartupManager.ScanAllStartupItemsAsync(includeScheduledTasks: true).ConfigureAwait(false);
            RunOnUi(() =>
            {
                _allStartupMaster.Clear();
                _allStartupMaster.AddRange(allItems);
                _hasLoadedUniversalStartupOnce = true;
                RebuildFilteredUniversalStartupList();
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                IsScanningUniversalStartup = false;
                RefreshUniversalStartupCommand?.RaiseCanExecuteChanged();
            });
        }
    }

    private void RebuildFilteredUniversalStartupList()
    {
        var q = (_universalStartupSearchText ?? "").Trim();
        var filtered = _allStartupMaster.Where(item =>
        {
            var modeOk = _universalStartupFilterMode switch
            {
                1 => item.IsEnabled,
                2 => !item.IsEnabled,
                3 => item.Kind is UniversalStartupKind.UserRegistryRun or UniversalStartupKind.MachineRegistryRun
                    or UniversalStartupKind.UserStartupFolder or UniversalStartupKind.CommonStartupFolder
                    or UniversalStartupKind.UwpStoreStartupTask,
                4 => item.Kind == UniversalStartupKind.ScheduledTask,
                5 => item.Kind == UniversalStartupKind.ThirdPartyAutoService,
                _ => true
            };
            if (!modeOk)
            {
                return false;
            }

            if (string.IsNullOrEmpty(q))
            {
                return true;
            }

            return item.FriendlyName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   item.CommandOrPath.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   item.CategoryFa.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   item.CategoryEn.Contains(q, StringComparison.OrdinalIgnoreCase);
        }).ToList();

        FilteredUniversalStartupItems.Clear();
        foreach (var i in filtered)
        {
            FilteredUniversalStartupItems.Add(i);
        }

        var total = _allStartupMaster.Count;
        var enabledCount = _allStartupMaster.Count(x => x.IsEnabled);
        var disabledCount = total - enabledCount;

        UniversalStartupSummaryText = T(
            $"Found {total} auto-start entries ({enabledCount} enabled at boot, {disabledCount} disabled) — showing {filtered.Count}.",
            $"مجموع \u2066{total}\u2069 برنامه و سرویس شروع خودکار شناسایی شد (\u2066{enabledCount}\u2069 مورد فعال هنگام روشن‌شدن ویندوز، \u2066{disabledCount}\u2069 مورد غیرفعال) — نمایش \u2066{filtered.Count}\u2069 مورد.");
    }

    private async Task ToggleUniversalStartupItemAsync(UniversalStartupItem item)
    {
        if (_universalStartupManager is null)
        {
            return;
        }

        var targetEnable = !item.IsEnabled;
        var res = await _universalStartupManager.SetStartupItemStateAsync(item, targetEnable);
        if (res.Kind == TweakResultKind.RequiresAdmin)
        {
            ShowConfirmationPreview(
                T("Administrator Required", "نیاز به دسترسی مدیر سیستم (Admin)"),
                IsFa ? res.MessageFa : res.MessageEn,
                T("Click confirm to relaunch Ravan as Administrator so you can disable system-wide startup entries.", "با تأیید این پنجره، برنامه با دسترسی مدیر باز می‌شود تا بتوانید برنامه‌ها و سرویس‌های سراسری ویندوز را نیز غیرفعال کنید."),
                T("Relaunch as Admin", "اجرا با دسترسی مدیر"),
                () => RelaunchAsAdminCommand.Execute(null));
            return;
        }

        var msg = IsFa ? res.MessageFa : res.MessageEn;
        ControlFeedbackText = msg;
        PushNotification(
            res.Succeeded ? T("Startup Updated", "تغییر شروع خودکار") : T("Startup Notice", "توجه"),
            msg,
            res.Succeeded ? "Success" : "Warning");
        RebuildFilteredUniversalStartupList();
    }

    public Task ScanRecentSystemErrorsAsync()
    {
        if (_activeErrorScanTask is { IsCompleted: false } running)
        {
            return running;
        }

        _activeErrorScanTask = ScanRecentSystemErrorsCoreAsync();
        return _activeErrorScanTask;
    }

    private async Task ScanRecentSystemErrorsCoreAsync()
    {
        RunOnUi(() =>
        {
            IsScanningSystemErrors = true;
            ScanSystemErrorsCommand?.RaiseCanExecuteChanged();
            SystemErrorsSummaryText = T("Reading Windows System & Application Event Logs…", "در حال بررسی گزارش خطاهای سیستم و برنامه‌های ویندوز (۷ روز اخیر)…");
        });

        try
        {
            var rep = await _errorDiagnosticEngine.ScanRecentSystemErrorsAsync(lookbackDays: 7, maxPerLog: 35).ConfigureAwait(false);
            RunOnUi(() =>
            {
                SystemErrorRecords.Clear();
                foreach (var rec in rep.Records)
                {
                    SystemErrorRecords.Add(rec);
                }

                _hasLoadedSystemErrorsOnce = true;
                SelectedSystemError = SystemErrorRecords.FirstOrDefault();
                SystemErrorsSummaryText = IsFa ? rep.SummaryFa : rep.SummaryEn;
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                IsScanningSystemErrors = false;
                ScanSystemErrorsCommand?.RaiseCanExecuteChanged();
            });
        }
    }

    private void RefreshStartupAndErrorsLanguage()
    {
        if (_hasLoadedUniversalStartupOnce)
        {
            RebuildFilteredUniversalStartupList();
        }
        OnPropertyChanged(nameof(SelectedErrorPlainTitle));
        OnPropertyChanged(nameof(SelectedErrorFixGuidance));
    }
}
