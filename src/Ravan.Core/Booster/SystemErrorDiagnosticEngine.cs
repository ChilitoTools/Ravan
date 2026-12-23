using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace Ravan.Core.Booster;

public sealed record SystemErrorRecord(
    DateTimeOffset TimestampUtc,
    string TimestampLocalDisplay,
    string LogChannel,
    string ProviderName,
    int EventId,
    string SeverityFa,
    string SeverityEn,
    bool IsCritical,
    string AffectedTarget,
    string PlainTitleFa,
    string PlainTitleEn,
    string FixGuidanceFa,
    string FixGuidanceEn,
    string RawDetails);

public sealed record SystemErrorScanReport(
    int TotalErrorsFound,
    int CriticalCount,
    int AppCrashCount,
    int DriverOrHardwareCount,
    int ServiceFailureCount,
    IReadOnlyList<SystemErrorRecord> Records,
    string SummaryFa,
    string SummaryEn);

/// <summary>
/// Reads real Windows System &amp; Application Event Logs (Critical, Error, and GPU/Disk warnings),
/// filters out benign DCOM permission spam, and translates every real failure into clear, actionable Persian &amp; English.
/// </summary>
public sealed class SystemErrorDiagnosticEngine
{
    public async Task<SystemErrorScanReport> ScanRecentSystemErrorsAsync(int lookbackDays = 7, int maxPerLog = 30)
    {
        return await Task.Run(() =>
        {
            var lookbackMs = Math.Clamp(lookbackDays, 1, 30) * 86_400_000L;
            var records = new List<SystemErrorRecord>();

            // 1. System Log: Critical (1), Error (2), plus Display TDR (4101) & Disk/WHEA warnings (Level 3 with specific IDs)
            var sysQuery = $"*[System[((Level=1 or Level=2) or (Level=3 and (EventID=4101 or EventID=51 or EventID=153 or EventID=17 or EventID=19))) and TimeCreated[timediff(@SystemTime) <= {lookbackMs}]]]";
            ParseWevtutilEvents("System", sysQuery, maxPerLog, records);

            // 2. Application Log: Critical (1) & Error (2) — App crashes (1000), App hangs (1002), .NET crashes (1026), SideBySide, etc.
            var appQuery = $"*[System[(Level=1 or Level=2) and TimeCreated[timediff(@SystemTime) <= {lookbackMs}]]]";
            ParseWevtutilEvents("Application", appQuery, maxPerLog, records);

            var sorted = records
                .OrderByDescending(r => r.TimestampUtc)
                .Take(50)
                .ToList();

            var critCount = sorted.Count(r => r.IsCritical);
            var appCrashCount = sorted.Count(r => r.EventId is 1000 or 1002 or 1026);
            var hwCount = sorted.Count(r => r.EventId is 41 or 1001 or 4101 or 7 or 11 or 51 or 55 or 153 || r.ProviderName.Contains("WHEA", StringComparison.OrdinalIgnoreCase));
            var svcCount = sorted.Count(r => r.EventId is >= 7000 and <= 7045);

            string summaryFa;
            string summaryEn;
            if (sorted.Count == 0)
            {
                summaryFa = $"عالی! در {lookbackDays} روز گذشته هیچ خطای مهمی در بخش سیستم یا برنامه‌های ویندوز ثبت نشده است.";
                summaryEn = $"Clean health: zero actionable System or Application errors logged in the last {lookbackDays} days.";
            }
            else
            {
                summaryFa =
                    $"در {lookbackDays} روز گذشته {sorted.Count} خطای سیستمی یافت شد: " +
                    $"{critCount} خطای بحرانی، {appCrashCount} کرش/هنگ برنامه، {hwCount} خطای درایور یا سخت‌افزار و {svcCount} خطای سرویس. روی هر ردیف کلیک کنید تا علت و راه‌حل ساده آن را ببینید.";
                summaryEn =
                    $"Found {sorted.Count} error(s) in the last {lookbackDays} days: {critCount} critical, {appCrashCount} app crash/hang, {hwCount} driver/hardware/disk, {svcCount} service failure(s).";
            }

            return new SystemErrorScanReport(
                TotalErrorsFound: sorted.Count,
                CriticalCount: critCount,
                AppCrashCount: appCrashCount,
                DriverOrHardwareCount: hwCount,
                ServiceFailureCount: svcCount,
                Records: sorted,
                SummaryFa: summaryFa,
                SummaryEn: summaryEn);
        }).ConfigureAwait(false);
    }

    private static void ParseWevtutilEvents(string logName, string xpathQuery, int maxEvents, List<SystemErrorRecord> sink)
    {
        try
        {
            using var proc = Process.Start(new ProcessStartInfo
            {
                FileName = "wevtutil.exe",
                Arguments = $"qe \"{logName}\" \"/q:{xpathQuery}\" /c:{maxEvents} /rd:true /f:RenderedXml",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (proc is null)
            {
                return;
            }

            var rawXml = proc.StandardOutput.ReadToEnd();
            proc.WaitForExit(4000);
            if (string.IsNullOrWhiteSpace(rawXml))
            {
                return;
            }

            var wrapped = "<Root>" + rawXml + "</Root>";
            var doc = XDocument.Parse(wrapped);
            foreach (var ev in doc.Root?.Elements() ?? Enumerable.Empty<XElement>())
            {
                var sys = ev.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
                if (sys is null)
                {
                    continue;
                }

                var provider = sys.Elements().FirstOrDefault(e => e.Name.LocalName == "Provider")?.Attribute("Name")?.Value ?? logName;
                var eventIdStr = sys.Elements().FirstOrDefault(e => e.Name.LocalName == "EventID")?.Value ?? "0";
                _ = int.TryParse(eventIdStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var eventId);

                // Skip known benign Windows DCOM 10016 local activation permission chatter (Microsoft KB4022522)
                if (eventId == 10016 && provider.Contains("DistributedCOM", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var levelStr = sys.Elements().FirstOrDefault(e => e.Name.LocalName == "Level")?.Value ?? "2";
                _ = int.TryParse(levelStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var level);

                var timeStr = sys.Elements().FirstOrDefault(e => e.Name.LocalName == "TimeCreated")?.Attribute("SystemTime")?.Value;
                var timestamp = DateTimeOffset.TryParse(timeStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt)
                    ? dt
                    : DateTimeOffset.UtcNow;

                var eventDataValues = ev.Descendants()
                    .Where(e => e.Name.LocalName == "Data")
                    .Select(e => (e.Value ?? "").Trim())
                    .Where(v => !string.IsNullOrEmpty(v))
                    .ToList();

                var renderedMsg = ev.Descendants()
                    .FirstOrDefault(e => e.Name.LocalName == "Message")?.Value?.Trim();

                var rawDetails = !string.IsNullOrWhiteSpace(renderedMsg)
                    ? renderedMsg
                    : string.Join(" | ", eventDataValues.Take(6));
                if (string.IsNullOrWhiteSpace(rawDetails))
                {
                    rawDetails = $"{provider} (Event ID {eventId})";
                }

                var isCrit = level == 1 || eventId is 41 or 1001;
                var sevFa = isCrit ? "بحرانی" : (level == 3 ? "هشدار مهم" : "خطا");
                var sevEn = isCrit ? "Critical" : (level == 3 ? "Warning" : "Error");

                var (target, titleFa, titleEn, fixFa, fixEn) = ClassifyErrorPlainly(provider, eventId, eventDataValues, rawDetails);

                sink.Add(new SystemErrorRecord(
                    TimestampUtc: timestamp,
                    TimestampLocalDisplay: timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                    LogChannel: logName,
                    ProviderName: CleanProviderName(provider),
                    EventId: eventId,
                    SeverityFa: sevFa,
                    SeverityEn: sevEn,
                    IsCritical: isCrit,
                    AffectedTarget: target,
                    PlainTitleFa: titleFa,
                    PlainTitleEn: titleEn,
                    FixGuidanceFa: fixFa,
                    FixGuidanceEn: fixEn,
                    RawDetails: CleanMultiline(rawDetails)));
            }
        }
        catch
        {
        }
    }

    private static (string Target, string TitleFa, string TitleEn, string FixFa, string FixEn) ClassifyErrorPlainly(
        string provider,
        int eventId,
        List<string> dataItems,
        string rawMsg)
    {
        var firstData = dataItems.FirstOrDefault() ?? "";

        if (eventId == 1000 && provider.Contains("Application Error", StringComparison.OrdinalIgnoreCase))
        {
            var app = string.IsNullOrWhiteSpace(firstData) ? "برنامه کاربر" : firstData;
            var mod = dataItems.Count > 3 ? dataItems[3] : "";
            return (
                app,
                $"کرش و بسته‌شدن ناگهانی برنامه (\u2066{app}\u2069)",
                $"Application crash ({app})",
                $"برنامه «\u2066{app}\u2069»" + (!string.IsNullOrEmpty(mod) ? $" در ماژول «\u2066{mod}\u2069»" : "") + " متوقف شده است. برنامه یا درایور گرافیک را به‌روزرسانی کنید و در صورت تکرار دکمه «بررسی سلامت فایل‌های ویندوز» را بزنید.",
                $"'{app}' crashed" + (!string.IsNullOrEmpty(mod) ? $" in module '{mod}'" : "") + ". Update the app/GPU driver or run DISM/SFC health check.");
        }

        if (eventId == 1002 && provider.Contains("Application Hang", StringComparison.OrdinalIgnoreCase))
        {
            var app = string.IsNullOrWhiteSpace(firstData) ? "برنامه" : firstData;
            return (
                app,
                $"هنگ و قفل‌شدن برنامه ({app})",
                $"Application hang / freeze ({app})",
                $"برنامه «{app}» به ویندوز پاسخ نداده است (معمولاً به دلیل فشار ۱۰۰٪ دیسک یا کمبود رم). از بهینه‌ساز بدون فشار SSD استفاده کنید.",
                $"'{app}' stopped responding to Windows (often caused by disk stall or low RAM).");
        }

        if (eventId == 1026 && provider.Contains(".NET Runtime", StringComparison.OrdinalIgnoreCase))
        {
            return (
                ".NET App",
                "خطای مدیریت‌نشده در برنامه دات‌نت (.NET)",
                "Unhandled .NET application exception",
                "یکی از برنامه‌های ویندوزی مبتنی بر .NET با خطای کدنویسی بسته شده است. جزئیات فنی پایین را بررسی کنید.",
                "A .NET application threw an unhandled exception. Inspect raw details below.");
        }

        if (eventId == 41 && provider.Contains("Kernel-Power", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "Windows Kernel / Power",
                "خاموشی ناگهانی، قطع برق یا ریست سخت‌افزاری سیستم",
                "Unexpected power loss or hard system reset (Kernel-Power 41)",
                "ویندوز بدون خاموش‌شدن عادی قطع شده است (دکمه پاور، نوسان برق، داغی بیش از حد یا اورکلاک ناپایدار).",
                "System rebooted without a clean shutdown (power cut, forced button reset, thermal trip, or unstable overclock).");
        }

        if (eventId == 1001 && (provider.Contains("BugCheck", StringComparison.OrdinalIgnoreCase) || provider.Contains("WER", StringComparison.OrdinalIgnoreCase)))
        {
            return (
                "Windows BSOD",
                "وقوع صفحه آبی مرگ ویندوز (BSOD / BugCheck)",
                "Windows Blue Screen crash (BugCheck 1001)",
                "کرنل یا یکی از درایورهای سخت‌افزاری کرش کرده است. درایور کارت گرافیک/چیپست را آپدیت کنید و از دستکاری غیراستاندارد BCD پرهیز کنید.",
                "A kernel/driver crash occurred. Update GPU/chipset drivers and avoid aggressive BCD/voltage tweaks.");
        }

        if (eventId == 4101 || provider.Contains("nvlddmkm", StringComparison.OrdinalIgnoreCase) || provider.Contains("amdwddmg", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "GPU Driver",
                "ریست‌شدن درایور کارت گرافیک (سیاه‌شدن لحظه‌ای صفحه / کرش بازی)",
                "Graphics driver stopped responding and recovered (TDR)",
                "درایور کارت گرافیک لحظه‌ای هنگ و ریست شده است. اورکلاک گرافیک را خاموش کنید، MPO را در بخش حالت بازی غیرفعال کنید یا درایور گرافیک را تمیز نصب کنید.",
                "GPU driver timed out (TDR). Remove GPU overclock, disable MPO in Gaming Mode, or clean-install GPU driver.");
        }

        if (provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "CPU / PCIe / RAM Hardware",
                "خطای سخت‌افزاری گزارش‌شده توسط پردازنده یا مادربرد (WHEA)",
                "Hardware error reported by CPU/PCIe/Memory (WHEA)",
                "خطای سطح سخت‌افزار (معمولاً پروفایل XMP ناپایدار رم، آندرولت/اورکلاک CPU یا کابل/اسلات PCIe). تنظیمات BIOS را روی حالت پایدار بگذارید.",
                "Hardware-level error (often unstable RAM XMP, CPU undervolt/overclock, or PCIe link). Check BIOS stability.");
        }

        if (eventId is 7 or 11 or 51 or 55 or 153 || provider.Contains("Disk", StringComparison.OrdinalIgnoreCase) || provider.Contains("Ntfs", StringComparison.OrdinalIgnoreCase) || provider.Contains("storahci", StringComparison.OrdinalIgnoreCase) || provider.Contains("stornvme", StringComparison.OrdinalIgnoreCase))
        {
            return (
                "SSD / Disk Storage",
                "خطا یا تأخیر در خواندن/نوشتن حافظه SSD / دیسک",
                "Disk / NVMe / File-system I/O error or reset",
                "دیسک یا فایل‌سیستم خطا گزارش کرده است. سلامت کابل/دمای SSD و فضای خالی درایو را بررسی کنید.",
                "Storage driver or NTFS reported an I/O issue. Check SSD health, temperature, and free space.");
        }

        if (eventId is >= 7000 and <= 7045)
        {
            var svc = string.IsNullOrWhiteSpace(firstData) ? "سرویس ویندوز" : firstData;
            return (
                svc,
                $"توقف یا خطا در اجرای سرویس (\u2066{svc}\u2069)",
                $"Windows Service failure ({svc})",
                $"سرویس «\u2066{svc}\u2069» هنگام اجرا یا کار دچار خطا شده است. اگر سرویس غیرضروری است مشکلی ایجاد نمی‌کند؛ برای سرویس‌های اصلی می‌توانید از دکمه بازگردانی استفاده کنید.",
                $"Service '{svc}' failed to start or terminated unexpectedly.");
        }

        var shortProv = CleanProviderName(provider);
        return (
            shortProv,
            $"خطای سیستمی در بخش «\u2066{shortProv}\u2069» (کد {eventId})",
            $"System error from '{shortProv}' (Event {eventId})",
            "متن کامل فنی خطا را در کادر پایین مشاهده کنید. در صورت تکرار، ابزار بررسی سلامت ویندوز (DISM) را اجرا کنید.",
            "Inspect raw technical details below; run DISM image health check if recurring.");
    }

    private static string CleanProviderName(string p) =>
        p.StartsWith("Microsoft-Windows-", StringComparison.OrdinalIgnoreCase)
            ? p["Microsoft-Windows-".Length..]
            : p;

    private static string CleanMultiline(string s)
    {
        var lines = s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0);
        var joined = string.Join(" — ", lines);
        return joined.Length > 420 ? joined[..420] + "…" : joined;
    }
}
