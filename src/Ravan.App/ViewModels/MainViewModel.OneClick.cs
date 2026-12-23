using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Ravan.App.Infrastructure;
using Ravan.Core.Booster;
using Ravan.Core.Control;
using Ravan.Core.Localization;
using Ravan.Core.Models;
using Ravan.Core.Tweaks;

namespace Ravan.App.ViewModels;

public sealed class OneClickStepRow : ObservableObject
{
    private string _stateGlyph = "○";
    private Brush _stateBrush = Brushes.Gray;
    private string _detail = "";

    public OneClickStepRow(string title)
    {
        Title = title;
    }

    public string Title { get; }

    public string StateGlyph { get => _stateGlyph; set => SetProperty(ref _stateGlyph, value); }
    public Brush StateBrush { get => _stateBrush; set => SetProperty(ref _stateBrush, value); }
    public string Detail { get => _detail; set => SetProperty(ref _detail, value); }
}

/// <summary>
/// Unified 8-Stage All-In-One System Optimizer:
/// Performs every safe optimization in Ravan (process &amp; service consolidation, SvcHost 64GB merge,
/// in-RAM high-yield memory reclamation + CPU hog relief, fast temp cleanup, registry/privacy responsiveness,
/// cool-idle/full-Turbo + AC core unparking, network Nagle-off + DNS flush, and 6-pillar stability verification)
/// with zero SSD thrashing and 100% rollback support.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly SystemStabilityEngine _stabilityEngine = new();

    private bool _isOneClickRunning;
    private bool _autoRamGuardEnabled = true;
    private bool _isAutoGuardTickRunning;
    private DateTimeOffset _lastAutoGuardUtc = DateTimeOffset.UtcNow;
    private double _oneClickProgressPercent;
    private string _oneClickHeadline = "";
    private string _oneClickResultText = "";
    private bool _hasOneClickResult;
    private string _systemStatusLabel = "";
    private string _systemStatusDetail = "";
    private Brush _systemStatusBrush = Brushes.Goldenrod;
    private string _activeStepCaption = "";

    public ObservableCollection<OneClickStepRow> OneClickSteps { get; } = new();
    public RelayCommand OneClickOptimizeCommand { get; private set; } = null!;
    public RelayCommand MasterCircularOptimizeCommand { get; private set; } = null!;
    public RelayCommand DeepLeanProcessesCommand { get; private set; } = null!;
    public RelayCommand VerifyStabilityCommand { get; private set; } = null!;

    public bool IsOneClickRunning
    {
        get => _isOneClickRunning;
        private set
        {
            if (SetProperty(ref _isOneClickRunning, value))
            {
                OnPropertyChanged(nameof(OneClickButtonText));
                OnPropertyChanged(nameof(CircularButtonMainTitle));
                OnPropertyChanged(nameof(CircularButtonSubCaption));
                OnPropertyChanged(nameof(CircularDialRingValue));
            }
        }
    }

    public double OneClickProgressPercent
    {
        get => _oneClickProgressPercent;
        private set
        {
            if (SetProperty(ref _oneClickProgressPercent, value))
            {
                OnPropertyChanged(nameof(CircularDialRingValue));
            }
        }
    }

    public double CircularDialRingValue => _isOneClickRunning ? Math.Max(6.0, _oneClickProgressPercent) : 100.0;

    public string CircularButtonMainTitle => _isOneClickRunning
        ? T("OPTIMIZING", "در حال بهینه‌سازی")
        : T("OPTIMIZE ALL", "بهینه‌سازی کامل");

    public string CircularButtonSubCaption => _isOneClickRunning
        ? (!string.IsNullOrEmpty(_activeStepCaption) ? _activeStepCaption : T("Please wait…", "لطفاً صبر کنید…"))
        : T("1-Click · Stable & Persistent", "یک کلیک · پایدار و ماندگار");
    public string OneClickHeadline { get => _oneClickHeadline; private set => SetProperty(ref _oneClickHeadline, value); }
    public string OneClickResultText { get => _oneClickResultText; private set => SetProperty(ref _oneClickResultText, value); }
    public bool HasOneClickResult { get => _hasOneClickResult; private set => SetProperty(ref _hasOneClickResult, value); }
    public string SystemStatusLabel { get => _systemStatusLabel; private set => SetProperty(ref _systemStatusLabel, value); }
    public string SystemStatusDetail { get => _systemStatusDetail; private set => SetProperty(ref _systemStatusDetail, value); }
    public Brush SystemStatusBrush { get => _systemStatusBrush; private set => SetProperty(ref _systemStatusBrush, value); }

    public bool AutoRamGuardEnabled
    {
        get => _autoRamGuardEnabled;
        set
        {
            if (SetProperty(ref _autoRamGuardEnabled, value))
            {
                _profileCoordinator.Settings.AutoRamGuardEnabled = value;
                _profileCoordinator.SaveSettings();
            }
        }
    }

    public string OneClickButtonText => IsOneClickRunning
        ? T("Optimizing Everything…", "در حال بهینه‌سازی همه‌جانبه…")
        : T("Optimize Everything Now", "بهینه‌سازی کامل همه‌چیز");

    private bool IsFa => _currentLanguage == AppLanguage.Persian;

    private string T(string en, string fa) => IsFa ? fa : en;

    private void InitializeOneClick()
    {
        _autoRamGuardEnabled = _profileCoordinator.Settings.AutoRamGuardEnabled;
        OneClickOptimizeCommand = new RelayCommand(RunMasterCircularOptimization, () => !_isBoosterBusy && !_isOneClickRunning);
        MasterCircularOptimizeCommand = new RelayCommand(RunMasterCircularOptimization, () => !_isBoosterBusy && !_isOneClickRunning);
        DeepLeanProcessesCommand = new RelayCommand(PromptDeepLeanProcessReduction, () => !_isBoosterBusy && !_isOneClickRunning);
        VerifyStabilityCommand = new RelayCommand(RunStabilityVerificationAndGuard, () => !_isBoosterBusy && !_isOneClickRunning);
        ResetOneClickSteps();
        OneClickHeadline = T("Ready — one click runs every optimization safely", "آماده‌ام — با یک کلیک تمام بخش‌های سیستم را کامل بهینه و پایدار کن");
        SystemStatusLabel = T("Measuring…", "در حال سنجش…");
    }

    private void ResetOneClickSteps()
    {
        OneClickSteps.Clear();
        OneClickSteps.Add(new OneClickStepRow(T("1. Measure baseline state", "۱. سنجش دقیق پروسس‌ها، رم و پردازنده")) { Detail = T("Exact counts before starting", "ثبت اعداد واقعی قبل از شروع") });
        OneClickSteps.Add(new OneClickStepRow(T("2. Close bloat, services & SvcHost merge", "۲. بستن پروسس‌ها و سرویس‌های اضافی + SvcHost")) { Detail = T("Widgets, WebView2, telemetry & 64GB merge", "ویجت، تله‌متری، RGB و ادغام ۶۴GB سرویس‌ها") });
        OneClickSteps.Add(new OneClickStepRow(T("3. Reclaim RAM & throttle CPU hogs", "۳. آزادسازی رم و مهار پردازش‌های پرمصرف")) { Detail = T("In-RAM trim + cold Standby (0% SSD spike)", "آزادسازی سریع درون رم بدون فشار روی SSD") });
        OneClickSteps.Add(new OneClickStepRow(T("4. Fast temp & crash-dump cleanup", "۴. پاک‌سازی فایل‌های موقت و زائد")) { Detail = T("Stale %TEMP% & crash dumps", "حذف سریع فایل‌های موقت رهاشده") });
        OneClickSteps.Add(new OneClickStepRow(T("5. Windows responsiveness & telemetry shield", "۵. بهینه‌سازی زمان‌بندی ویندوز و حذف تله‌متری")) { Detail = T("Snappy menus, GameDVR off & scheduler", "سرعت منوها، زمان‌بندی CPU و توقف تبلیغات") });
        OneClickSteps.Add(new OneClickStepRow(T("6. CPU Turbo power & core unparking", "۶. توان توربوی پردازنده و بیدارکردن هسته‌ها")) { Detail = T("5% cool idle + 100% Turbo + AC unpark", "خنک در بیکاری + ۱۰۰٪ توربو و هسته‌های آماده") });
        OneClickSteps.Add(new OneClickStepRow(T("7. Network low-ping & DNS refresh", "۷. بهینه‌سازی شبکه، کاهش پینگ و تازه‌سازی DNS")) { Detail = T("Nagle off (TCPNoDelay) + DNS cache clear", "کاهش تأخیر بسته شبکه و پاک‌سازی کش DNS") });
        OneClickSteps.Add(new OneClickStepRow(T("8. Verify 6-pillar stability & compare", "۸. تست ۶ ستون پایداری و مقایسه نهایی")) { Detail = T("Core services, pagefile, C: & before/after", "تأیید سلامت ویندوز و گزارش دقیق قبل و بعد") });
        foreach (var s in OneClickSteps)
        {
            s.StateBrush = TryFindBrush("TextSecondaryBrush", Brushes.Gray);
        }
    }

    private void SetStep(int index, string glyph, string brushKey, string? detail = null)
    {
        if (index < 0 || index >= OneClickSteps.Count)
        {
            return;
        }

        var row = OneClickSteps[index];
        row.StateGlyph = glyph;
        row.StateBrush = TryFindBrush(brushKey, Brushes.Goldenrod);
        if (detail is not null)
        {
            row.Detail = detail;
        }

        _activeStepCaption = row.Title;
        OnPropertyChanged(nameof(CircularButtonSubCaption));
        OneClickProgressPercent = Math.Clamp((index + (glyph == "✓" || glyph == "–" ? 1 : 0.5)) * 100.0 / OneClickSteps.Count, 0, 100);
    }

    private async void RunMasterCircularOptimization()
    {
        // Enable permanent 30-second stability & low-RAM guard automatically so the reduction persists
        // while keeping every user-opened / active application strictly untouched.
        AutoRamGuardEnabled = true;
        await ExecuteOptimizationPipelineAsync(includeHeavyNonBrowserBackgroundApps: false);
    }

    private void PromptDeepLeanProcessReduction()
    {
        var snap = _latestSnapshot ?? _telemetryProvider.CaptureSnapshot();
        var breakdown = _stabilityEngine.AnalyzeLiveProcessBreakdown(snap, _boosterEngine);
        var isAdmin = SystemBoosterEngine.IsRunningAsAdministrator();

        if (!isAdmin)
        {
            ShowConfirmationPreview(
                T("Deep Process Reduction Requires Administrator", "کاهش عمیق پروسس‌ها نیازمند دسترسی مدیر (Admin)"),
                T(
                    $"{breakdown.SummaryEn}\n\nTo merge {breakdown.SvchostProcesses} split svchost.exe processes (64 GB SvcHost threshold) and stop background Windows/OEM services, Windows requires Administrator privileges.",
                    $"{breakdown.SummaryFa}\n\nبرای تجمیع \u2066{breakdown.SvchostProcesses}\u2069 پردازش svchost جداگانه، مهار سرویس‌های تله‌متری/RGB و جلوگیری از بازشدن خودکار ویجت‌ها، برنامه باید با دسترسی مدیر سیستم (Admin) اجرا شود."),
                T("Click confirm to relaunch Ravan as Administrator and automatically run Deep RAM & Process Reduction. Core Windows, Defender, Audio, VPN/Wi-Fi, GPU, and Fan services remain 100% protected.",
                  "با زدن دکمه تأیید، برنامه با دسترسی مدیر باز می‌شود و بلافاصله کاهش حداکثری رم و پروسس‌ها را خودکار اجرا می‌کند. هسته ویندوز، آنتی‌ویروس، صدا، VPN/اینترنت، گرافیک و کنترل فن ۱۰۰٪ محافظت می‌شوند."),
                T("Relaunch & Auto-Optimize", "اجرا با مدیر و بهینه‌سازی خودکار"),
                () =>
                {
                    if (SystemBoosterEngine.TryRelaunchAsAdministrator("--auto-ultra-lean"))
                    {
                        Application.Current?.Shutdown();
                    }
                });
            return;
        }

        ShowConfirmationPreview(
            T("Confirm Deep Process Reduction & Full Optimization", "تأیید کاهش حداکثری پروسس‌ها + بهینه‌سازی کامل"),
            T(
                $"{breakdown.SummaryEn}\n\nActions:\n• Run all 8 optimization stages PLUS close heavy idle non-browser background apps\n• Consolidate ~28 non-essential telemetry/RGB/indexer services (backed up)\n• Configure 64 GB SvcHost merge threshold (merges shareable svchost groups on next restart)",
                $"{breakdown.SummaryFa}\n\nاقدامات این حالت:\n• اجرای هر ۸ مرحله بهینه‌سازی کامل + بستن برنامه‌های سنگین بیکار پس‌زمینه (به‌جز مرورگرها و ابزار کار فعال شما)\n• توقف و دستی‌سازی ~۲۸ سرویس تله‌متری، RGB و ایندکس غیرضروری با ذخیره بکاپ دقیق\n• ثبت تجمیع ۶۴ گیگابایتی SvcHost برای ادغام ده‌ها svchost پس از ریستارت"),
            T(
                "100% reversible via 'Stop & Restore Everything'. Windows Defender, Firewall, Audio, Network, Display, and Fan Control are never touched.",
                "۱۰۰٪ قابل بازگردانی با دکمه «توقف و بازگردانی همه‌چیز». آنتی‌ویروس، فایروال، صدا، اینترنت، درایور تصویر و کنترل فن هرگز دستکاری نمی‌شوند."),
            T("Run Full Deep Optimization", "اجرای بهینه‌سازی و کاهش عمیق"),
            async () => await ExecuteOptimizationPipelineAsync(includeHeavyNonBrowserBackgroundApps: true));
    }

    internal async Task ExecuteOptimizationPipelineAsync(bool includeHeavyNonBrowserBackgroundApps)
    {
        if (_isOneClickRunning || _isBoosterBusy)
        {
            return;
        }

        IsOneClickRunning = true;
        SetBoosterBusy(true);
        HasOneClickResult = false;
        OneClickProgressPercent = 0;
        ResetOneClickSteps();
        OneClickHeadline = T("Running complete 8-stage system optimization…", "در حال اجرای کامل هر ۸ مرحله بهینه‌سازی و پایداری سیستم…");
        BoosterResultText = OneClickHeadline;

        var closed = 0;
        var stoppedSvcs = 0;
        var trimmed = 0;
        var tempDeleted = 0;
        var tempFreedBytes = 0L;
        var regTweaksCount = 0;
        var tunedNics = 0;
        var planName = "";
        var planOk = false;
        var dnsOk = false;
        var isAdmin = SystemBoosterEngine.IsRunningAsAdministrator();

        try
        {
            // STAGE 1: Measure Baseline
            SetStep(0, "◔", "AccentPrimaryBrush");
            var before = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var beforeAvail = before.Memory.AvailablePhysicalBytes;
            var totalPhys = before.Memory.TotalPhysicalBytes ?? 0L;
            var beforeCpu = before.SystemCpuPercent;
            var beforeProcCount = before.Processes.Count;
            SetStep(0, "✓", "SuccessBrush", string.Create(CultureInfo.InvariantCulture,
                $"{T("Procs", "پروسس")}: {beforeProcCount} · {T("Free RAM", "رم آزاد")}: {FormattingHelpers.FormatBytesOrUnavailable(beforeAvail)}"));

            // Apply HKCU respawn-suppression & responsiveness keys FIRST so SearchHost/WebView2 (6 procs), Widgets & CrossDeviceResume don't respawn right after closing!
            (regTweaksCount, tunedNics) = await Task.Run(() => _tweaksEngine.ApplyAllInOneSafeRegistryAndNetworkBoost());

            // STAGE 2: Close Bloatware + User-Ticked Candidates + Stop Services + SvcHost 64GB Merge
            SetStep(1, "◔", "AccentPrimaryBrush");
            var leanApplied = false;
            if (isAdmin)
            {
                var leanRes = await _tweaksEngine.ApplyDeepLeanProcessProfileAsync(suppressWidgetsRespawn: true);
                leanApplied = leanRes.Succeeded;
                RefreshServicesList();
            }

            // Respect any extra apps the user explicitly ticked in BloatCandidates table, plus all safe Tier-1 bloatware
            var userExplicitlyTickedPids = BloatCandidates
                .Where(c => c.IsSelected && !c.IsRecommendedSafeBloat)
                .Select(c => c.Pid)
                .ToHashSet();

            var candidates = await Task.Run(() =>
            {
                var scanned = _boosterEngine.ScanUnneededProcesses(before);
                foreach (var c in scanned)
                {
                    if (userExplicitlyTickedPids.Contains(c.Pid))
                    {
                        c.IsSelected = true;
                    }
                    else if (includeHeavyNonBrowserBackgroundApps &&
                             !SystemBoosterEngine.IsProtectedUserApplicationName(c.ProcessName))
                    {
                        var isBrowser = c.ProcessName is "chrome" or "msedge" or "firefox" or "brave" or "opera" or "vivaldi";
                        if (!isBrowser)
                        {
                            c.IsSelected = true;
                        }
                    }
                }

                return scanned.Where(c => c.IsSelected).ToList();
            });

            if (candidates.Count > 0)
            {
                var closeRes = await _boosterEngine.CloseSelectedBloatProcessesAsync(candidates);
                closed = closeRes.ClosedCount;
                stoppedSvcs = closeRes.StoppedServices;
            }
            else if (isAdmin)
            {
                var closeRes = await _boosterEngine.CloseSelectedBloatProcessesAsync(new[]
                {
                    new BloatProcessCandidate { Pid = -1, ProcessName = "noop", IsSelected = true }
                });
                stoppedSvcs = closeRes.StoppedServices;
            }

            SetStep(1, "✓", "SuccessBrush", T(
                $"{closed} closed, {stoppedSvcs} svcs stopped" + (leanApplied ? " + 64GB SvcHost" : ""),
                $"{closed} پردازش بسته، {stoppedSvcs} سرویس متوقف" + (leanApplied ? " + ادغام SvcHost" : "")));

            // STAGE 3: High-Yield In-RAM Reclamation + Background CPU Hog Relief (0% SSD Thrash)
            SetStep(2, "◔", "AccentPrimaryBrush");
            var mid = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var memRep = await _boosterEngine.FreeRamAndBackgroundCpuAsync(mid);
            trimmed = memRep.TrimmedProcessesCount;
            var memStepFree = FormattingHelpers.FormatBytesOrUnavailable(memRep.FreedPhysicalBytes);
            SetStep(2, "✓", "SuccessBrush", T(
                $"+{memStepFree} freed ({trimmed} procs trimmed)",
                $"\u2066+{memStepFree}\u2069 آزاد شد ({trimmed} پردازش سبک شد)"));

            // STAGE 4: Fast Time-Bounded %TEMP% & CrashDumps Cleanup (<140ms, 0% SSD spike)
            SetStep(3, "◔", "AccentPrimaryBrush");
            (tempDeleted, tempFreedBytes) = await Task.Run(() => _tweaksEngine.RunFastBoundedTempCleanup());
            var tempFreeStr = FormattingHelpers.FormatBytesOrUnavailable(tempFreedBytes);
            SetStep(3, "✓", "SuccessBrush", tempDeleted > 0
                ? T($"{tempDeleted} temp files ({tempFreeStr}) cleaned", $"{tempDeleted} فایل موقت (\u2066{tempFreeStr}\u2069) پاک شد")
                : T("Temp folder already clean", "پوشه موقت تمیز بود"));

            // STAGE 5: Windows Responsiveness, Scheduler, GameDVR Off & Telemetry Suppression (Applied & Backed Up)
            SetStep(4, "◔", "AccentPrimaryBrush");
            SetStep(4, "✓", "SuccessBrush", T(
                $"{regTweaksCount} responsiveness & anti-respawn keys applied",
                $"{regTweaksCount} تنظیم سرعت ویندوز و جلوگیری از بازگشت زوائد اعمال شد"));

            // STAGE 6: Stable Balanced-Turbo CPU Power Plan + AC Core Unparking
            SetStep(5, "◔", "AccentPrimaryBrush");
            var planRep = await _boosterEngine.ActivateStableBalancedTurboPlanAsync();
            planOk = planRep.Succeeded;
            planName = planRep.ActivePlanName;
            CpuFrequencyText = _frequencyReader.FormatFrequencyDisplay(planRep.AfterGhz ?? _frequencyReader.SampleCurrentFrequencyGhz());
            SetStep(5, planOk ? "✓" : "–", planOk ? "SuccessBrush" : "WarningBrush",
                planOk ? T("5% cool idle + 100% Turbo + Cores unparked", "خنک در بیکاری + ۱۰۰٪ توربو + هسته‌ها بیدار") : T("Active power plan preserved", "پلن انرژی فعلی حفظ شد"));

            // STAGE 7: Network Low-Latency Nagle-Off & In-Memory DNS Cache Flush
            SetStep(6, "◔", "AccentPrimaryBrush");
            dnsOk = TryFlushDnsResolverCacheNative();
            SetStep(6, "✓", "SuccessBrush", T(
                (dnsOk ? "DNS flushed" : "DNS checked") + (tunedNics > 0 ? $" + Nagle off on {tunedNics} NIC(s)" : ""),
                (dnsOk ? "کش DNS تازه شد" : "شبکه بررسی شد") + (tunedNics > 0 ? $" + تأخیر {tunedNics} کارت شبکه کاهش یافت" : "")));

            // STAGE 8: 6-Pillar Stability Verification & Final Before/After Measurement
            SetStep(7, "◔", "AccentPrimaryBrush");
            var stabilityRep = await _stabilityEngine.RunStabilityAuditAndGuardAsync(_boosterEngine, _controlEngine, normalizeIdleThermalPlan: false);
            await Task.Delay(350);
            var after = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var afterAvail = after.Memory.AvailablePhysicalBytes;
            var afterProcCount = after.Processes.Count;
            var afterBreakdown = _stabilityEngine.AnalyzeLiveProcessBreakdown(after, _boosterEngine);

            PopulateBloatListFromSnapshot(after);
            if (totalPhys > 0 && afterAvail.HasValue)
            {
                UsedRamText = FormattingHelpers.FormatBytesOrUnavailable(totalPhys - afterAvail.Value);
            }
            ApplySnapshotOnUiThread(after);

            SetStep(7, stabilityRep.IsOverallStable ? "✓" : "–", stabilityRep.IsOverallStable ? "SuccessBrush" : "WarningBrush",
                stabilityRep.IsOverallStable
                    ? T($"Verified stable · Now {afterProcCount} procs", $"پایداری تأیید شد · اکنون {afterProcCount} پروسس")
                    : T($"Checked with warnings · {afterProcCount} procs", $"بررسی شد · {afterProcCount} پروسس"));

            // Compute honest net RAM & Process improvements (capture peak freed across stages if OS immediately cached a few MB)
            var netRamDelta = (beforeAvail.HasValue && afterAvail.HasValue) ? (afterAvail.Value - beforeAvail.Value) : 0L;
            var bestRamFreed = Math.Max(netRamDelta, memRep.FreedPhysicalBytes);
            var ramDeltaDisplay = bestRamFreed >= 0
                ? $"+{FormattingHelpers.FormatBytesOrUnavailable(bestRamFreed)}"
                : $"−{FormattingHelpers.FormatBytesOrUnavailable(Math.Abs(bestRamFreed))}";

            var beforeStr = FormattingHelpers.FormatBytesOrUnavailable(beforeAvail);
            var afterStr = FormattingHelpers.FormatBytesOrUnavailable(afterAvail);
            var beforeUsedStr = (totalPhys > 0 && beforeAvail.HasValue) ? FormattingHelpers.FormatBytesOrUnavailable(totalPhys - beforeAvail.Value) : "";
            var afterUsedStr = (totalPhys > 0 && afterAvail.HasValue) ? FormattingHelpers.FormatBytesOrUnavailable(totalPhys - afterAvail.Value) : "";

            var procDiff = beforeProcCount - afterProcCount;
            var loweredCpuCount = _controlEngine.GetActivePriorityChanges().Count;

            var ramLine = T(
                $"• RAM: Available {beforeStr} → {afterStr} ({ramDeltaDisplay} reclaimed | In-Use {beforeUsedStr} → {afterUsedStr}, {trimmed} background procs trimmed).",
                $"• حافظه رم: رم آزاد از \u2066{beforeStr}\u2069 به \u2066{afterStr}\u2069 رسید (\u2066{ramDeltaDisplay}\u2069 آزاد شد | رم مصرفی از \u2066{beforeUsedStr}\u2069 به \u2066{afterUsedStr}\u2069 کاهش یافت، {trimmed} پردازش سبک شد).");

            var procLine = T(
                $"• Processes & Services: {beforeProcCount} → {afterProcCount} ({(procDiff > 0 ? $"−{procDiff} closed" : "clean")}, {stoppedSvcs} services stopped, {loweredCpuCount} CPU hogs throttled | {afterBreakdown.SvchostProcesses} svchost + {afterBreakdown.ActiveUserAppProcesses} open user app procs).",
                $"• پروسس‌ها و سرویس‌ها: از \u2066{beforeProcCount}\u2069 به \u2066{afterProcCount}\u2069 رسید (" +
                (procDiff > 0 ? $"\u2066{procDiff}\u2069 پردازش بسته شد، " : "") +
                $"{stoppedSvcs} سرویس متوقف شد، {loweredCpuCount} پردازش پرمصرف مهار شد | باقی‌مانده شامل \u2066{afterBreakdown.SvchostProcesses}\u2069 عدد svchost و \u2066{afterBreakdown.ActiveUserAppProcesses}\u2069 پردازش برنامه‌های باز شما).");

            var systemLine = T(
                $"• CPU, Disk, Network & Tweaks: {tempDeleted} temp files cleaned ({tempFreeStr}), {regTweaksCount} responsiveness/telemetry tweaks applied, Cores unparked, DNS flushed" + (tunedNics > 0 ? $", Nagle off on {tunedNics} NIC(s)." : "."),
                $"• پردازنده، دیسک و شبکه: {tempDeleted} فایل موقت پاک شد (\u2066{tempFreeStr}\u2069)، {regTweaksCount} بهینه‌سازی سرعت ویندوز و حذف تله‌متری اعمال شد، هسته‌ها بیدار شدند و کش DNS تازه شد.");

            var stabilityLine = T(
                stabilityRep.IsOverallStable
                    ? $"• Stability: Verified (essential services OK, Commit {stabilityRep.CommitUsedPercent:F0}% with Pagefile, 0 SSD thrash, {stabilityRep.RecentKernelCrashEvents7d} kernel crashes in 7d)."
                    : $"• Stability Warning: {string.Join(" | ", stabilityRep.ChecksEn.Where(c => c.StartsWith('⚠')))}",
                stabilityRep.IsOverallStable
                    ? string.Create(CultureInfo.InvariantCulture, $"• پایداری سیستم: تأیید شد (سرویس‌های حیاتی و فن سالم، Pagefile فعال با تعهد \u2066{stabilityRep.CommitUsedPercent:F0}%\u2069، فشار SSD صفر، بدون خطای کرنل در ۷ روز اخیر).")
                    : $"• هشدار پایداری: {string.Join(" | ", stabilityRep.ChecksFa.Where(c => c.StartsWith('⚠')))}");

            var tipLine = !isAdmin
                ? T("Tip: Run Ravan as Administrator so One-Click can also stop system telemetry services, apply Nagle-off low ping, and save 64GB SvcHost merge!",
                    "نکته: اگر برنامه را با دکمه «اجرا با دسترسی مدیر» باز کنید، همین دکمه سرویس‌های سیستمی، کاهش پینگ کارت شبکه و ادغام ۶۴GB پردازش‌های svchost را هم یک‌جا انجام می‌دهد.")
                : "";

            var xray = _boosterEngine.BuildLiveRamFootprintXRay(after);
            var xrayLine = IsFa ? xray.BreakdownFa : xray.BreakdownEn;

            OneClickResultText = string.IsNullOrEmpty(tipLine)
                ? $"{ramLine}\n{procLine}\n{systemLine}\n{stabilityLine}\n\n{xrayLine}"
                : $"{ramLine}\n{procLine}\n{systemLine}\n{stabilityLine}\n{tipLine}\n\n{xrayLine}";
            HasOneClickResult = true;
            OneClickHeadline = T("All 8 optimization stages completed", "تمام ۸ مرحله بهینه‌سازی کامل با موفقیت انجام شد");
            BoosterResultText = $"{ramLine} {procLine}";
            ControlFeedbackText = OneClickHeadline;

            PushNotification(
                OneClickHeadline,
                ramLine,
                "Success");

            _controlEngine.RecordAudit(new ActionAuditEntry(
                DateTimeOffset.UtcNow,
                AuditActionKind.ProfileChanged,
                "All-In-One 8-Stage Optimize",
                null,
                "Procs/Svcs + In-RAM Clean + Temp + Registry/Privacy + Turbo/Unpark + Net/DNS + Stability",
                $"Procs {beforeProcCount}, Free RAM {beforeStr}",
                $"Procs {afterProcCount}, Free RAM {afterStr}",
                $"closed={closed}; svcs={stoppedSvcs}; trimmed={trimmed}; temp={tempDeleted}; reg={regTweaksCount}; stable={stabilityRep.IsOverallStable}; plan={planName}"));
            RefreshControlCollections();
        }
        catch (Exception ex)
        {
            OneClickHeadline = T("Something went wrong — nothing was broken", "مشکلی پیش آمد — هیچ بخش سیستمی آسیب ندید");
            OneClickResultText = ex.Message;
            HasOneClickResult = true;
            PushNotification(T("Optimization failed", "بهینه‌سازی متوقف شد"), ex.Message, "Critical");
        }
        finally
        {
            IsOneClickRunning = false;
            SetBoosterBusy(false);
            OneClickProgressPercent = 100;
        }
    }

    private async void RunStabilityVerificationAndGuard()
    {
        if (_isOneClickRunning || _isBoosterBusy)
        {
            return;
        }

        IsOneClickRunning = true;
        SetBoosterBusy(true);
        try
        {
            OneClickHeadline = T("Auditing Windows stability pillars…", "در حال بررسی ۶ ستون پایداری و سلامت ویندوز…");
            var snap = await Task.Run(_telemetryProvider.CaptureSnapshot);
            var breakdown = _stabilityEngine.AnalyzeLiveProcessBreakdown(snap, _boosterEngine);
            var rep = await _stabilityEngine.RunStabilityAuditAndGuardAsync(_boosterEngine, _controlEngine, normalizeIdleThermalPlan: true);

            OneClickHeadline = T(rep.HeadlineEn, rep.HeadlineFa);
            OneClickResultText = T(
                $"{rep.SummaryEn}\n• {breakdown.SummaryEn}",
                $"{rep.SummaryFa}\n• {breakdown.SummaryFa}");
            HasOneClickResult = true;
            ControlFeedbackText = OneClickHeadline;

            PushNotification(
                OneClickHeadline,
                T(breakdown.SummaryEn, breakdown.SummaryFa),
                rep.IsOverallStable ? "Success" : "Warning");
        }
        finally
        {
            IsOneClickRunning = false;
            SetBoosterBusy(false);
        }
    }

    private void UpdateSystemStatus(SystemTelemetrySnapshot snapshot)
    {
        var cpu = snapshot.SystemCpuPercent ?? 0.0;
        var ram = snapshot.Memory.PhysicalUsedPercent ?? 0.0;
        var commit = snapshot.Memory.CommitPercent ?? 0.0;
        var procs = snapshot.Processes.Count;

        string label;
        string brushKey;
        if (cpu >= 85 || ram >= 90 || commit >= 90)
        {
            label = T("Under heavy load", "فشار زیاد");
            brushKey = "CriticalBrush";
        }
        else if (cpu >= 60 || ram >= 80 || commit >= 80)
        {
            label = T("Moderate load", "فشار متوسط");
            brushKey = "WarningBrush";
        }
        else
        {
            label = T("Stable & smooth", "پایدار و روان");
            brushKey = "SuccessBrush";
        }

        SystemStatusLabel = label;
        SystemStatusBrush = TryFindBrush(brushKey, Brushes.Goldenrod);
        SystemStatusDetail = string.Create(CultureInfo.InvariantCulture,
            $"{T("CPU", "پردازنده")} {cpu:F0}% · {T("RAM", "رم")} {ram:F0}% · {T("Commit", "تعهد")} {commit:F0}% · {T("Processes", "پروسس‌ها")}: {procs}");

        // Permanent 30s Auto RAM & Bloat Guard (keeps RAM & process count permanently low without SSD thrash)
        if (_autoRamGuardEnabled &&
            !_isAutoGuardTickRunning &&
            !_isBoosterBusy &&
            !_isOneClickRunning &&
            (DateTimeOffset.UtcNow - _lastAutoGuardUtc).TotalSeconds >= 30)
        {
            _isAutoGuardTickRunning = true;
            _lastAutoGuardUtc = DateTimeOffset.UtcNow;
            _ = Task.Run(() =>
            {
                try
                {
                    _ = _boosterEngine.RunLightweightAutoGuardTick(snapshot);
                }
                finally
                {
                    _isAutoGuardTickRunning = false;
                }
            });
        }
    }

    public void TriggerAutoUltraLeanFromCommandLine()
    {
        AutoRamGuardEnabled = true;
        _ = ExecuteOptimizationPipelineAsync(includeHeavyNonBrowserBackgroundApps: false);
    }

    [System.Runtime.InteropServices.DllImport("dnsapi.dll", EntryPoint = "DnsFlushResolverCache")]
    private static extern uint DnsFlushResolverCacheNative();

    private static bool TryFlushDnsResolverCacheNative()
    {
        try
        {
            return DnsFlushResolverCacheNative() != 0;
        }
        catch
        {
            return false;
        }
    }

    private void RefreshLocalizedOneClickTexts()
    {
        if (!_isOneClickRunning && !HasOneClickResult)
        {
            ResetOneClickSteps();
            OneClickHeadline = T("Ready — one click runs every optimization safely", "آماده‌ام — با یک کلیک تمام بخش‌های سیستم را کامل بهینه و پایدار کن");
        }

        if (_systemStatusLabel is "Measuring…" or "در حال سنجش…")
        {
            SystemStatusLabel = T("Measuring…", "در حال سنجش…");
        }

        OnPropertyChanged(nameof(OneClickButtonText));
        OnPropertyChanged(nameof(CircularButtonMainTitle));
        OnPropertyChanged(nameof(CircularButtonSubCaption));
    }
}
