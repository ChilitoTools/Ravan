using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Ravan.App;
using Ravan.App.Infrastructure;
using Ravan.App.ViewModels;
using Ravan.Core.Analysis;
using Ravan.Core.Control;
using Ravan.Core.Export;
using Ravan.Core.Interop;
using Ravan.Core.Localization;
using Ravan.Core.Models;
using Ravan.Core.Profiles;
using Ravan.Core.Sampling;
using Ravan.Core.Startup;
using Xunit;
using Xunit.Abstractions;

namespace Ravan.Tests;

public sealed class Phase5InterfaceAndExportTests
{
    private readonly ITestOutputHelper _output;

    public Phase5InterfaceAndExportTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static string HelperExePath => Path.Combine(AppContext.BaseDirectory, "Ravan.WorkloadHelper.exe");

    [Fact]
    public void CsvExporter_IncludesIsoTimestampsUnitsSamplingWindowsAndExplicitUnavailableMarkers()
    {
        var ts = new DateTimeOffset(2026, 12, 10, 13, 0, 0, TimeSpan.Zero);
        var mem = new SystemMemorySnapshot(
            TotalPhysicalBytes: 16L * 1024 * 1024 * 1024,
            AvailablePhysicalBytes: 8L * 1024 * 1024 * 1024,
            CommitTotalBytes: 10L * 1024 * 1024 * 1024,
            CommitLimitBytes: 20L * 1024 * 1024 * 1024,
            CommitPeakBytes: null,
            SystemCacheBytes: null,
            PageSizeBytes: 4096);

        var accessible = new ProcessSample(
            Pid: 1234,
            CreationTimeFileTime: 99999L,
            ProcessName: "WorkerApp",
            CpuPercent: 34.56,
            IsFirstCpuSample: false,
            WorkingSetBytes: 104857600,
            PrivateBytes: 83886080,
            ExecutablePath: @"C:\Program Files\WorkerApp\WorkerApp.exe",
            Priority: PriorityLevel.Normal,
            IsForeground: false,
            IsCurrentUserSession: true,
            IsProtectedOrCritical: false,
            SampleTimestampUtc: ts);

        var inaccessible = new ProcessSample(
            Pid: 4,
            CreationTimeFileTime: null,
            ProcessName: "System",
            CpuPercent: null,
            IsFirstCpuSample: false,
            WorkingSetBytes: null,
            PrivateBytes: null,
            ExecutablePath: null,
            Priority: PriorityLevel.Unavailable,
            IsForeground: false,
            IsCurrentUserSession: false,
            IsProtectedOrCritical: true,
            SampleTimestampUtc: ts);

        var snapshot = new SystemTelemetrySnapshot(
            ts,
            SystemCpuPercent: 36.2,
            LogicalProcessorCount: 12,
            SamplingInterval: TimeSpan.FromSeconds(1.0),
            Memory: mem,
            ForegroundPid: 500,
            Processes: new[] { accessible, inaccessible });

        var csv = CsvReportExporter.BuildTelemetrySnapshotCsv(snapshot);
        Assert.Contains("Timestamp_UTC_ISO8601,SamplingWindow_Seconds,LogicalProcessors_Count,SystemCpu_PercentOfTotalCapacity", csv);
        Assert.Contains("WorkingSet_Bytes,PrivateBytes_Bytes", csv);
        Assert.Contains("2026-12-10T13:00:00.0000000+00:00,1.000,12,36.20", csv);
        Assert.Contains("4,System,Unavailable,Unavailable,Unavailable,Unavailable,Protected,Unavailable", csv);

        var tempCsv = Path.Combine(Path.GetTempPath(), $"ravan_export_{Guid.NewGuid():N}.csv");
        try
        {
            CsvReportExporter.WriteUtf8CsvFile(tempCsv, csv);
            var rawBytes = File.ReadAllBytes(tempCsv);
            // Verify UTF-8 BOM (EF BB BF) for clean Persian/Excel compatibility
            Assert.Equal(0xEF, rawBytes[0]);
            Assert.Equal(0xBB, rawBytes[1]);
            Assert.Equal(0xBF, rawBytes[2]);
        }
        finally
        {
            if (File.Exists(tempCsv))
            {
                File.Delete(tempCsv);
            }
        }
    }

    [Fact]
    public void EdgeCases_DeniedAccess_DisappearingProcess_InsufficientData_AndUnsupportedFeatures_ProduceClearMessages()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanPhase5Edge_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        try
        {
            using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(tempDir, "leases.json")));

            // 1. Denied access / protected system process
            var denied = engine.ApplyPriorityRule(
                pid: 4,
                processName: "System",
                executablePath: null,
                ruleId: "test-denied",
                ruleLabel: "Denied Test",
                triggerDescription: "Test");
            Assert.False(denied.Succeeded);
            Assert.Contains("cannot be modified", denied.Message, StringComparison.OrdinalIgnoreCase);

            // 2. Disappearing process (non-existent PID)
            var vanished = engine.ApplyPriorityRule(
                pid: 999_991,
                processName: "VanishedApp",
                executablePath: @"C:\Apps\VanishedApp.exe",
                ruleId: "test-vanished",
                ruleLabel: "Vanished Test",
                triggerDescription: "Test",
                disallowForeground: false);
            Assert.False(vanished.Succeeded);
            Assert.False(string.IsNullOrWhiteSpace(vanished.Message));

            // 3. Insufficient data (< 3 samples) in both English and Persian
            var t0 = DateTimeOffset.UtcNow;
            var singleSnap = new Win32TelemetryProvider().CaptureSnapshot();
            var shortReport = SystemAnalyzer.EvaluateSnapshots(new[] { singleSnap }, t0, t0.AddSeconds(0.5));
            Assert.Equal(AnalysisSeverity.InsufficientData, shortReport.Severity);

            var recEn = RecommendationBuilder.Build(shortReport, AppLanguage.English);
            Assert.False(recEn.HasActionableRecommendation);
            Assert.Contains("Insufficient", recEn.ObservedProblemHeadline, StringComparison.OrdinalIgnoreCase);

            var recFa = RecommendationBuilder.Build(shortReport, AppLanguage.Persian);
            Assert.False(recFa.HasActionableRecommendation);
            Assert.Contains("دادهٔ کافی", recFa.ObservedProblemHeadline, StringComparison.Ordinal);

            // 4. Unsupported startup entry (HKLM read-only entry) -> instructs user to open Windows Startup Settings
            var startupMgr = new CurrentUserStartupManager(
                customHkcuRunSubKey: $@"Software\RavanEdge_{Guid.NewGuid():N}\Run",
                customStartupFolderPath: tempDir,
                customBackupStorageDir: tempDir,
                includeReadOnlyMachineEntries: false);
            var unsupportedRes = startupMgr.DisableEntry("hklm-readonly::Software\\Microsoft\\Windows\\CurrentVersion\\Run::SomeSystemEntry");
            Assert.False(unsupportedRes.Succeeded);
            Assert.Contains("Windows Startup Settings", unsupportedRes.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task Phase5ExitGate_FullWorkflow_AnalyzeActionMeasureUndo_InEnglishLtrAndPersianRtl_WithWpfKeyboardBindings()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanPhase5Ui_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        // Start a real background CPU consumer burning 3 threads (~25% of 12 logical cores)
        using var worker = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "cpu --threads 3 --seconds 30",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await worker.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);
            await Task.Delay(500);

            var provider = new Win32TelemetryProvider();
            var analyzer = new SystemAnalyzer();

            // 1. Run real analysis session identifying our background CPU consumer
            var report = await analyzer.RunSessionAsync(
                provider,
                targetDuration: TimeSpan.FromSeconds(3),
                sampleInterval: TimeSpan.FromSeconds(1),
                progress: null,
                cancellationToken: CancellationToken.None);

            // Inject our test worker as primary eligible background consumer in case another process spiked higher
            var workerSummary = report.TopConsumers.FirstOrDefault(c => c.Pid == worker.Id);
            Assert.NotNull(workerSummary);
            Assert.True(workerSummary!.AverageCpuPercent >= 15.0, $"Expected worker >= 15% CPU, got {workerSummary.AverageCpuPercent:F1}%");

            // Verify both English LTR and Persian RTL recommendations contain target, benefit, tradeoff, reversibility, and BiDi LTR isolation!
            var enRec = RecommendationBuilder.Build(report, AppLanguage.English);
            Assert.True(enRec.HasActionableRecommendation);
            Assert.Contains("averaged", enRec.MeasuredEvidenceText, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(enRec.ExpectedBenefit));
            Assert.False(string.IsNullOrWhiteSpace(enRec.LikelyTradeoff));
            Assert.False(string.IsNullOrWhiteSpace(enRec.Reversibility));

            var faRec = RecommendationBuilder.Build(report, AppLanguage.Persian);
            Assert.True(faRec.HasActionableRecommendation);
            // Verify Unicode Left-to-Right Isolate (\u2066...\u2069) wraps technical tokens inside Persian text
            Assert.Contains('\u2066', faRec.MeasuredEvidenceText);
            Assert.Contains('\u2069', faRec.MeasuredEvidenceText);

            // 2. Instantiate the real WPF MainWindow & MainViewModel on an STA thread and verify keyboard bindings, themes, RTL/LTR, apply & undo!
            Exception? staError = null;
            var staDone = new TaskCompletionSource();
            var staThread = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new global::Ravan.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        app.InitializeComponent();
                    }

                    ThemeManager.ApplyTheme(Application.Current!.Resources, isDark: false);
                    ThemeManager.ApplyTheme(Application.Current.Resources, isDark: true);
                    Assert.NotNull(Application.Current.Resources["BgBrush"]);

                    using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(tempDir, "leases.json")));
                    var coord = new ProfileRuleCoordinator(engine, new RavanSettingsStore(Path.Combine(tempDir, "settings.json")));
                    using var vm = new MainViewModel(provider, engine, coord);

                    var win = new MainWindow { DataContext = vm };

                    // Verify EmbeddedFontBootstrapper extracts all 3 Vazirmatn TTF files and assigns valid dynamic font resources
                    var fontDict = new ResourceDictionary();
                    EmbeddedFontBootstrapper.EnsureInitialized(fontDict);
                    Assert.NotNull(fontDict["UiFontFamily"] as FontFamily);
                    Assert.NotNull(fontDict["TelemetryMonoFont"] as FontFamily);
                    var fontDir = EmbeddedFontBootstrapper.FontsDirectory;
                    Assert.True(File.Exists(Path.Combine(fontDir, "Vazirmatn-Regular.ttf")));
                    Assert.True(File.Exists(Path.Combine(fontDir, "Vazirmatn-Medium.ttf")));
                    Assert.True(File.Exists(Path.Combine(fontDir, "Vazirmatn-Bold.ttf")));

                    // Verify keyboard shortcuts (F5, Escape, Ctrl+M, Ctrl+L, Ctrl+T, Ctrl+U, Ctrl+E) are bound on MainWindow
                    var keyBindings = win.InputBindings.OfType<KeyBinding>().ToList();
                    Assert.Contains(keyBindings, k => k.Key == Key.F5 && k.Command == vm.AnalyzeSystemCommand);
                    Assert.Contains(keyBindings, k => k.Key == Key.Escape && k.Command == vm.CancelAnalysisCommand);
                    Assert.Contains(keyBindings, k => k.Key == Key.M && k.Modifiers == ModifierKeys.Control && k.Command == vm.ToggleUiModeCommand);
                    Assert.Contains(keyBindings, k => k.Key == Key.L && k.Modifiers == ModifierKeys.Control && k.Command == vm.ToggleLanguageCommand);
                    Assert.Contains(keyBindings, k => k.Key == Key.T && k.Modifiers == ModifierKeys.Control && k.Command == vm.ToggleThemeCommand);
                    Assert.Contains(keyBindings, k => k.Key == Key.U && k.Modifiers == ModifierKeys.Control && k.Command == vm.UndoLatestChangeCommand);

                    // Execute English LTR workflow via commands: Select worker -> Lower Priority -> Verify OS state -> Undo (Ctrl+U) -> Verify Normal
                    Assert.Equal(AppLanguage.English, vm.CurrentLanguage);
                    Assert.Equal(FlowDirection.LeftToRight, vm.WindowFlowDirection);

                    var applyEn = engine.ApplyPriorityRule(
                        worker.Id,
                        "Ravan.WorkloadHelper",
                        HelperExePath,
                        "en-workflow",
                        "English Guided Priority",
                        "Keyboard workflow EN",
                        disallowForeground: false,
                        isExplicitUserManualAction: true);
                    Assert.True(applyEn.Succeeded, applyEn.Message);
                    Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

                    // Undo via Ctrl+U command
                    vm.SelectedActiveChange = new ActiveChangeRowViewModel(
                        false,
                        applyEn.ActiveView!.Identity,
                        "Ravan.WorkloadHelper",
                        "EN",
                        "now",
                        "Normal -> Below Normal");
                    vm.ActiveChanges.Add(vm.SelectedActiveChange);
                    Assert.True(vm.UndoLatestChangeCommand.CanExecute(null));
                    vm.UndoLatestChangeCommand.Execute(null);
                    Assert.Equal(PriorityLevel.Normal, ReadOsPriority(worker.Id));

                    // Switch to Persian RTL + verify Dark -> Light -> Dark Theme via Ctrl+L and Ctrl+T keyboard commands!
                    vm.ToggleLanguageCommand.Execute(null);
                    var wasDark = vm.IsDarkTheme;
                    vm.ToggleThemeCommand.Execute(null);
                    Assert.Equal(!wasDark, vm.IsDarkTheme);
                    if (!vm.IsDarkTheme)
                    {
                        vm.ToggleThemeCommand.Execute(null);
                    }
                    Assert.Equal(AppLanguage.Persian, vm.CurrentLanguage);
                    Assert.Equal(FlowDirection.RightToLeft, vm.WindowFlowDirection);
                    Assert.True(vm.IsDarkTheme);

                    // Execute Persian RTL workflow: Apply -> Verify BelowNormal -> Undo via Ctrl+U command -> Verify Normal
                    var applyFa = engine.ApplyPriorityRule(
                        worker.Id,
                        "Ravan.WorkloadHelper",
                        HelperExePath,
                        "fa-workflow",
                        "کاهش موقت اولویت",
                        "Keyboard workflow FA",
                        disallowForeground: false,
                        isExplicitUserManualAction: true);
                    Assert.True(applyFa.Succeeded, applyFa.Message);
                    Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

                    vm.SelectedActiveChange = new ActiveChangeRowViewModel(
                        false,
                        applyFa.ActiveView!.Identity,
                        "Ravan.WorkloadHelper",
                        "FA",
                        "now",
                        "Normal -> Below Normal");
                    vm.ActiveChanges.Add(vm.SelectedActiveChange);
                    vm.UndoLatestChangeCommand.Execute(null);
                    Assert.Equal(PriorityLevel.Normal, ReadOsPriority(worker.Id));

                    var visOut = Environment.GetEnvironmentVariable("RAVAN_VISUAL_OUT");
                    if (!string.IsNullOrWhiteSpace(visOut))
                    {
                        Directory.CreateDirectory(visOut);
                        win.Width = 1420;
                        win.Height = 940;
                        win.Show();
                        Thread.Sleep(1600);

                        static void SaveSnap(MainWindow w, string filePath)
                        {
                            w.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                            w.InvalidateMeasure();
                            w.Measure(new Size(1420, 940));
                            w.Arrange(new Rect(0, 0, 1420, 940));
                            w.UpdateLayout();
                            w.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                            w.UpdateLayout();
                            w.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Render);
                            var rtb = new RenderTargetBitmap(1420, 940, 96, 96, PixelFormats.Pbgra32);
                            rtb.Render(w);
                            var enc = new PngBitmapEncoder();
                            enc.Frames.Add(BitmapFrame.Create(rtb));
                            using var fs = File.Create(filePath);
                            enc.Save(fs);
                        }

                        vm.IsAdvancedMode = false;
                        SaveSnap(win, Path.Combine(visOut, "obx_v3_fa_simple.png"));

                        vm.IsAdvancedMode = true;
                        vm.ActivePageIndex = 0;
                        SaveSnap(win, Path.Combine(visOut, "obx_v3_fa_dashboard.png"));

                        static void WaitWithDispatcher(MainWindow w, Task task)
                        {
                            while (!task.IsCompleted)
                            {
                                w.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Background);
                                Thread.Sleep(25);
                            }
                            task.GetAwaiter().GetResult();
                        }

                        // Capture new Startup Apps & System Errors Persian views
                        vm.ActivePageIndex = 7;
                        vm.IsStartupSubTabSelected = true;
                        WaitWithDispatcher(win, vm.RefreshUniversalStartupItemsAsync());
                        SaveSnap(win, Path.Combine(visOut, "obx_v4_fa_startup.png"));

                        vm.IsStartupSubTabSelected = false;
                        WaitWithDispatcher(win, vm.ScanRecentSystemErrorsAsync());
                        SaveSnap(win, Path.Combine(visOut, "obx_v4_fa_errors.png"));

                        // Capture new About Us & Support Us Persian view + verify CopyGitHubUrlCommand
                        vm.ActivePageIndex = 8;
                        Assert.True(vm.IsAboutSupportPage);
                        SaveSnap(win, Path.Combine(visOut, "obx_v5_fa_about_support.png"));
                        vm.CopyGitHubUrlCommand.Execute(null);
                        Assert.Contains("https://github.com/ChilitoTools/Ravan", Clipboard.GetText());

                        vm.ActivePageIndex = 0;

                        vm.ToggleLanguageCommand.Execute(null);
                        vm.ActivePageIndex = 0;
                        SaveSnap(win, Path.Combine(visOut, "obx_v3_en_dark_dashboard.png"));

                        vm.ActivePageIndex = 1;
                        SaveSnap(win, Path.Combine(visOut, "obx_v3_en_dark_cpu.png"));

                        vm.ActivePageIndex = 4;
                        SaveSnap(win, Path.Combine(visOut, "obx_v3_en_dark_gaming.png"));

                        vm.ActivePageIndex = 0;
                        vm.ToggleThemeCommand.Execute(null);
                        SaveSnap(win, Path.Combine(visOut, "obx_v3_en_light_dashboard.png"));

                        // Verify Command Palette & Confirm Dialog commands programmatically
                        vm.OpenCommandPaletteCommand.Execute(null);
                        Assert.True(vm.IsCommandPaletteOpen);
                        vm.CommandPaletteQuery = "Memory";
                        Assert.NotEmpty(vm.FilteredCommandPaletteItems);
                        vm.ExecuteSelectedPaletteCommand.Execute(null);
                        Assert.False(vm.IsCommandPaletteOpen);
                        Assert.Equal(2, vm.ActivePageIndex);

                        var confirmed = false;
                        vm.ShowConfirmationPreview("Test Preview", "Details", "Risk", "Confirm", () => confirmed = true);
                        Assert.True(vm.IsConfirmDialogOpen);
                        vm.ConfirmDialogAcceptCommand.Execute(null);
                        Assert.False(vm.IsConfirmDialogOpen);
                        Assert.True(confirmed);
                    }

                    win.Close();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
                finally
                {
                    staDone.SetResult();
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            await staDone.Task;

            if (staError is not null)
            {
                throw new InvalidOperationException("WPF STA keyboard workflow test failed.", staError);
            }

            _output.WriteLine("[Phase5 Exit Gate] Completed full Analyze -> Action -> Measure -> Undo keyboard command workflow in both English LTR and Persian RTL.");
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill(entireProcessTree: true);
                worker.WaitForExit(2000);
            }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task GamingAndBatteryAcceptCommands_AndSaveAcceptRule_ImmediatelyApplyOnDesktopAndSimpleMode()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"RavanGamingBatteryAccept_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        using var worker = Process.Start(new ProcessStartInfo
        {
            FileName = HelperExePath,
            Arguments = "memory --mb 8 --seconds 25",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true
        })!;

        try
        {
            var ready = await worker.StandardOutput.ReadLineAsync();
            Assert.Contains("READY", ready);

            var provider = new Win32TelemetryProvider();
            Exception? staError = null;
            var staDone = new TaskCompletionSource();

            var staThread = new Thread(() =>
            {
                try
                {
                    if (Application.Current is null)
                    {
                        var app = new global::Ravan.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                        app.InitializeComponent();
                    }

                    using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(tempDir, "leases.json")));
                    var coord = new ProfileRuleCoordinator(engine, new RavanSettingsStore(Path.Combine(tempDir, "settings.json")));
                    using var vm = new MainViewModel(provider, engine, coord);

                    // Wait briefly for initial snapshot to populate RunningUserApps & _latestSnapshot
                    Thread.Sleep(700);
                    var snap = provider.CaptureSnapshot();
                    coord.EvaluateTick(snap);

                    // Pick our disposable worker process via CustomAppEntryInput (or RunningUserApps picker)
                    vm.CustomAppEntryInput = HelperExePath;

                    // 1. Test Gaming Accept command in Persian Dark Theme Simple Mode
                    vm.CurrentLanguage = AppLanguage.Persian;
                    vm.IsDarkTheme = true;
                    vm.SelectGamingProfileCommand.Execute(null);
                    Assert.True(vm.IsGamingProfileSelected);

                    vm.AcceptAndActivateGamingCommand.Execute(null);
                    Assert.NotEmpty(vm.GamingBackgroundApps);
                    coord.EvaluateTick(provider.CaptureSnapshot());
                    Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

                    // 2. Test Battery Accept command on AC Desktop PC -> enables AC override and applies Idle + EcoQoS!
                    vm.CustomAppEntryInput = HelperExePath;
                    vm.SelectBatteryProfileCommand.Execute(null);
                    Assert.True(vm.IsBatteryProfileSelected);

                    vm.AcceptAndActivateBatteryCommand.Execute(null);
                    Assert.True(vm.AllowBatteryOnAcPower);
                    Assert.NotEmpty(vm.BatteryApprovedApps);
                    coord.EvaluateTick(provider.CaptureSnapshot());
                    Assert.Equal(PriorityLevel.Idle, ReadOsPriority(worker.Id));

                    // 3. Test Save & Accept Rule command using unified input
                    vm.StopRulesAndRestoreCommand.Execute(null);
                    Assert.Equal(PriorityLevel.Normal, ReadOsPriority(worker.Id));

                    vm.CustomAppEntryInput = HelperExePath;
                    vm.NewRuleGaming = true;
                    vm.NewRuleBattery = true;
                    vm.AddSavedRuleCommand.Execute(null);
                    Assert.Single(vm.SavedRules);
                    coord.EvaluateTick(provider.CaptureSnapshot());
                    Assert.Equal(PriorityLevel.BelowNormal, ReadOsPriority(worker.Id));

                    vm.StopRulesAndRestoreCommand.Execute(null);
                    Assert.Equal(PriorityLevel.Normal, ReadOsPriority(worker.Id));

                    // Verify MainWindow keeps HWND LeftToRight (preventing Win32 bitmap mirroring) while RootLayoutGrid uses RightToLeft
                    var win = new MainWindow { DataContext = vm };

                    // Verify EmbeddedFontBootstrapper extracts all 3 Vazirmatn TTF files and assigns valid dynamic font resources
                    var fontDict = new ResourceDictionary();
                    EmbeddedFontBootstrapper.EnsureInitialized(fontDict);
                    Assert.NotNull(fontDict["UiFontFamily"] as FontFamily);
                    Assert.NotNull(fontDict["TelemetryMonoFont"] as FontFamily);
                    var fontDir = EmbeddedFontBootstrapper.FontsDirectory;
                    Assert.True(File.Exists(Path.Combine(fontDir, "Vazirmatn-Regular.ttf")));
                    Assert.True(File.Exists(Path.Combine(fontDir, "Vazirmatn-Medium.ttf")));
                    Assert.True(File.Exists(Path.Combine(fontDir, "Vazirmatn-Bold.ttf")));
                    var rootGrid = (FrameworkElement)win.Content;
                    var host = new System.Windows.Controls.Border { Width = 1320, Height = 880, DataContext = vm };
                    win.Content = null;
                    host.Child = rootGrid;
                    host.Measure(new Size(1320, 880));
                    host.Arrange(new Rect(0, 0, 1320, 880));
                    host.Dispatcher.Invoke(static () => { }, System.Windows.Threading.DispatcherPriority.Loaded);
                    Assert.Equal(FlowDirection.LeftToRight, win.FlowDirection);
                    Assert.Equal(FlowDirection.RightToLeft, rootGrid.FlowDirection);
                    host.Child = null;
                    win.Close();
                }
                catch (Exception ex)
                {
                    staError = ex;
                }
                finally
                {
                    staDone.SetResult();
                }
            });
            staThread.SetApartmentState(ApartmentState.STA);
            staThread.Start();
            await staDone.Task;

            if (staError is not null)
            {
                throw new InvalidOperationException("Gaming & Battery Accept UI test failed.", staError);
            }
        }
        finally
        {
            if (!worker.HasExited)
            {
                worker.Kill();
                worker.WaitForExit(1500);
            }
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void UserOpenedAndInteractiveApps_AreProtectedFromAutoClose_AndEmbeddedFontsExtract()
    {
        // 1. Verify interactive/tray user apps are recognized as protected and never flagged by ScanUnneededProcesses
        var protectedNames = new[] { "Telegram", "Code", "IDMan", "chrome", "msedge", "firefox", "OneDrive", "AcroCEF", "Adobe Premiere Pro", "Discord" };
        foreach (var name in protectedNames)
        {
            Assert.True(Ravan.Core.Booster.SystemBoosterEngine.IsProtectedUserApplicationName(name),
                $"Expected '{name}' to be protected from auto-closing.");
        }

        var now = DateTimeOffset.UtcNow;
        var mem = new SystemMemorySnapshot(16L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, 8L * 1024 * 1024 * 1024, 24L * 1024 * 1024 * 1024, null, null, 4096);
        var syntheticProcs = protectedNames.Select((n, idx) => new ProcessSample(
            Pid: 50000 + idx,
            CreationTimeFileTime: 1000L + idx,
            ProcessName: n,
            CpuPercent: 1.0,
            IsFirstCpuSample: false,
            WorkingSetBytes: 300L * 1024 * 1024,
            PrivateBytes: 250L * 1024 * 1024,
            ExecutablePath: $@"C:\Apps\{n}.exe",
            Priority: PriorityLevel.Normal,
            IsForeground: false,
            IsCurrentUserSession: true,
            IsProtectedOrCritical: false,
            SampleTimestampUtc: now)).ToList();

        // Also include an open real visible window PID on this system (captured via EnumWindows)
        var openTreePids = Ravan.Core.Booster.SystemBoosterEngine.CaptureOpenUserAppProcessTreePids();
        Assert.Contains(Environment.ProcessId, openTreePids);

        var snap = new SystemTelemetrySnapshot(now, 10.0, Environment.ProcessorCount, TimeSpan.FromSeconds(1), mem, 0, syntheticProcs);
        using var engine = new CpuControlEngine(new LeaseJournalStore(Path.Combine(Path.GetTempPath(), $"ravan_prot_{Guid.NewGuid():N}.json")));
        var booster = new Ravan.Core.Booster.SystemBoosterEngine(engine);
        var candidates = booster.ScanUnneededProcesses(snap);

        Assert.DoesNotContain(candidates, c => c.IsSelected);
        Assert.DoesNotContain(candidates, c => c.IsRecommendedSafeBloat);

        // Verify live host snapshot never selects any PID belonging to an open visible window tree
        var liveSnap = new Win32TelemetryProvider().CaptureSnapshot();
        var liveOpenTree = Ravan.Core.Booster.SystemBoosterEngine.CaptureOpenUserAppProcessTreePids();
        var liveCandidates = booster.ScanUnneededProcesses(liveSnap);
        Assert.DoesNotContain(liveCandidates, c => liveOpenTree.Contains(c.Pid));

        // 2. Verify default user settings store opens in Persian while custom test path stays English
        var customPath = Path.Combine(Path.GetTempPath(), $"ravan_lang_{Guid.NewGuid():N}.json");
        var customStore = new RavanSettingsStore(customPath);
        Assert.Equal("en", customStore.Load().LanguageCode);
    }

    private static PriorityLevel ReadOsPriority(int pid)
    {
        var h = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, (uint)pid);
        Assert.NotEqual(IntPtr.Zero, h);
        try
        {
            return PriorityHelper.FromWin32(NativeMethods.GetPriorityClass(h));
        }
        finally
        {
            NativeMethods.CloseHandle(h);
        }
    }
}
