using System.Windows;
using Ravan.App.ViewModels;
using Ravan.Core.Sampling;

namespace Ravan.App;

public partial class App : Application
{
    private MainViewModel? _mainViewModel;

    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += (_, args) =>
        {
            Console.Error.WriteLine("[DispatcherUnhandledException] " + args.Exception);
            args.Handled = false;
        };

        try
        {
            base.OnStartup(e);
            Ravan.App.Infrastructure.EmbeddedFontBootstrapper.EnsureInitialized(Resources);

            var telemetryProvider = new Win32TelemetryProvider();
            _mainViewModel = new MainViewModel(telemetryProvider);

            var window = new MainWindow
            {
                DataContext = _mainViewModel
            };
            MainWindow = window;
            ShutdownMode = ShutdownMode.OnMainWindowClose;

            var startHidden = e.Args.Any(a =>
                string.Equals(a, "--start-hidden", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));

            if (startHidden)
            {
                window.WindowState = WindowState.Minimized;
                window.ShowInTaskbar = false;
                window.Show();
                window.HideToTray();
            }
            else
            {
                window.Show();
            }

            if (e.Args.Any(a => string.Equals(a, "--auto-ultra-lean", StringComparison.OrdinalIgnoreCase)))
            {
                var vm = _mainViewModel;
                window.Dispatcher.BeginInvoke(new Action(() => vm.TriggerAutoUltraLeanFromCommandLine()), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[StartupException] " + ex);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mainViewModel?.Dispose();
        base.OnExit(e);
    }
}
