using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Ravan.App.Infrastructure;

/// <summary>
/// Runtime EN→FA translator for literal (non-bound) strings declared in XAML.
/// Collects all target objects first, then applies values so TextContainer / Inlines
/// enumeration never throws CollectionWasModifiedException.
/// </summary>
public static class UiLiteralTranslator
{
    private static readonly ConditionalWeakTable<DependencyObject, Dictionary<DependencyProperty, string>> Originals = new();
    private static readonly Dictionary<string, string> Map = BuildMap();

    private static readonly HashSet<string> TargetProps = new(StringComparer.Ordinal)
    {
        "Text", "Content", "Header", "ToolTip", "Label", "Subtitle", "HeaderTitle", "CenterSubtitle",
        "SecondarySpec", "Title", "Description", "Placeholder"
    };

    public static void Apply(DependencyObject root, bool persian)
    {
        var seen = new HashSet<DependencyObject>();
        var nodes = new List<DependencyObject>();
        Collect(root, seen, nodes);
        foreach (var node in nodes)
        {
            Process(node, persian);
        }
    }

    private static void Collect(DependencyObject node, HashSet<DependencyObject> seen, List<DependencyObject> nodes)
    {
        if (!seen.Add(node)) return;
        nodes.Add(node);

        if (node is DataGrid grid)
        {
            foreach (var column in grid.Columns)
            {
                if (seen.Add(column)) nodes.Add(column);
            }
        }

        if (node is TextBlock tb && tb.Inlines.Count > 0)
        {
            var inlines = tb.Inlines.ToArray();
            foreach (var inline in inlines)
            {
                Collect(inline, seen, nodes);
            }
        }
        else if (node is Span sp && sp.Inlines.Count > 0)
        {
            var inlines = sp.Inlines.ToArray();
            foreach (var inline in inlines)
            {
                Collect(inline, seen, nodes);
            }
        }

        var logicalChildren = new List<DependencyObject>();
        foreach (var child in LogicalTreeHelper.GetChildren(node))
        {
            if (child is DependencyObject d) logicalChildren.Add(d);
        }
        foreach (var d in logicalChildren)
        {
            Collect(d, seen, nodes);
        }

        if (node is Visual or Visual3D)
        {
            int n = VisualTreeHelper.GetChildrenCount(node);
            for (int i = 0; i < n; i++)
            {
                Collect(VisualTreeHelper.GetChild(node, i), seen, nodes);
            }
        }
    }

    private static void Process(DependencyObject obj, bool persian)
    {
        List<(DependencyProperty dp, string value)>? hits = null;
        var e = obj.GetLocalValueEnumerator();
        while (e.MoveNext())
        {
            var entry = e.Current;
            if (entry.Value is not string s || !TargetProps.Contains(entry.Property.Name)) continue;
            (hits ??= new()).Add((entry.Property, s));
        }
        if (hits is null) return;

        Originals.TryGetValue(obj, out var store);
        foreach (var (dp, current) in hits)
        {
            string original = store is not null && store.TryGetValue(dp, out var o) ? o : current;
            if (persian)
            {
                var translated = Translate(original);
                if (translated is null || translated == current) continue;
                store ??= GetStore(obj);
                store[dp] = original;
                SetSafe(obj, dp, translated);
            }
            else if (store is not null && store.ContainsKey(dp) && original != current)
            {
                SetSafe(obj, dp, original);
            }
        }
    }

    private static Dictionary<DependencyProperty, string> GetStore(DependencyObject obj)
    {
        if (!Originals.TryGetValue(obj, out var s)) { s = new(); Originals.Add(obj, s); }
        return s;
    }

    private static void SetSafe(DependencyObject obj, DependencyProperty dp, string value)
    {
        try { obj.SetValue(dp, value); } catch { /* read-only or coerced property: leave as-is */ }
    }

    public static string? Translate(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.Trim();
        var lead = text[..text.IndexOf(trimmed[0])];
        var trail = text[(lead.Length + trimmed.Length)..];

        if (Map.TryGetValue(trimmed, out var fa)) return lead + fa + trail;

        // Strip leading symbol/emoji prefix ("🌐 Flush DNS" → prefix + lookup).
        int i = 0;
        while (i < trimmed.Length && !char.IsLetterOrDigit(trimmed[i])) i++;
        if (i > 0 && i < trimmed.Length && Map.TryGetValue(trimmed[i..], out fa))
            return lead + trimmed[..i] + fa + trail;
        return null;
    }

    private static Dictionary<string, string> BuildMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in Lines.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var line = raw.Trim();
            int idx = line.IndexOf('⇒');
            if (idx <= 0) continue;
            map[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return map;
    }

    private const string Lines = @"
Dashboard ⇒ داشبورد
Home ⇒ خانه
CPU & Analysis ⇒ پردازنده و تحلیل
RAM Memory ⇒ حافظه رم
Processes ⇒ پروسس‌ها
Startup & Errors ⇒ شروع خودکار و خطاها
Gaming & GPU ⇒ بازی و گرافیک
Windows Tools ⇒ ابزار ویندوز
MEMORY ⇒ حافظه رم
PROCESSOR ⇒ پردازنده
Click to inspect & manage apps ⇒ مشاهده و مدیریت برنامه‌ها
All optimizations in one press — permanent, stable, and zero SSD strain ⇒ انجام تمام بهینه‌سازی‌ها با یک کلیک — پایدار، ماندگار و بدون فشار روی SSD
Permanent & Stable Reduction Guard (Auto-maintains low RAM & blocks bloat respawn) ⇒ نگهبان پایدار و دائمی (حفظ خودکار رم پایین و جلوگیری از بازگشت پروسس‌های اضافه)
Smart App Shield: Your open & active applications are never closed ⇒ محافظ برنامه‌های باز: هیچ برنامه‌ای که خودتان باز کرده‌اید بسته نمی‌شود
Search process… ⇒ جستجوی سریع برنامه…
Search by name, PID, or path… ⇒ جستجو بر اساس نام، شناسه یا مسیر…
Search startup programs… ⇒ جستجوی برنامه یا سرویس شروع خودکار…
QUICK COMMAND PALETTE ⇒ فهرست دستورها و دسترسی سریع
Classic Noir & Gold Dark Theme (Toggle off for Warm Ivory Light) ⇒ پوسته کلاسیک مشکی و طلایی (برای پوسته روشن خاموش کنید)
Hide to System Tray ⇒ انتقال به سینی سیستم
Minimize ⇒ کوچک‌کردن
Maximize / Restore ⇒ بزرگ‌کردن / بازگردانی
Close ⇒ بستن
Switch language (Ctrl+L) ⇒ تغییر زبان (Ctrl+L)
Switch theme (Ctrl+T) ⇒ تغییر پوسته (Ctrl+T)
R A V A N ⇒ روان
About & Support ⇒ درباره ما و حمایت
RAVAN — CLASSIC WINDOWS PERFORMANCE & STABILITY SUITE ⇒ روان — بهینه‌ساز کلاسیک و پایدار ویندوز
Evidence-first, zero-SSD-spike, 100% reversible system optimization with Smart App Shield ⇒ بهینه‌سازی هوشمند، بدون فشار روی SSD و ۱۰۰٪ برگشت‌پذیر با محافظ برنامه‌های باز
Ravan is designed to keep Windows 10 and 11 fast, responsive, and stable without risking your open applications or SSD lifespan. One press of the central gold medallion optimizes RAM, services, startup bloat, CPU responsiveness, and network latency while keeping every change backed up and reversible. ⇒ «روان» برای سریع‌تر، روان‌تر و پایدارتر کردن ویندوز ۱۰ و ۱۱ طراحی شده است؛ بدون هیچ ریسکی برای برنامه‌های باز شما یا عمر SSD. با یک بار زدن دکمه طلایی مرکز صفحه اصلی، رم، سرویس‌های اضافه، پردازش‌های پس‌زمینه، پاسخ‌دهی پردازنده و شبکه بهینه‌سازی می‌شوند و تمام تغییرات با نسخه پشتیبان دقیق قابل بازگردانی هستند.
CREATOR & LEAD DEVELOPER ⇒ سازنده و توسعه‌دهنده
OFFICIAL OPEN-SOURCE REPOSITORY ⇒ مخزن رسمی و متن‌باز گیت‌هاب
🌐 Open GitHub Repository ⇒ 🌐 مشاهده مخزن گیت‌هاب
👤 Creator Profile (@ChilitoTools) ⇒ 👤 پروفایل سازنده (@ChilitoTools)
📦 Latest Releases & Downloads ⇒ 📦 آخرین نسخه و دانلود مستقیم
⭐ SUPPORT US & HELP RAVAN GROW ⇒ ⭐ حمایت از ما و همراهی در رشد پروژه
Ravan is 100% free, open-source, offline-safe, and completely ad-free. If Ravan helped speed up your PC or made Windows smoother, giving a Star on GitHub and sharing it with your friends is the greatest support for future updates and new features. ⇒ برنامه «روان» کاملاً رایگان، متن‌باز، بدون نیاز به اینترنت و بدون هیچ‌گونه تبلیغات است. اگر روان به افزایش سرعت یا پایداری سیستم شما کمک کرد، دادن ستاره (Star) در گیت‌هاب و معرفی آن به دوستانتان بهترین و ارزشمندترین حمایت برای ادامه توسعه و افزودن قابلیت‌های جدید است.
⭐ Star Ravan on GitHub (Support Us) ⇒ ⭐ حمایت از ما — ستاره در گیت‌هاب
📋 Copy Download Link & Invite Friends ⇒ 📋 کپی لینک دانلود و معرفی به دوستان
🔗 Copy GitHub Link ⇒ 🔗 کپی آدرس گیت‌هاب
💡 Report Issue or Suggest Feature ⇒ 💡 گزارش مشکل یا پیشنهاد قابلیت
NATIVE & ZERO-BLOAT ARCHITECTURE ⇒ معماری بومی و فوق‌سبک
Built with C#, .NET 10 LTS, WPF DirectWrite & documented Win32 APIs in a single portable EXE. ⇒ ساخته‌شده با C#، دات‌نت ۱۰، WPF و APIهای رسمی ویندوز در قالب یک فایل تک‌اجرایی قابل‌حمل.
100% SAFE & REVERSIBLE ⇒ ۱۰۰٪ ایمن و برگشت‌پذیر
Smart App Shield never closes your open apps; zero SSD thrashing; automatic registry & service backups. ⇒ محافظ هوشمند هیچ برنامه بازی را نمی‌بندد؛ بدون فشار روی SSD و با پشتیبان خودکار تنظیمات.
PRIVACY & OPEN SOURCE (MIT) ⇒ حریم خصوصی و متن‌باز (MIT)
100% local execution with zero telemetry, zero ads, and full open-source transparency. ⇒ اجرای ۱۰۰٪ آفلاین روی سیستم شما، بدون جمع‌آوری داده، بدون تبلیغ و با کد کاملاً شفاف.
CPU Engine ⇒ موتور پردازنده
Memory Engine ⇒ موتور حافظه رم
Process Manager ⇒ مدیریت برنامه‌ها
Gaming Mode & GPU ⇒ حالت بازی و گرافیک
Gaming Mode & MSI V2 ⇒ حالت بازی و MSI
Windows Optimization ⇒ بهینه‌سازی ویندوز
Startup & System Errors ⇒ شروع خودکار و خطاها
Startup Apps & System Errors ⇒ برنامه‌های شروع خودکار و خطاها
Startup Apps ⇒ برنامه‌های شروع خودکار
System Errors ⇒ خطاهای سیستمی
🚀 All Startup Programs (Auto-Start) ⇒ 🚀 تمام برنامه‌های شروع خودکار (Auto-Start)
🩺 Windows System Errors & Crashes ⇒ 🩺 خطاهای سیستمی و کرش‌های ویندوز
COMPLETE WINDOWS AUTO-START & BOOT MANAGER ⇒ مدیریت کامل تمام برنامه‌های شروع خودکار ویندوز
Search startup programs ⇒ جستجوی برنامه یا سرویس شروع خودکار
Scan All Startup Apps ⇒ اسکن تمام برنامه‌های شروع
All Items ⇒ همه موارد
Enabled Only ⇒ فقط فعال‌ها
Disabled Only ⇒ فقط غیرفعال‌ها
Apps & Store (Registry/UWP) ⇒ برنامه‌ها و استور
Scheduled Tasks ⇒ وظایف زمان‌بندی
Boot Services ⇒ سرویس‌های بوت
Program / Service Name ⇒ نام برنامه / سرویس
Startup Location ⇒ محل شروع خودکار
Safety Guidance ⇒ راهنمای ایمنی
Command / Path ⇒ مسیر یا دستور اجرا
WINDOWS SYSTEM & APPLICATION ERROR DIAGNOSTICS (LAST 7 DAYS) ⇒ گزارش و عیب‌یاب خطاهای سیستم و برنامه‌های ویندوز (۷ روز اخیر)
Scan System Errors ⇒ اسکن خطاهای سیستم
Time ⇒ زمان وقوع
Severity ⇒ شدت
App / Driver / Component ⇒ برنامه / درایور / بخش
Plain Explanation ⇒ توضیح ساده خطا
Recommended Fix ⇒ راهکار پیشنهادی
Network & Settings ⇒ شبکه و تنظیمات
NAVIGATION ⇒ منو
RAM FREE ⇒ رم آزاد
CPU ⇒ پردازنده
RAM ⇒ رم
GPU ⇒ گرافیک
GPU & THROUGHPUT ⇒ گرافیک و سرعت
Collapse / Expand Sidebar ⇒ جمع/باز کردن منو
Collapsed Sidebar Navigation Rail ⇒ منوی جمع‌شده
⌘ Command ⇒ ⌘ دستورها
Command ⇒ دستور
Ctrl+K ⇒ Ctrl+K
ESC ⇒ ESC
Notification Center ⇒ مرکز اعلان‌ها
Clear ⇒ پاک کردن
Cancel ⇒ انصراف
ELEVATED ADMIN ⇒ مدیر سیستم (ادمین)
STANDARD USER (READ-ONLY SAFE) ⇒ کاربر عادی (حالت امن)
OBSIDIAN X · PERFORMANCE ENGINE ⇒ روان · موتور عملکرد
OBSIDIAN X COMMAND PALETTE ⇒ جستجوی دستورها
OBSIDIAN X ⇒ روان
OBSIDIAN X — Performance Engine & Windows Optimizer ⇒ روان — بهینه‌ساز هوشمند ویندوز
PERFORMANCE ENGINE · ANALYZE & BOOST ⇒ موتور عملکرد · تحلیل و تقویت
EVIDENCE-FIRST ⇒ مبتنی بر شواهد
RECENT OPTIMIZATION & VERIFICATION LOG ⇒ تاریخچه آخرین بهینه‌سازی‌ها و بررسی‌ها
UPTIME ⇒ زمان روشنی:
PROCS ⇒ پردازش:
ACTIVE PROCESSES ⇒ برنامه‌های در حال اجرا
Logical Processors ⇒ هسته منطقی
of Total RAM ⇒ از کل رم
Total: ⇒ کل:
Limit: ⇒ سقف:
Driver: ⇒ درایور:
Graphics Adapter ⇒ کارت گرافیک
Unavailable ⇒ در دسترس نیست
Open Command Palette (Ctrl+K) ⇒ باز کردن جستجوی دستورها (Ctrl+K)
Quick search processes (jump to Process Manager) ⇒ جستجوی سریع برنامه‌ها
ONE-CLICK SYSTEM OPTIMIZATION ⇒ بهینه‌سازی یک‌کلیکی و پایداری سیستم
One click: closes safe bloatware & unneeded services, merges split SvcHost groups, frees idle RAM, activates a cool-idle / full-Turbo CPU profile, and verifies Windows stability. 100% reversible. ⇒ با یک کلیک: برنامه‌ها و سرویس‌های بی‌فایده بسته می‌شوند، گروه‌های SvcHost ادغام می‌شوند، رم آزاد می‌شود، پروفایل خنک و پرقدرت پردازنده فعال می‌شود و پایداری ویندوز بررسی می‌گردد. ۱۰۰٪ قابل بازگردانی.
One click: closes useless background apps, frees RAM, switches the CPU to a high-performance plan, and refreshes the network DNS. Everything can be undone. ⇒ با یک کلیک: برنامه‌های بی‌فایده پس‌زمینه بسته می‌شوند، رم آزاد می‌شود، پردازنده روی حالت پرقدرت می‌رود و شبکه تازه می‌شود. همه‌چیز قابل بازگردانی است.
WHAT HAPPENS ⇒ چه کارهایی انجام می‌شود
Smart Free RAM ⇒ خالی کردن سریع رم
Auto RAM & Bloat Guard (Keeps RAM Low Every 45s) ⇒ نگهبان خودکار رم و زوائد (حفظ دائمی رم پایین هر ۴۵ ثانیه)
Deep Process Reduction ⇒ کاهش عمیق پروسس‌ها
Verify System Stability ⇒ تست و تثبیت پایداری
Restore power plan ⇒ بازگردانی حالت انرژی
TOTAL UTILIZATION ⇒ مصرف کل
USED PHYSICAL RAM ⇒ رم مصرف‌شده
AVAILABLE PHYSICAL ⇒ رم در دسترس
COMMITTED MEMORY ⇒ حافظه تعهدشده
OS SYSTEM CACHE ⇒ حافظه نهان سیستم
Performance History Chart ⇒ نمودار تاریخچه عملکرد
REAL-TIME RAM & COMMIT CHART ⇒ نمودار زنده رم
PER-CORE UTILIZATION (NtQuerySystemInformation) ⇒ مصرف هر هسته پردازنده
FREQUENCY & THERMAL ⇒ فرکانس و دما
POWER & PROFILE ⇒ انرژی و پروفایل
POWER PLAN & TURBO FREQUENCY ⇒ حالت انرژی و فرکانس توربو
CPU TURBO PLAN ⇒ حالت توربوی پردازنده
Unlock Max Clock Boost ⇒ آزادسازی حداکثر فرکانس
❄ Cool 99% Cap Plan ⇒ ❄ حالت خنک (۹۹٪)
Switch to High / Ultimate power scheme ⇒ رفتن به حالت پرقدرت
PROCESSOR ARCHITECTURE ⇒ معماری پردازنده
AUTO-CONTENTION HYSTERESIS & BACKGROUND WORKLOADS ⇒ کاهش خودکار اولویت برنامه‌های پس‌زمینه
Auto lower eligible background priority on sustained CPU contention ⇒ در فشار طولانی پردازنده، اولویت برنامه‌های پس‌زمینه خودکار کم شود
Save Thresholds ⇒ ذخیره حدها
Start App % ⇒ شروع (برنامه ٪)
Start Sys % ⇒ شروع (سیستم ٪)
Rec App % ⇒ بازگشت (برنامه ٪)
Rec Sys % ⇒ بازگشت (سیستم ٪)
Start (s) ⇒ شروع (ثانیه)
Rec (s) ⇒ بازگشت (ثانیه)
EXPLICIT CPU CAP (WINDOWS JOB OBJECT) ⇒ محدودکردن سقف مصرف پردازنده
Launch with CPU Cap ⇒ اجرا با سقف پردازنده
Update Selected Cap % ⇒ تغییر سقف انتخاب‌شده
Hard Ceiling: ⇒ سقف سخت:
Browse... ⇒ انتخاب فایل...
SYSTEM HEALTH & QUICK REPAIRS ⇒ سلامت سیستم و تعمیر سریع
SUSTAINED MEMORY PRESSURE DIAGNOSIS ⇒ تشخیص فشار حافظه
SNAPSHOT FOOTPRINT COMPARISON ⇒ مقایسه مصرف حافظه
Capture Baseline Snapshot ⇒ ثبت وضعیت اولیه
Compare with Current ⇒ مقایسه با حالا
Private Δ ⇒ تغییر خصوصی
Trend ⇒ روند
Graceful Close Selected (Preview) ⇒ بستن مودبانه انتخاب‌شده (پیش‌نمایش)
Freed (Bytes) ⇒ آزادشده (بایت)
File & kernel cache (SystemCache) ⇒ حافظه نهان فایل و هسته
CURRENT-USER STARTUP MANAGEMENT (EXACT BACKUP) ⇒ برنامه‌های شروع خودکار (با پشتیبان دقیق)
Disable Selected ⇒ غیرفعال‌کردن انتخاب‌شده
Restore Selected ⇒ بازگردانی انتخاب‌شده
Windows Startup Settings ⇒ تنظیمات شروع ویندوز
Process ⇒ برنامه
PID ⇒ شناسه
Name ⇒ نام
Status ⇒ وضعیت
Action ⇒ اقدام
Category ⇒ دسته
Class ⇒ نوع
Description ⇒ توضیح
Effect ⇒ اثر
Result ⇒ نتیجه
Target ⇒ هدف
Trigger ⇒ محرک
Started ⇒ شروع
Service ⇒ سرویس
Adapter ⇒ کارت شبکه
Files ⇒ فایل‌ها
On ⇒ روشن
OK ⇒ مجاز
Undo ⇒ واگرد
Refresh ⇒ تازه‌سازی
Set Priority High ⇒ اولویت بالا
Apply High Prio ⇒ اعمال اولویت بالا
Reset Affinity ⇒ بازنشانی هسته‌ها
Pin P-Cores + High I/O ⇒ هسته‌های قوی + دیسک سریع
PATH: ⇒ مسیر:
PID: ⇒ شناسه:
Processes: ⇒ پردازش‌ها:
ROLE: ⇒ نقش:
SELECTED: ⇒ انتخاب‌شده:
Cached: ⇒ حافظه نهان:
Commit: ⇒ تعهد:
Disk: ⇒ دیسک:
Temp: ⇒ دما:
Timer: ⇒ تایمر:
Free of ⇒ آزاد از
GAMING ENGINE ⇒ موتور بازی
GAMING PROFILE, WORKLOAD REDUCTION & AUTO-RESTORATION ⇒ پروفایل بازی، کاهش بار و بازگردانی خودکار
ACTIVE SESSION-OWNED RULES & AUTO-RESTORATION ⇒ قوانین فعال و بازگردانی خودکار
e.g. cs2.exe or Valorant-Win64-Shipping.exe ⇒ مثلاً cs2.exe
GPU TELEMETRY ⇒ وضعیت گرافیک
Real NVIDIA / PDH GPU load ⇒ بار واقعی گرافیک
GRAPHICS HARDWARE ⇒ سخت‌افزار گرافیک
GPU DRIVER TWEAKS & MSI MODE TOOL V2 (PCIe INTERRUPT AFFINITY) ⇒ تنظیمات درایور گرافیک و حالت MSI
Apply GPU Profile ⇒ اعمال پروفایل گرافیک
Restore GPU ⇒ بازگردانی گرافیک
Max FPS Driver Profile (NVIDIA/AMD/Intel) ⇒ پروفایل حداکثر FPS درایور
HAGS (Hardware GPU Scheduling) ⇒ زمان‌بندی سخت‌افزاری گرافیک (HAGS)
Disable MPO (Fix DX12 Stutter) ⇒ خاموش‌کردن MPO (رفع پرش تصویر)
Auto-Optimize PCIe MSI Mode ⇒ بهینه‌سازی خودکار MSI
Toggle Selected MSI ⇒ تغییر MSI انتخاب‌شده
MSI ON ⇒ MSI روشن
Interrupt Priority ⇒ اولویت وقفه
PCIe Hardware Device ⇒ دستگاه PCIe
Registry PCI Instance ⇒ نمونه رجیستری PCI
Protect games & manage PCIe interrupts ⇒ محافظت از بازی‌ها و مدیریت وقفه‌ها
REVERSIBLE GAMING REGISTRY & BCD PRESETS ⇒ تنظیمات برگشت‌پذیر بازی
GAMEHIGHPRIORITY.REG & ADOBE PROFILE ⇒ اولویت بالای بازی و پروفایل ادوبی
Apply Registry & BCD ⇒ اعمال تنظیمات
Restore Registry & BCD ⇒ بازگردانی تنظیمات
Include BCD boot timers (disabledynamictick, tscsyncpolicy) ⇒ شامل تایمرهای بوت (BCD)
Tighten frame pacing for active session ⇒ بهبود پایداری فریم در بازی
VisualFX Best Performance + Game Mode/HAGS ⇒ جلوه‌های سبک + حالت بازی ویندوز
Adobe High Performance + Cache Clean ⇒ پرقدرت‌سازی ادوبی + پاک‌سازی کش
MMCSS Games (GPU Priority 8), Win32PrioritySeparation=0x26, GameDVR capture off, MenuShowDelay=0. ⇒ تنظیمات زمان‌بندی چندرسانه‌ای برای بازی، خاموش‌کردن ضبط پس‌زمینه و حذف تأخیر منو.
Mouse 1:1 Raw Input + Audio Ducking Off ⇒ ماوس دقیق ۱ به ۱ + خاموش‌کردن کم‌شدن صدا
SvcHost Merge Tweaks ⇒ ادغام سرویس‌ها
Apply Win/Control ⇒ اعمال تنظیمات
Restore Win ⇒ بازگردانی
TIMER RESOLUTION & CORE PARKING ⇒ تایمر و هسته‌های خوابیده
KERNEL TIMER RESOLUTION ⇒ دقت تایمر هسته
KERNEL TIMER ⇒ تایمر هسته
KERNEL LATENCY ⇒ تأخیر هسته
Lock 0.50 ms Timer ⇒ قفل تایمر ۰٫۵ میلی‌ثانیه
⏱ Lock 0.50 ms ⇒ ⏱ قفل ۰٫۵ میلی‌ثانیه
⏱ Lock 1.00 ms ⇒ ⏱ قفل ۱ میلی‌ثانیه
↩ Release Timer ⇒ ↩ آزادکردن تایمر
↩ Restore Core Parking ⇒ ↩ بازگردانی هسته‌ها
🚀 Unpark Cores (AC 100%) ⇒ 🚀 بیدارکردن هسته‌ها
0.50ms lock optional for games ⇒ قفل ۰٫۵ میلی‌ثانیه برای بازی‌ها (اختیاری)
Dynamic Windows 11 clock or session lock ⇒ ساعت پویای ویندوز یا قفل نشست
Toggle Memory Compression ⇒ روشن/خاموش فشرده‌سازی حافظه
PRIVACY, TELEMETRY & WINDOWS SETTINGS ⇒ حریم خصوصی و تنظیمات ویندوز
Apply Privacy Suite ⇒ اعمال تنظیمات حریم خصوصی
Restore Privacy ⇒ بازگردانی حریم خصوصی
Disable Advertising ID & Activity History ⇒ خاموش‌کردن شناسه تبلیغاتی و تاریخچه فعالیت
Disable Bing Search & Silent Suggested Apps ⇒ خاموش‌کردن جستجوی بینگ و برنامه‌های پیشنهادی
Disable Copilot & Recall Snapshots ⇒ خاموش‌کردن Copilot و Recall
REVERSIBLE APPX DEBLOAT & WINDOWS UPDATE POLICY ⇒ حذف برنامه‌های اضافه و سیاست آپدیت (برگشت‌پذیر)
Scan Appx Bloat ⇒ جستجوی برنامه‌های اضافه
Remove Checked ⇒ حذف تیک‌خورده‌ها
Appx Package ⇒ بسته برنامه
Pause Update ⇒ توقف آپدیت
Restore Update ⇒ بازگردانی آپدیت
Windows Update & Prefetch ⇒ آپدیت ویندوز و پیش‌بارگذاری
SUPPORTED WINDOWS SERVICES CONTROL ⇒ مدیریت سرویس‌های ویندوز
Restore Services ⇒ بازگردانی سرویس‌ها
Export .reg ⇒ خروجی .reg
SAFETY CHECKPOINT & REVERSIBLE OPTIMIZATION BACKUP ⇒ نقطه ایمن و پشتیبان بازگردانی
↩ Rollback All Backed-Up Tweaks ⇒ ↩ بازگردانی همه تغییرات
🛡 Create System Restore Point ⇒ 🛡 ساخت نقطه بازیابی سیستم
TEMPORARY FILE CLEANUP & BREAKDOWN ⇒ پاک‌سازی فایل‌های موقت
Run Safe Cleanup ⇒ پاک‌سازی امن
Recycle Bin ⇒ سطل زباله
Shader Caches (DX/NVIDIA/AMD) ⇒ کش شیدر (DX/NVIDIA/AMD)
STORAGE OVERVIEW ⇒ وضعیت فضای ذخیره‌سازی
GUIDED PERFORMANCE ASSISTANT ⇒ دستیار هوشمند عملکرد
NETWORK OPTIMIZATION, DNS & TCP STACK ⇒ بهینه‌سازی شبکه، DNS و TCP
NETWORK STACK ⇒ پشته شبکه
NETWORK THROUGHPUT ⇒ سرعت شبکه
Live active IPv4 RX/TX rates ⇒ سرعت لحظه‌ای دریافت و ارسال
THROUGHPUT ACTIVITY SCALE (0–10 MB/s) ⇒ مقیاس فعالیت شبکه (۰ تا ۱۰ مگابایت بر ثانیه)
LIVE PING LATENCY ⇒ تأخیر زنده (پینگ)
Ping 1.1.1.1 ⇒ پینگ 1.1.1.1
Target: 1.1.1.1 Cloudflare ICMP ⇒ مقصد: 1.1.1.1 (کلودفلر)
Apply DNS & Nagle Off ⇒ اعمال DNS و خاموش‌کردن Nagle
Restore DNS ⇒ بازگردانی DNS
Apply TCP Stack (RSC=Off, ECN=Off, RSS=On) ⇒ اعمال تنظیمات TCP
Restore TCP Stack ⇒ بازگردانی TCP
Flush DNS & Reset Winsock ⇒ پاک‌کردن DNS و بازنشانی Winsock
🌐 Flush DNS + Reset ARP & Winsock ⇒ 🌐 پاک‌کردن DNS و بازنشانی شبکه
Clear DNS resolver & ARP neighbor table ⇒ پاک‌کردن حافظه DNS و ARP
🎮 Launch DirectX Diagnostics (dxdiag) ⇒ 🎮 ابزار تشخیص DirectX
📊 Launch Resource Monitor (resmon) ⇒ 📊 مانیتور منابع ویندوز
🔄 Restart Windows Explorer & Taskbar ⇒ 🔄 راه‌اندازی مجدد اکسپلورر و نوار وظیفه
🩺 Windows Image Health Check (DISM /CheckHealth) ⇒ 🩺 بررسی سلامت ویندوز (DISM)
STUDIO INTERFACE PREFERENCES & ACCESSIBILITY ⇒ تنظیمات ظاهر و دسترسی
OBSIDIAN X Dark Theme (Toggle off for High-Contrast Light) ⇒ تم تیره (برای حالت روشن خاموش کنید)
Compact Layout Density (Tighter cards and table row spacing) ⇒ چیدمان فشرده (کارت‌ها و ردیف‌های کوچک‌تر)
Reduced Motion Accessibility (Disable UI transition animations) ⇒ کاهش حرکت (خاموش‌کردن انیمیشن‌ها)
Adaptive UI pause when minimized ⇒ توقف رسم نمودار هنگام کوچک‌شدن پنجره
Monitoring Refresh Interval (ms): ⇒ فاصله به‌روزرسانی (میلی‌ثانیه):
TELEMETRY CADENCE ⇒ سرعت به‌روزرسانی
Reset Interface Preferences ⇒ بازنشانی تنظیمات ظاهر
UTC ⇒ ساعت
";
}
