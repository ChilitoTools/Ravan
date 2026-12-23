using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Ravan.Core.Booster;
using Ravan.Core.Interop;

namespace Ravan.Core.Tweaks;

public sealed record TimerResolutionInfo(
    double MinimumMs,
    double MaximumMs,
    double CurrentMs,
    bool IsLockedByRavan);

public sealed record VbsHvciStatusInfo(
    bool HvciEnabled,
    bool VbsEnabled,
    string SummaryFa,
    string SummaryEn);

public sealed record CpuTopologyInfo(
    int LogicalCores,
    int PhysicalCores,
    bool HasHeterogeneousCores,
    long AllCoresMask,
    long PerformanceCoresMask,
    string SummaryFa,
    string SummaryEn);

public sealed record PrivacyOptions(
    bool DisableCopilotAndRecall = true,
    bool DisableBingStartAndSuggestions = true,
    bool DisableAdvertisingAndActivity = true,
    bool DisableFeedbackAndWer = true);

/// <summary>
/// Integrates proven, reversible optimizations from leading open-source and community utilities:
/// - O&amp;O ShutUp10++ / Chris Titus WinUtil / Sophia (Privacy, Copilot/Recall, Telemetry &amp; Bloat policies)
/// - Process Lasso / ParkControl (Live Timer Resolution, AC Core Unparking, P-Core Affinity &amp; High I/O Priority)
/// - ISLC / Memory Compression Advisor (Auto Standby threshold purge + MMAgent compression control)
/// - Blur Busters / TCP Optimizer / r/OptimizedGaming (VBS/HVCI tradeoff inspector + RSC/ECN/RSS stack tuner)
/// - Wintoys (Quick System Health Check &amp; Windows Repair Toolbox)
/// </summary>
public sealed class CommunityOptimizerEngine
{
    private const uint PROCESS_IO_PRIORITY = 33;
    private const int IO_PRIORITY_HIGH = 3; // High I/O priority (only when Admin; Normal = 2)
    private const int IO_PRIORITY_NORMAL = 2;

    private readonly TweakBackupStore _backups;
    private bool _timerLockedByRavan;
    private uint _lockedPeriod100Ns;

    public CommunityOptimizerEngine(TweakBackupStore backups)
    {
        _backups = backups;
    }

    public bool IsTimerLockedByRavan => _timerLockedByRavan;

    // ==================== 1. LIVE TIMER RESOLUTION (ntdll.dll) ====================

    public TimerResolutionInfo ReadTimerResolution()
    {
        try
        {
            var status = NativeTweakMethods.NtQueryTimerResolution(
                out var maxPeriod100Ns,
                out var minPeriod100Ns,
                out var curPeriod100Ns);
            if (status == 0)
            {
                // Note: NtQueryTimerResolution returns coarsest as MinimumResolution (first out)
                // and finest as MaximumResolution (second out) in NT terminology.
                return new TimerResolutionInfo(
                    MinimumMs: Math.Round(maxPeriod100Ns / 10_000.0, 3),
                    MaximumMs: Math.Round(minPeriod100Ns / 10_000.0, 3),
                    CurrentMs: Math.Round(curPeriod100Ns / 10_000.0, 3),
                    IsLockedByRavan: _timerLockedByRavan);
            }
        }
        catch
        {
        }

        return new TimerResolutionInfo(15.625, 0.500, 15.625, _timerLockedByRavan);
    }

    public TweakActionResult LockTimerResolution(double targetMs = 0.5)
    {
        var requested100Ns = (uint)Math.Clamp((int)Math.Round(targetMs * 10_000.0), 5_000, 156_250);
        var status = NativeTweakMethods.NtSetTimerResolution(requested100Ns, setResolution: true, out var actual100Ns);
        if (status != 0)
        {
            return new TweakActionResult(false, TweakResultKind.Failed,
                $"تغییر Timer Resolution ناموفق بود (NTSTATUS: 0x{status:X8}).",
                $"NtSetTimerResolution failed (NTSTATUS: 0x{status:X8}).");
        }

        _timerLockedByRavan = true;
        _lockedPeriod100Ns = actual100Ns;
        var actualMs = actual100Ns / 10_000.0;
        return new TweakActionResult(true, TweakResultKind.Succeeded,
            $"دقت تایمر سیستم در نشست روان روی {actualMs:F3} ms قفل شد (کاهش نوسان فریم‌تایم و تاخیر ورودی). با توقف قوانین یا بستن برنامه خودکار آزاد می‌شود.",
            $"System timer resolution locked at {actualMs:F3} ms for this session. Automatically released on exit or Stop & Restore.");
    }

    public TweakActionResult ReleaseTimerResolution()
    {
        if (!_timerLockedByRavan)
        {
            var cur = ReadTimerResolution();
            return new TweakActionResult(true, TweakResultKind.Succeeded,
                $"تایمر سیستم هم‌اکنون آزاد است (مقدار فعلی ویندوز: {cur.CurrentMs:F3} ms).",
                $"Timer resolution is not locked by Ravan (current OS resolution: {cur.CurrentMs:F3} ms).");
        }

        _ = NativeTweakMethods.NtSetTimerResolution(_lockedPeriod100Ns, setResolution: false, out _);
        _timerLockedByRavan = false;
        _lockedPeriod100Ns = 0;
        var after = ReadTimerResolution();
        return new TweakActionResult(true, TweakResultKind.Succeeded,
            $"قفل تایمر آزاد شد (مقدار فعلی سیستم: {after.CurrentMs:F3} ms).",
            $"Released custom timer resolution lock (current OS value: {after.CurrentMs:F3} ms).");
    }

    // ==================== 2. CPU TOPOLOGY, UNPARK CORES & P-CORE AFFINITY ====================

    public CpuTopologyInfo ReadCpuTopologySummary()
    {
        var logical = Environment.ProcessorCount;
        var coreMasks = new List<(ulong Mask, byte EfficiencyClass)>();

        try
        {
            uint len = 0;
            _ = NativeTweakMethods.GetLogicalProcessorInformationEx(
                NativeTweakMethods.LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore,
                IntPtr.Zero,
                ref len);

            if (len > 0)
            {
                var buf = Marshal.AllocHGlobal((int)len);
                try
                {
                    if (NativeTweakMethods.GetLogicalProcessorInformationEx(
                        NativeTweakMethods.LOGICAL_PROCESSOR_RELATIONSHIP.RelationProcessorCore,
                        buf,
                        ref len))
                    {
                        var offset = 0;
                        while (offset + 8 <= len)
                        {
                            var rel = Marshal.ReadInt32(buf, offset);
                            var size = Marshal.ReadInt32(buf, offset + 4);
                            if (size <= 0 || offset + size > len)
                            {
                                break;
                            }

                            if (rel == 0) // RelationProcessorCore
                            {
                                // Windows SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX:
                                // offset+8: Flags (1 byte), EfficiencyClass (1 byte), Reserved (20 bytes), GroupCount (2 bytes), GroupMask[0].Mask (ulong at +32)
                                var eff = Marshal.ReadByte(buf, offset + 9);
                                var maskPtr = Marshal.ReadIntPtr(buf, offset + 32);
                                coreMasks.Add(((ulong)maskPtr.ToInt64(), eff));
                            }

                            offset += size;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch
        {
        }

        var physical = coreMasks.Count > 0 ? coreMasks.Count : Math.Max(1, logical / 2);
        var maxEff = coreMasks.Count > 0 ? coreMasks.Max(c => c.EfficiencyClass) : (byte)0;
        var minEff = coreMasks.Count > 0 ? coreMasks.Min(c => c.EfficiencyClass) : (byte)0;
        var isHybrid = maxEff > minEff;

        ulong allMask = logical >= 64 ? ulong.MaxValue : (1UL << logical) - 1;
        ulong pMask = allMask;
        if (isHybrid)
        {
            pMask = 0;
            foreach (var c in coreMasks.Where(c => c.EfficiencyClass == maxEff))
            {
                pMask |= c.Mask;
            }
            if (pMask == 0)
            {
                pMask = allMask;
            }
        }

        var summaryFa = isHybrid
            ? $"پردازنده هیبریدی: {physical} هسته فیزیکی ({logical} ترد) — پشتیبانی از جداسازی P-Core برای بازی"
            : $"پردازنده یکپارچه: {physical} هسته فیزیکی / {logical} ترد منطقی";
        var summaryEn = isHybrid
            ? $"Hybrid CPU: {physical} physical cores ({logical} threads) — P-Core game pinning ready"
            : $"Uniform CPU: {physical} physical cores / {logical} logical threads";

        return new CpuTopologyInfo(logical, physical, isHybrid, unchecked((long)allMask), unchecked((long)pMask), summaryFa, summaryEn);
    }

    public async Task<TweakActionResult> UnparkCpuCoresAndDisableThrottlingOnAcAsync()
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return new TweakActionResult(false, TweakResultKind.RequiresAdmin,
                "لغو Core Parking روی پاور پلن نیازمند اجرای مدیر (Administrator) است.",
                "Unparking CPU cores via powercfg requires Administrator privileges.");
        }

        // Disable Core Parking (min cores = 100%) & enable Processor Performance Boost on AC power only
        await RunCommandSilentAsync("powercfg", "/setacvalueindex scheme_current sub_processor CPMINCORES 100");
        await RunCommandSilentAsync("powercfg", "/setacvalueindex scheme_current sub_processor PERFBOOSTMODE 2");
        await RunCommandSilentAsync("powercfg", "/setactive scheme_current");

        // Disable Windows Power Throttling globally via PowerThrottling registry key
        _backups.BackupAndSetRegistryValue(
            "cpu_perf.power_throttling",
            RegistryHiveKind.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\Power\PowerThrottling",
            "PowerThrottlingOff",
            1,
            RegistryValueKind.DWord,
            out _);

        return new TweakActionResult(true, TweakResultKind.Succeeded,
            "تمام هسته‌های CPU در حالت اتصال به برق (AC) آنپارک شدند (CPMINCORES=100%، Boost=Aggressive، PowerThrottlingOff=1)؛ حالت باتری لپ‌تاپ دست‌نخورده باقی ماند.",
            "All CPU cores unparked on AC power (CPMINCORES=100%, Boost=Aggressive, PowerThrottlingOff=1); laptop DC battery curve preserved.");
    }

    public async Task<TweakActionResult> RestoreCoreParkingAndThrottlingAsync()
    {
        _ = _backups.RestoreTweaksByKeyPrefix("cpu_perf.", out _);
        if (SystemBoosterEngine.IsRunningAsAdministrator())
        {
            await RunCommandSilentAsync("powercfg", "/setacvalueindex scheme_current sub_processor CPMINCORES 5");
            await RunCommandSilentAsync("powercfg", "/setactive scheme_current");
        }

        return new TweakActionResult(true, TweakResultKind.Succeeded,
            "تنظیمات Core Parking و Power Throttling به حالت پیش‌فرض ویندوز بازگردانده شد.",
            "Core Parking and Power Throttling restored to Windows defaults.");
    }

    public TweakActionResult AssignProcessPerformanceTuning(int pid, string processName, bool pinToPerformanceCoresOnly, bool setHighIoPriority)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            var topo = ReadCpuTopologySummary();

            if (pinToPerformanceCoresOnly)
            {
                var targetMask = new IntPtr(topo.PerformanceCoresMask);
                proc.ProcessorAffinity = targetMask;
            }
            else
            {
                proc.ProcessorAffinity = new IntPtr(topo.AllCoresMask);
            }

            string ioMsgFa;
            string ioMsgEn;
            var hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_SET_INFORMATION, false, (uint)pid);
            if (hProc != IntPtr.Zero)
            {
                try
                {
                    var ioVal = setHighIoPriority ? IO_PRIORITY_HIGH : IO_PRIORITY_NORMAL;
                    var ntStatus = NativeTweakMethods.NtSetInformationProcess(hProc, PROCESS_IO_PRIORITY, ref ioVal, sizeof(int));
                    ioMsgFa = ntStatus == 0
                        ? $"اولویت I/O روی {(setHighIoPriority ? "High" : "Normal")} تنظیم شد"
                        : "اولویت I/O نیاز به دسترسی Admin دارد";
                    ioMsgEn = ntStatus == 0
                        ? $"I/O priority set to {(setHighIoPriority ? "High" : "Normal")}"
                        : "High I/O priority requires Administrator privileges";
                }
                finally
                {
                    NativeMethods.CloseHandle(hProc);
                }
            }
            else
            {
                ioMsgFa = "دسترسی به هندل پردازش امکان‌پذیر نبود";
                ioMsgEn = "Unable to open process handle";
            }

            return new TweakActionResult(true, TweakResultKind.Succeeded,
                $"برای «{processName}» (PID {pid}): هسته‌های {(pinToPerformanceCoresOnly && topo.HasHeterogeneousCores ? "P-Core" : "همهٔ هسته‌ها")} اختصاص یافت | {ioMsgFa}.",
                $"Configured '{processName}' (PID {pid}): {(pinToPerformanceCoresOnly && topo.HasHeterogeneousCores ? "P-Cores only" : "All cores")} | {ioMsgEn}.");
        }
        catch (Exception ex)
        {
            return new TweakActionResult(false, TweakResultKind.Failed,
                $"خطا در تنظیم Affinity/I/O برای {processName}: {ex.Message}",
                $"Failed to tune affinity/I/O for {processName}: {ex.Message}");
        }
    }

    // ==================== 3. PRIVACY & TELEMETRY HARDENING (ShutUp10++ / WinUtil) ====================

    public TweakActionResult ApplyPrivacyAndTelemetrySuite(PrivacyOptions opts)
    {
        var changed = 0;

        if (opts.DisableCopilotAndRecall)
        {
            if (_backups.BackupAndSetRegistryValue("privacy.copilot_hkcu", RegistryHiveKind.CurrentUser,
                @"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (SystemBoosterEngine.IsRunningAsAdministrator())
            {
                if (_backups.BackupAndSetRegistryValue("privacy.recall", RegistryHiveKind.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1, RegistryValueKind.DWord, out _))
                {
                    changed++;
                }
            }
        }

        if (opts.DisableBingStartAndSuggestions)
        {
            if (_backups.BackupAndSetRegistryValue("privacy.bing_search", RegistryHiveKind.CurrentUser,
                @"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (_backups.BackupAndSetRegistryValue("privacy.bing_legacy", RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (_backups.BackupAndSetRegistryValue("privacy.cdm_silent", RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SilentInstalledAppsEnabled", 0, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (_backups.BackupAndSetRegistryValue("privacy.cdm_suggest", RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager", "SubscribedContent-338388Enabled", 0, RegistryValueKind.DWord, out _))
            {
                changed++;
            }
        }

        if (opts.DisableAdvertisingAndActivity)
        {
            if (_backups.BackupAndSetRegistryValue("privacy.ad_id", RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (_backups.BackupAndSetRegistryValue("privacy.tailored", RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (SystemBoosterEngine.IsRunningAsAdministrator())
            {
                if (_backups.BackupAndSetRegistryValue("privacy.activity_pub", RegistryHiveKind.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0, RegistryValueKind.DWord, out _))
                {
                    changed++;
                }

                if (_backups.BackupAndSetRegistryValue("privacy.activity_up", RegistryHiveKind.LocalMachine,
                    @"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0, RegistryValueKind.DWord, out _))
                {
                    changed++;
                }
            }
        }

        if (opts.DisableFeedbackAndWer)
        {
            if (_backups.BackupAndSetRegistryValue("privacy.feedback", RegistryHiveKind.CurrentUser,
                @"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0, RegistryValueKind.DWord, out _))
            {
                changed++;
            }

            if (SystemBoosterEngine.IsRunningAsAdministrator())
            {
                if (_backups.BackupAndSetRegistryValue("privacy.wer", RegistryHiveKind.LocalMachine,
                    @"SOFTWARE\Microsoft\Windows\Windows Error Reporting", "Disabled", 1, RegistryValueKind.DWord, out _))
                {
                    changed++;
                }
            }
        }

        var adminHintFa = SystemBoosterEngine.IsRunningAsAdministrator()
            ? ""
            : " (برای کلیدهای سیستمی Recall/Activity/WER برنامه را با دسترسی Admin اجرا کنید)";
        var adminHintEn = SystemBoosterEngine.IsRunningAsAdministrator()
            ? ""
            : " (Run as Admin to include HKLM policies like Recall & Activity History)";

        return new TweakActionResult(changed > 0, TweakResultKind.Succeeded,
            $"{changed} سیاست حریم خصوصی و حذف تبلیغات/Copilot/Bing/تله‌متری با بکاپ کامل اعمال شد.{adminHintFa}",
            $"Applied {changed} Privacy, Copilot, Bing, Telemetry & Suggestion policies with full backup.{adminHintEn}");
    }

    public TweakActionResult RestorePrivacyAndTelemetrySuite()
    {
        var count = _backups.RestoreTweaksByKeyPrefix("privacy.", out _);
        return new TweakActionResult(true, TweakResultKind.Succeeded,
            $"{count} تنظیم حریم خصوصی به وضعیت اولیه بازگردانده شد.",
            $"Restored {count} Privacy & Telemetry policies to original values.");
    }

    // ==================== 4. VBS / HVCI INSPECTOR + MEMORY COMPRESSION + TCP STACK ====================

    public VbsHvciStatusInfo ReadVbsHvciStatus()
    {
        var hvci = Convert.ToInt32(TweakBackupStore.ReadRegistryValue(
            RegistryHiveKind.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity",
            "Enabled") ?? 0) == 1;

        var vbs = Convert.ToInt32(TweakBackupStore.ReadRegistryValue(
            RegistryHiveKind.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard",
            "EnableVirtualizationBasedSecurity") ?? 0) == 1;

        var summaryFa = (hvci || vbs)
            ? $"وضعیت: فعال (HVCI={(hvci ? "ON" : "OFF")}, VBS={(vbs ? "ON" : "OFF")}) — امنیت هسته حداکثری، اما ممکن است ۳ تا ۱۰٪ از FPS گیم بکاهد. (توجه: بازی‌هایی با Vanguard روی ویندوز ۱۱ به Core Isolation حساسند)"
            : "وضعیت: غیرفعال (HVCI=OFF, VBS=OFF) — حداکثر نرخ فریم و کمترین تأخیر کرنل برای گیمینگ.";

        var summaryEn = (hvci || vbs)
            ? $"Status: Enabled (HVCI={(hvci ? "ON" : "OFF")}, VBS={(vbs ? "ON" : "OFF")}) — Strong kernel security with ~3-10% FPS overhead. Note: Anti-cheats like Vanguard may check security baseline."
            : "Status: Disabled (HVCI=OFF, VBS=OFF) — Zero virtualization frame-rate overhead.";

        return new VbsHvciStatusInfo(hvci, vbs, summaryFa, summaryEn);
    }

    public TweakActionResult SetHvciMemoryIntegrity(bool enable)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return new TweakActionResult(false, TweakResultKind.RequiresAdmin,
                "تغییر وضعیت HVCI (Core Isolation) نیازمند دسترسی Administrator است.",
                "Changing HVCI / Memory Integrity requires Administrator privileges.");
        }

        _backups.BackupAndSetRegistryValue(
            "security.hvci",
            RegistryHiveKind.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity",
            "Enabled",
            enable ? 1 : 0,
            RegistryValueKind.DWord,
            out _);

        return new TweakActionResult(true, TweakResultKind.Succeeded,
            enable
                ? "حفاظت حافظه کرنل (HVCI) فعال شد — نیازمند ریستارت ویندوز برای اعمال."
                : "HVCI برای افزایش کارایی گیمینگ غیرفعال شد (با قابلیت بازگشت فوری) — نیازمند ریستارت ویندوز.",
            enable
                ? "HVCI Memory Integrity enabled — reboot required."
                : "HVCI Memory Integrity disabled for gaming headroom (reversible) — reboot required.");
    }

    public async Task<(bool IsEnabled, string TextFa, string TextEn)> ReadMemoryCompressionStatusAsync()
    {
        var output = await RunCommandCaptureAsync("powershell", "-NoProfile -Command \"(Get-MMAgent).MemoryCompression\"");
        var isEnabled = output.Trim().Equals("True", StringComparison.OrdinalIgnoreCase);

        var textFa = isEnabled
            ? "فشرده‌سازی حافظه ویندوز (Memory Compression): روشن (برای سیستم‌های تا ۱۶ گیگ رم مفید است؛ در ۳۲ گیگ+ خاموش کردن آن می‌تواند میکرو-استاتر را کم کند)."
            : "فشرده‌سازی حافظه ویندوز (Memory Compression): خاموش (کاهش بار CPU حین جابجایی صفحات رم در بازی‌های سنگین).";
        var textEn = isEnabled
            ? "Windows Memory Compression: ON (Recommended for <=16 GB RAM; disabling on 32 GB+ can reduce CPU decompression hitches)."
            : "Windows Memory Compression: OFF (Lower CPU overhead during heavy memory page access).";

        return (isEnabled, textFa, textEn);
    }

    public async Task<TweakActionResult> SetMemoryCompressionAsync(bool enable)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return new TweakActionResult(false, TweakResultKind.RequiresAdmin,
                "تغییر Memory Compression نیازمند دسترسی Administrator است.",
                "Toggling Windows Memory Compression requires Administrator privileges.");
        }

        var cmd = enable ? "Enable-MMAgent -MemoryCompression" : "Disable-MMAgent -MemoryCompression";
        await RunCommandSilentAsync("powershell", $"-NoProfile -Command \"{cmd}\"");
        return new TweakActionResult(true, TweakResultKind.Succeeded,
            enable ? "فشرده‌سازی حافظه ویندوز فعال شد." : "فشرده‌سازی حافظه ویندوز (MMAgent MemoryCompression) خاموش شد.",
            enable ? "Windows Memory Compression enabled." : "Windows Memory Compression disabled.");
    }

    public async Task<TweakActionResult> ApplyAdvancedTcpStackAsync(bool gamingLowLatency)
    {
        if (!SystemBoosterEngine.IsRunningAsAdministrator())
        {
            return new TweakActionResult(false, TweakResultKind.RequiresAdmin,
                "تنظیم پشتهٔ شبکه (RSC / ECN / RSS) نیازمند دسترسی Administrator است.",
                "Applying netsh TCP stack parameters requires Administrator privileges.");
        }

        if (gamingLowLatency)
        {
            await RunCommandSilentAsync("netsh", "int tcp set global rsc=disabled");
            await RunCommandSilentAsync("netsh", "int tcp set global ecncapability=disabled");
            await RunCommandSilentAsync("netsh", "int tcp set global rss=enabled");
            await RunCommandSilentAsync("netsh", "int tcp set global autotuninglevel=normal");
            return new TweakActionResult(true, TweakResultKind.Succeeded,
                "پشته شبکهٔ TCP Optimizer اعمال شد: RSC=Disabled، ECN=Disabled (کاهش Bufferbloat)، RSS=Enabled (توزیع بار شبکه بین هسته‌های CPU).",
                "Applied TCP Optimizer stack preset: RSC=Disabled, ECN=Disabled, RSS=Enabled, AutoTuning=Normal.");
        }
        else
        {
            await RunCommandSilentAsync("netsh", "int tcp set global rsc=default");
            await RunCommandSilentAsync("netsh", "int tcp set global ecncapability=default");
            await RunCommandSilentAsync("netsh", "int tcp set global rss=default");
            return new TweakActionResult(true, TweakResultKind.Succeeded,
                "تنظیمات RSC / ECN / RSS پشته TCP به حالت استاندارد ویندوز بازگشت.",
                "Restored netsh TCP global settings (RSC/ECN/RSS) to Windows defaults.");
        }
    }

    // ==================== 5. SYSTEM HEALTH & QUICK REPAIR TOOLBOX ====================

    public async Task<TweakActionResult> RunQuickRepairAsync(string actionKey)
    {
        switch (actionKey)
        {
            case "flush_network":
                await RunCommandSilentAsync("ipconfig", "/flushdns");
                if (SystemBoosterEngine.IsRunningAsAdministrator())
                {
                    await RunCommandSilentAsync("arp", "-d *");
                    await RunCommandSilentAsync("netsh", "winsock reset");
                }
                return new TweakActionResult(true, TweakResultKind.Succeeded,
                    "کش DNS تخلیه و در صورت دسترسی Admin جدول ARP و Winsock ریست شد.",
                    "DNS cache flushed (plus ARP & Winsock reset when running elevated).");

            case "dism_check":
                if (!SystemBoosterEngine.IsRunningAsAdministrator())
                {
                    return new TweakActionResult(false, TweakResultKind.RequiresAdmin,
                        "بررسی سلامت فایل‌های سیستمی DISM نیازمند دسترسی Administrator است.",
                        "Running DISM CheckHealth requires Administrator privileges.");
                }
                var dismOut = await RunCommandCaptureAsync("dism", "/Online /Cleanup-Image /CheckHealth");
                var cleanLine = string.Join(" | ", dismOut.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).TakeLast(2));
                return new TweakActionResult(true, TweakResultKind.Succeeded,
                    $"نتیجه بررسی سلامت تصویر ویندوز (DISM): {cleanLine}",
                    $"DISM /CheckHealth result: {cleanLine}");

            case "restart_explorer":
                await RunCommandSilentAsync("cmd.exe", "/c taskkill /f /im explorer.exe & start explorer.exe");
                return new TweakActionResult(true, TweakResultKind.Succeeded,
                    "پوسته ویندوز (Windows Explorer / Taskbar) با موفقیت مجدداً راه‌اندازی شد.",
                    "Windows Explorer & Taskbar restarted cleanly.");

            case "launch_dxdiag":
                Process.Start(new ProcessStartInfo { FileName = "dxdiag.exe", UseShellExecute = true });
                return new TweakActionResult(true, TweakResultKind.Succeeded,
                    "ابزار تشخیص DirectX (dxdiag) باز شد.",
                    "Launched DirectX Diagnostic Tool (dxdiag).");

            case "launch_resmon":
                Process.Start(new ProcessStartInfo { FileName = "resmon.exe", UseShellExecute = true });
                return new TweakActionResult(true, TweakResultKind.Succeeded,
                    "مانیتور منابع ویندوز (Resource Monitor) باز شد.",
                    "Launched Windows Resource Monitor (resmon).");

            default:
                return new TweakActionResult(false, TweakResultKind.Failed,
                    "عملیات تعمیر ناشناخته است.",
                    "Unknown repair action.");
        }
    }

    private static async Task RunCommandSilentAsync(string fileName, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (p is not null)
            {
                await p.WaitForExitAsync();
            }
        }
        catch
        {
        }
    }

    private static async Task<string> RunCommandCaptureAsync(string fileName, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8
            });
            if (p is null)
            {
                return "";
            }

            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            return text;
        }
        catch
        {
            return "";
        }
    }
}

internal static partial class NativeTweakMethods
{
    public enum LOGICAL_PROCESSOR_RELATIONSHIP
    {
        RelationProcessorCore = 0
    }

    [DllImport("ntdll.dll")]
    public static extern int NtQueryTimerResolution(
        out uint minimumResolution100Ns,
        out uint maximumResolution100Ns,
        out uint currentResolution100Ns);

    [DllImport("ntdll.dll")]
    public static extern int NtSetTimerResolution(
        uint desiredResolution100Ns,
        [MarshalAs(UnmanagedType.Bool)] bool setResolution,
        out uint currentResolution100Ns);

    [DllImport("ntdll.dll")]
    public static extern int NtSetInformationProcess(
        IntPtr processHandle,
        uint processInformationClass,
        ref int processInformation,
        int processInformationLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetLogicalProcessorInformationEx(
        LOGICAL_PROCESSOR_RELATIONSHIP relationshipType,
        IntPtr buffer,
        ref uint returnedLength);
}
