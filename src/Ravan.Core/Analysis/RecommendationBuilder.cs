using System.Globalization;
using Ravan.Core.Localization;
using Ravan.Core.Models;

namespace Ravan.Core.Analysis;

public enum RecommendedActionKind
{
    None = 0,
    LowerBackgroundPriority = 1,
    GracefulCloseMemoryConsumer = 2
}

public sealed record SimpleRecommendation(
    RecommendedActionKind ActionKind,
    bool HasActionableRecommendation,
    int? TargetPid,
    long? TargetCreationTimeFileTime,
    string? TargetProcessName,
    string? TargetExecutablePath,
    string ObservedProblemHeadline,
    string MeasuredEvidenceText,
    string TargetDisplay,
    string ExpectedBenefit,
    string LikelyTradeoff,
    string Reversibility,
    double BaselineProcessCpuPercent,
    long? BaselineAvailableRamBytes,
    long? BaselineCommitBytes);

/// <summary>
/// Synthesizes Simple Mode plain-language findings and structured pre-action disclosures
/// strictly when actual sustained measurements justify a safe, targeted action.
/// </summary>
public static class RecommendationBuilder
{
    public static SimpleRecommendation Build(AnalysisReport report, AppLanguage language)
    {
        var secs = Math.Max(1.0, report.ActualDuration.TotalSeconds);
        var secsToken = LocalizationCatalog.IsolateLtr(secs.ToString("F0", CultureInfo.InvariantCulture), language);
        var sysCpuToken = LocalizationCatalog.IsolateLtr($"{report.AverageSystemCpuPercent:F1}%", language);
        var availToken = LocalizationCatalog.IsolateLtr(FormattingHelpers.FormatBytesOrUnavailable(report.AverageAvailablePhysicalBytes), language);
        var commitToken = report.LatestCommitTotalBytes.HasValue && report.LatestCommitLimitBytes.HasValue
            ? LocalizationCatalog.IsolateLtr(
                $"{FormattingHelpers.FormatBytesOrUnavailable(report.LatestCommitTotalBytes)} / {FormattingHelpers.FormatBytesOrUnavailable(report.LatestCommitLimitBytes)}",
                language)
            : "Unavailable";

        if (report.Severity == AnalysisSeverity.InsufficientData)
        {
            return new SimpleRecommendation(
                RecommendedActionKind.None,
                false,
                null,
                null,
                null,
                null,
                ObservedProblemHeadline: language == AppLanguage.Persian
                    ? "دادهٔ کافی برای تشخیص پایدار جمع‌آوری نشد."
                    : "Insufficient sampling data collected.",
                MeasuredEvidenceText: language == AppLanguage.Persian
                    ? $"تنها {report.SampleCount} نمونه ثبت شد. برای تشخیص دقیق فشار پایدار، تحلیل را حداقل به مدت ۱۰ تا ۱۵ ثانیه اجرا کنید. هیچ تغییری در سیستم اعمال نشد."
                    : $"Only {report.SampleCount} sample(s) were collected. Run the analysis for at least 10–15 seconds to verify sustained load. The system was left unchanged.",
                TargetDisplay: "-",
                ExpectedBenefit: "-",
                LikelyTradeoff: "-",
                Reversibility: "-",
                0,
                report.AverageAvailablePhysicalBytes,
                report.LatestCommitTotalBytes);
        }

        // 1. Check for an eligible background CPU consumer >= 15% of total logical processor capacity
        var bgCpuCandidate = report.TopConsumers.FirstOrDefault(c =>
            c.SampleCount >= 2 &&
            !c.WasEverForeground &&
            c.IsEligibleForUserAction &&
            c.AverageCpuPercent >= 15.0 &&
            c.LatestPriority is not (PriorityLevel.Idle or PriorityLevel.Realtime or PriorityLevel.Unavailable));

        if (bgCpuCandidate is not null)
        {
            var procToken = LocalizationCatalog.IsolateLtr($"{bgCpuCandidate.ProcessName} (PID {bgCpuCandidate.Pid})", language);
            var procCpuToken = LocalizationCatalog.IsolateLtr($"{bgCpuCandidate.AverageCpuPercent:F1}%", language);
            var nextPrio = PriorityHelper.StepDownOneLevel(bgCpuCandidate.LatestPriority);
            var prioTransition = LocalizationCatalog.IsolateLtr(
                $"{PriorityHelper.ToDisplayString(bgCpuCandidate.LatestPriority)} -> {PriorityHelper.ToDisplayString(nextPrio)}",
                language);

            if (language == AppLanguage.Persian)
            {
                return new SimpleRecommendation(
                    RecommendedActionKind.LowerBackgroundPriority,
                    true,
                    bgCpuCandidate.Pid,
                    bgCpuCandidate.CreationTimeFileTime,
                    bgCpuCandidate.ProcessName,
                    bgCpuCandidate.ExecutablePath,
                    ObservedProblemHeadline: $"مصرف پایدار پردازنده توسط برنامهٔ پس‌زمینه {procToken}",
                    MeasuredEvidenceText: $"این برنامهٔ پس‌زمینه ({procToken}) در بازهٔ {secsToken} ثانیه به‌طور میانگین {procCpuToken} از کل ظرفیت پردازنده را مصرف کرده است (میانگین کل سیستم: {sysCpuToken}). کاهش موقت اولویت آن می‌تواند هنگام هم‌زمانی کارها، پاسخ‌گویی برنامهٔ فعال را روان‌تر کند.",
                    TargetDisplay: $"{procToken} ({prioTransition})",
                    ExpectedBenefit: "کاهش تأخیر زمان‌بندی و روان‌تر شدن برنامهٔ فعال (پنجرهٔ پیش‌زمینه) هنگام رقابت بر سر هسته‌های پردازنده.",
                    LikelyTradeoff: "تنها زمانی که برنامهٔ فعال هم‌زمان به پردازنده نیاز دارد، کار پس‌زمینه کمی دیرتر تمام می‌شود؛ در زمان آزاد بودن هسته‌ها با سرعت کامل اجرا خواهد شد.",
                    Reversibility: "کاملاً برگشت‌پذیر — پس از ۱۵ دقیقه، با کاهش بار، در صورت آمدن برنامه به پیش‌زمینه یا با دکمهٔ «بازگردانی» به‌طور خودکار به حالت اول برمی‌گردد.",
                    bgCpuCandidate.AverageCpuPercent,
                    report.AverageAvailablePhysicalBytes,
                    report.LatestCommitTotalBytes);
            }

            return new SimpleRecommendation(
                RecommendedActionKind.LowerBackgroundPriority,
                true,
                bgCpuCandidate.Pid,
                bgCpuCandidate.CreationTimeFileTime,
                bgCpuCandidate.ProcessName,
                bgCpuCandidate.ExecutablePath,
                ObservedProblemHeadline: $"Sustained background CPU load from {bgCpuCandidate.ProcessName} (PID {bgCpuCandidate.Pid})",
                MeasuredEvidenceText: string.Create(
                    CultureInfo.InvariantCulture,
                    $"This background task ({bgCpuCandidate.ProcessName}, PID {bgCpuCandidate.Pid}) averaged {bgCpuCandidate.AverageCpuPercent:F1}% of total CPU over {secs:F0} seconds (overall system CPU averaged {report.AverageSystemCpuPercent:F1}%). Lowering its priority may help the active application respond faster while both are busy."),
                TargetDisplay: $"{bgCpuCandidate.ProcessName} (PID {bgCpuCandidate.Pid}) [{PriorityHelper.ToDisplayString(bgCpuCandidate.LatestPriority)} -> {PriorityHelper.ToDisplayString(nextPrio)}]",
                ExpectedBenefit: "Improves foreground scheduling responsiveness and frame/input consistency when foreground and background threads contend.",
                LikelyTradeoff: "Background task completion time may increase slightly while your foreground application is busy; still uses spare idle cores at full speed.",
                Reversibility: "Fully reversible — automatically restores after 15 minutes, when pressure subsides, if brought to foreground, or immediately via Undo.",
                bgCpuCandidate.AverageCpuPercent,
                report.AverageAvailablePhysicalBytes,
                report.LatestCommitTotalBytes);
        }

        // 2. Check for sustained system memory pressure with an eligible heavy background application
        if (report.Severity is AnalysisSeverity.SustainedMemoryPressure or AnalysisSeverity.CombinedCpuAndMemoryPressure)
        {
            var memCandidate = report.TopConsumers
                .Where(c => !c.WasEverForeground && c.IsEligibleForUserAction && (c.LatestPrivateBytes ?? 0) > 100L * 1024 * 1024)
                .OrderByDescending(c => c.LatestPrivateBytes ?? 0)
                .FirstOrDefault();

            if (memCandidate is not null)
            {
                var procToken = LocalizationCatalog.IsolateLtr($"{memCandidate.ProcessName} (PID {memCandidate.Pid})", language);
                var privToken = LocalizationCatalog.IsolateLtr(FormattingHelpers.FormatBytesOrUnavailable(memCandidate.LatestPrivateBytes), language);

                if (language == AppLanguage.Persian)
                {
                    return new SimpleRecommendation(
                        RecommendedActionKind.GracefulCloseMemoryConsumer,
                        true,
                        memCandidate.Pid,
                        memCandidate.CreationTimeFileTime,
                        memCandidate.ProcessName,
                        memCandidate.ExecutablePath,
                        ObservedProblemHeadline: "فشار پایدار حافظهٔ سیستم شناسایی شد.",
                        MeasuredEvidenceText: $"در بازهٔ {secsToken} ثانیه، میانگین حافظهٔ فیزیکی آزاد {availToken} و تعهد حافظه {commitToken} بوده است. برنامهٔ پس‌زمینهٔ {procToken} حدود {privToken} حافظهٔ اختصاصی (Private Bytes) در اختیار دارد.",
                        TargetDisplay: $"{procToken} ({privToken})",
                        ExpectedBenefit: "آزادسازی حافظهٔ اختصاصی و کاهش صفحه‌بندی دیسک (Paging) برای برنامه‌های فعال.",
                        LikelyTradeoff: "ارسال درخواست بستن ایمن (WM_CLOSE): برنامه پنجرهٔ ذخیرهٔ خود را نمایش می‌دهد، اما در صورت بستن بدون ذخیره، باز کردن مجدد اطلاعات ذخیره‌نشده را برنمی‌گرداند.",
                        Reversibility: "غیرخودکار — برای استفادهٔ دوباره باید برنامه را مجدداً اجرا کنید.",
                        memCandidate.AverageCpuPercent,
                        report.AverageAvailablePhysicalBytes,
                        report.LatestCommitTotalBytes);
                }

                return new SimpleRecommendation(
                    RecommendedActionKind.GracefulCloseMemoryConsumer,
                    true,
                    memCandidate.Pid,
                    memCandidate.CreationTimeFileTime,
                    memCandidate.ProcessName,
                    memCandidate.ExecutablePath,
                    ObservedProblemHeadline: "Sustained system memory pressure detected.",
                    MeasuredEvidenceText: $"Over {secs:F0} seconds, available physical RAM averaged {availToken} with system commit at {commitToken}. Background application '{memCandidate.ProcessName}' (PID {memCandidate.Pid}) holds {privToken} private bytes.",
                    TargetDisplay: $"{memCandidate.ProcessName} (PID {memCandidate.Pid}) — {privToken} Private Bytes",
                    ExpectedBenefit: "Reclaims committed virtual memory and physical pages after the application exits cleanly.",
                    LikelyTradeoff: "Sends a standard graceful close request (WM_CLOSE) so the app can show save prompts. Reopening later cannot restore unsaved work.",
                    Reversibility: "Manual — you can relaunch the application whenever needed.",
                    memCandidate.AverageCpuPercent,
                    report.AverageAvailablePhysicalBytes,
                    report.LatestCommitTotalBytes);
            }
        }

        // 3. Protected or foreground heavy CPU consumer -> explain why no automatic intervention is recommended
        if (report.PrimaryCpuConsumer is { AverageCpuPercent: >= 15.0 } heavy)
        {
            var procToken = LocalizationCatalog.IsolateLtr($"{heavy.ProcessName} (PID {heavy.Pid})", language);
            var cpuToken = LocalizationCatalog.IsolateLtr($"{heavy.AverageCpuPercent:F1}%", language);

            if (language == AppLanguage.Persian)
            {
                var whyNoAction = heavy.WasEverForeground
                    ? "از آنجا که این برنامه پنجرهٔ فعالِ پیش‌زمینهٔ شما بوده است، کاهش اولویت آن توصیه نمی‌شود و سیستم بدون تغییر باقی ماند."
                    : "این پردازش جزو سرویس‌های محافظت‌شدهٔ سیستم یا کاربر دیگر است؛ پایش ادامه دارد و سیستم بدون تغییر باقی ماند.";

                return new SimpleRecommendation(
                    RecommendedActionKind.None,
                    false,
                    null,
                    null,
                    null,
                    null,
                    ObservedProblemHeadline: $"مصرف پردازنده توسط {procToken} مشاهده شد (اقدام خودکار نیاز نیست).",
                    MeasuredEvidenceText: $"پردازش {procToken} در بازهٔ {secsToken} ثانیه میانگین {cpuToken} پردازنده را مصرف کرد (میانگین کل سیستم: {sysCpuToken}). {whyNoAction}",
                    TargetDisplay: "-",
                    ExpectedBenefit: "-",
                    LikelyTradeoff: "-",
                    Reversibility: "-",
                    heavy.AverageCpuPercent,
                    report.AverageAvailablePhysicalBytes,
                    report.LatestCommitTotalBytes);
            }

            var enWhy = heavy.WasEverForeground
                ? "Because it is your active foreground application, throttling it would hurt your current task. The system was left unchanged."
                : "Because it is a protected Windows/system process, automatic throttling is excluded for safety. The system was left unchanged.";

            return new SimpleRecommendation(
                RecommendedActionKind.None,
                false,
                null,
                null,
                null,
                null,
                ObservedProblemHeadline: $"Active CPU usage observed in {heavy.ProcessName} (no throttling recommended).",
                MeasuredEvidenceText: $"'{heavy.ProcessName}' (PID {heavy.Pid}) averaged {heavy.AverageCpuPercent:F1}% CPU over {secs:F0} seconds (system average {report.AverageSystemCpuPercent:F1}%). {enWhy}",
                TargetDisplay: "-",
                ExpectedBenefit: "-",
                LikelyTradeoff: "-",
                Reversibility: "-",
                heavy.AverageCpuPercent,
                report.AverageAvailablePhysicalBytes,
                report.LatestCommitTotalBytes);
        }

        // 4. Calm system -> explicit plain-language assurance
        if (language == AppLanguage.Persian)
        {
            return new SimpleRecommendation(
                RecommendedActionKind.None,
                false,
                null,
                null,
                null,
                null,
                ObservedProblemHeadline: "فشار پایدار منابع در سیستم مشاهده نشد.",
                MeasuredEvidenceText: $"در بازهٔ {secsToken} ثانیه، میانگین مصرف پردازنده {sysCpuToken} و حافظهٔ فیزیکی آزاد {availToken} (تعهد حافظه: {commitToken}) بود. هیچ برنامه‌ای گلوگاه ایجاد نکرده است و سیستم بدون تغییر باقی ماند.",
                TargetDisplay: "-",
                ExpectedBenefit: "-",
                LikelyTradeoff: "-",
                Reversibility: "-",
                0,
                report.AverageAvailablePhysicalBytes,
                report.LatestCommitTotalBytes);
        }

        return new SimpleRecommendation(
            RecommendedActionKind.None,
            false,
            null,
            null,
            null,
            null,
            ObservedProblemHeadline: "No sustained resource pressure detected.",
            MeasuredEvidenceText: report.PlainLanguageSummary,
            TargetDisplay: "-",
            ExpectedBenefit: "-",
            LikelyTradeoff: "-",
            Reversibility: "-",
            0,
            report.AverageAvailablePhysicalBytes,
            report.LatestCommitTotalBytes);
    }
}
