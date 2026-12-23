using System.ComponentModel;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using Ravan.App.Infrastructure;
using Ravan.App.ViewModels;

namespace Ravan.App;

public partial class MainWindow : Window
{
    private Win32TrayService? _trayService;
    private bool _explicitExitRequested;

    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        StateChanged += OnWindowVisibilityOrStateChanged;
        IsVisibleChanged += (_, _) => UpdateActivityCadence();
        SourceInitialized += OnSourceInitialized;
        Closing += OnWindowClosing;
        Closed += OnWindowClosed;
        AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((_, _) => ScheduleTranslation()), true);
    }

    private bool _translationQueued;

    private void OnVmLanguageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.CurrentLanguage)
            or nameof(MainViewModel.ActivePageIndex)
            or nameof(MainViewModel.IsStartupSubTabSelected)
            or nameof(MainViewModel.IsAdvancedMode)
            or nameof(MainViewModel.IsCommandPaletteOpen)
            or nameof(MainViewModel.IsNotificationDrawerOpen)
            or nameof(MainViewModel.IsConfirmDialogOpen))
        {
            ScheduleTranslation();
        }
    }

    /// <summary>Translates literal XAML strings for the active language (debounced, UI thread).</summary>
    private void ScheduleTranslation()
    {
        if (_translationQueued) return;
        _translationQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _translationQueued = false;
            if (DataContext is MainViewModel vm)
            {
                var isFa = vm.CurrentLanguage == Ravan.Core.Localization.AppLanguage.Persian;
                RootLayoutGrid.Language = System.Windows.Markup.XmlLanguage.GetLanguage(isFa ? "fa-IR" : "en-US");
                Title = isFa
                    ? "روان — بهینه‌ساز هوشمند ویندوز"
                    : "Ravan — Classic Windows Performance & Stability Suite";
                UiLiteralTranslator.Apply(this, isFa);
            }
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        InputBindings.Clear();
        if (e.OldValue is MainViewModel oldVm) oldVm.PropertyChanged -= OnVmLanguageChanged;
        if (e.NewValue is not MainViewModel vm)
        {
            return;
        }
        vm.PropertyChanged += OnVmLanguageChanged;
        ScheduleTranslation();
        InputBindings.Add(new KeyBinding(vm.OneClickOptimizeCommand, Key.F6, ModifierKeys.None));

        // Explicitly bind keyboard shortcuts directly to ViewModel commands
        // (avoids WPF InputBindingCollection Freezable InheritanceContext null-Command quirk).
        InputBindings.Add(new KeyBinding(vm.AnalyzeSystemCommand, Key.F5, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(vm.AnalyzeSystemCommand, Key.R, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.CancelAnalysisCommand, Key.Escape, ModifierKeys.None));
        InputBindings.Add(new KeyBinding(vm.ToggleUiModeCommand, Key.M, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.ToggleLanguageCommand, Key.L, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.ToggleThemeCommand, Key.T, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.UndoLatestChangeCommand, Key.U, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.ExportSnapshotCsvCommand, Key.E, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(vm.StopRulesAndRestoreCommand, Key.R, ModifierKeys.Control | ModifierKeys.Shift));
        InputBindings.Add(new KeyBinding(vm.OpenCommandPaletteCommand, Key.K, ModifierKeys.Control));

        vm.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not MainViewModel vm)
        {
            return;
        }

        if (e.PropertyName == nameof(MainViewModel.ActivePageIndex) && !vm.ReducedMotionEnabled)
        {
            var fade = new DoubleAnimation(0.55, 1.0, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            PageContentHost.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (DataContext is not MainViewModel vm)
        {
            return;
        }

        DwmWindowHelper.ApplyWindowStyling(this, vm.IsDarkTheme);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MainViewModel.IsDarkTheme))
            {
                DwmWindowHelper.ApplyWindowStyling(this, vm.IsDarkTheme);
            }
        };

        _trayService = new Win32TrayService(
            this,
            getActiveProfile: () => vm.SelectedProfile,
            getIsPaused: () => vm.IsPaused,
            onShowDashboard: RestoreFromTray,
            onSelectProfile: p => vm.SelectedProfile = p,
            onTogglePause: () => vm.TogglePauseCommand.Execute(null),
            onStopAndRestore: () => vm.StopRulesAndRestoreCommand.Execute(null),
            onPowerStatusChanged: vm.NotifyOsPowerStatusChanged,
            onExitApplication: () =>
            {
                _explicitExitRequested = true;
                Close();
            });
        _trayService.Attach();
    }

    public void HideToTray()
    {
        Hide();
        UpdateActivityCadence();
    }

    public void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        UpdateActivityCadence();
    }

    public void RequestExplicitClose()
    {
        _explicitExitRequested = true;
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        // Normal close exits cleanly and restores owned settings; Hide to Tray button puts Ravan in background tray mode.
        _ = _explicitExitRequested;
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _trayService?.Dispose();
        _trayService = null;
    }

    private void OnWindowVisibilityOrStateChanged(object? sender, EventArgs e) => UpdateActivityCadence();

    private void UpdateActivityCadence()
    {
        if (DataContext is MainViewModel vm)
        {
            var isReduced = !IsVisible || WindowState == WindowState.Minimized;
            vm.SetWindowReducedActivityMode(isReduced);
        }
    }
}
