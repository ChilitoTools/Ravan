<div align="center">

# روان — Ravan

**بهینه‌ساز کلاسیک، فوق‌سبک و پایدار ویندوز ۱۰ و ۱۱ (نسخه ۶۴ بیتی قابل‌حمل)**  
*Classic Matte Black & 18K Gold Windows 10/11 x64 Performance Monitor & Reversible Optimizer*

[![Download Latest Release](https://img.shields.io/badge/Download-Ravan.exe%20(Portable)-D4AF37?style=for-the-badge&logo=windows&logoColor=080706&labelColor=13110E)](https://github.com/ChilitoTools/Ravan/releases/latest)
[![Downloads](https://img.shields.io/github/downloads/ChilitoTools/Ravan/total?style=for-the-badge&color=D4AF37&labelColor=13110E&label=Downloads)](https://github.com/ChilitoTools/Ravan/releases)
[![Stars](https://img.shields.io/github/stars/ChilitoTools/Ravan?style=for-the-badge&color=F0D57B&labelColor=13110E)](https://github.com/ChilitoTools/Ravan/stargazers)
[![CI](https://img.shields.io/github/actions/workflow/status/ChilitoTools/Ravan/ci.yml?branch=main&style=for-the-badge&label=CI&color=D4AF37&labelColor=13110E)](https://github.com/ChilitoTools/Ravan/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10.0%20LTS-13110E?style=for-the-badge&logo=dotnet&logoColor=D4AF37)](https://dotnet.microsoft.com/)
[![License: MIT](https://img.shields.io/badge/License-MIT-D4AF37?style=for-the-badge&labelColor=13110E)](LICENSE)

[**دانلود مستقیم نسخه تک‌فایلی `Ravan.exe`**](https://github.com/ChilitoTools/Ravan/releases/latest) · [**گزارش مشکل / پیشنهاد**](https://github.com/ChilitoTools/Ravan/issues) · [**حمایت از ما (⭐ Star)**](https://github.com/ChilitoTools/Ravan)

</div>

---

## معرفی کوتاه (فارسی)

**روان (Ravan)** یک نرم‌افزار رایگان، متن‌باز و بدون نیاز به نصب برای پایش زنده و بهینه‌سازی **ایمن، ماندگار و قابل بازگردانی** ویندوز ۱۰ و ۱۱ (۶۴ بیتی) است.

- **فقط یک فایل `Ravan.exe` قابل‌حمل:** تمام کتابخانه‌های دات‌نت ۱۰ و فونت فارسی **وزیرمتن** داخل همین یک فایل بسته‌بندی شده‌اند؛ روی هر کامپیوتری با دوبار کلیک و زبان فارسی باز می‌شود.
- **کلید دایره‌ای «بهینه‌سازی کامل» در مرکز صفحه اصلی:** با یک کلیک، رم غیرفعال آزاد می‌شود، پروسس‌ها و سرویس‌های اضافه پس‌زمینه متوقف می‌شوند، فایل‌های موقت پاک می‌شوند، هسته‌های پردازنده بیدار و شبکه بهینه می‌شود — **بدون فشار روی SSD**.
- **محافظ هوشمند برنامه‌های باز (Smart App Shield):** هیچ‌یک از برنامه‌هایی که خودتان باز کرده‌اید یا مینیمایز شده‌اند (مرورگرها، تلگرام، دانلودمنیجر، فتوشاپ/پریمیر، VS Code، پلیرها، VPNها و اپ‌های استور) **هرگز بسته نمی‌شوند**.
- **نگهبان پایدار و دائمی (هر ۳۰ ثانیه):** مانع بالا رفتن دوباره مصرف رم و بازگشت پروسس‌های مزاحم مثل ویجت‌ها و WebView2 اضافی می‌شود.
- **مدیریت کامل برنامه‌های شروع خودکار (Auto-Start) و عیب‌یاب خطاهای ویندوز:** شناسایی و غیرفعال‌سازی از ۷ مسیر مختلف شروع ویندوز + گزارش ساده فارسی خطاها و کرش‌های ۷ روز اخیر.
- **۱۰۰٪ ایمن، آفلاین و قابل بازگردانی:** تمام تغییرات رجیستری و سرویس‌ها پیش از اعمال پشتیبان‌گیری می‌شوند و با دکمه **«توقف و بازگردانی همه‌چیز»** برمی‌گردند. هیچ تبلیغ یا تله‌متری وجود ندارد.

---

## تصاویر برنامه (Screenshots)

<p align="center">
  <img src="docs/screenshots/home-fa.png" alt="Ravan Home — Classic Black & Gold" width="90%" />
</p>

<p align="center">
  <img src="docs/screenshots/startup-fa.png" alt="Universal Auto-Start Manager" width="48%" />
  <img src="docs/screenshots/about-fa.png" alt="About Us & Support Us" width="48%" />
</p>

---

## English Overview

**Ravan** is an evidence-first, free, open-source Windows 10/11 x64 performance monitor and reversible optimizer built with **C#**, **.NET 10 LTS**, **WPF** (DirectWrite ClearType + bundled Vazirmatn font), and documented **Win32 APIs** — shipped as a single standalone portable executable (`Ravan.exe`).

### Key Capabilities
- **Central Circular One-Click Optimizer (`F6`)**: Consolidates safe background bloatware & unneeded telemetry services, performs zero-SSD-thrash 2-pass in-RAM working-set compression (`SetProcessWorkingSetSizeEx(-1,-1)` + `K32EmptyWorkingSet` + Priority-0 cold Standby purge), clears bounded `%TEMP%` files, unlocks balanced cool-idle / full-Turbo CPU power & core unparking, flushes DNS & tunes Nagle (`TCPNoDelay`), and runs a 6-pillar stability check.
- **Smart Open-App Shield**: Uses `EnumWindows`, `EnumChildWindows`, `DwmGetWindowAttribute(DWMWA_CLOAKED)`, and `InternalGetWindowText` to protect every open or minimized desktop window, UWP app hosted inside `ApplicationFrameWindow`, and its parent/child process trees, plus common browsers, messengers, downloaders, creative/dev suites, media players, launchers, and active VPNs.
- **Permanent 30-Second Guard**: Keeps RAM usage low and suppresses respawning overlays/widgets with near-zero CPU and zero SSD I/O.
- **Universal 7-Vector Auto-Start Manager & Event Log Error Diagnostics**: Inspect & toggle HKCU/HKLM Run keys, Startup folders, UWP StartupTasks, non-Microsoft Scheduled Tasks, and third-party boot services; inspect recent `System` & `Application` error/crash logs with plain-language explanations.
- **Gaming Mode, GPU & MSI Mode V2**: Protects active games/anti-cheat/audio/OBS/Discord, provides reversible MMCSS/HAGS/MPO/MSI Mode V2 controls, and automatically restores session rules when the last game exits.
- **Bilingual Persian (RTL) & English (LTR)** with Classic Matte Black & 18K Gold dark theme and Warm Ivory light theme.
- **Zero Telemetry & Full Rollback**: Runs completely offline/local with automatic backup journaling in `%LOCALAPPDATA%\Ravan\tweak-backups.json`.

---

## Build, Test & Publish from Source

```powershell
# Restore & build (Release x64)
dotnet restore Ravan.sln
dotnet build Ravan.sln -c Release

# Run automated unit & live Windows integration tests
dotnet test tests\Ravan.Tests\Ravan.Tests.csproj -c Release

# Publish standalone single-file portable EXE (dist\Ravan.exe)
dotnet publish src\Ravan.App\Ravan.App.csproj -c Release -r win-x64 `
  -p:PublishSingleFile=true `
  -p:SelfContained=true `
  -p:IncludeNativeLibrariesForSelfExtract=true `
  -p:IncludeAllContentForSelfExtract=true `
  -p:EnableCompressionInSingleFile=true `
  -p:DebugType=none `
  -p:DebugSymbols=false `
  -o dist
```

---

## حمایت از ما / Support Us

اگر **روان** برای شما مفید بود، با دادن یک **ستاره (Star ⭐)** در همین صفحه گیت‌هاب و معرفی آن به دوستانتان از ادامه توسعه آن حمایت کنید.

If you find Ravan helpful, please consider giving this repository a **⭐ Star on GitHub** and sharing it with friends!

- **سازنده / Creator:** Ehsan Rad ([@ChilitoTools](https://github.com/ChilitoTools))
- **مخزن رسمی / Repository:** [github.com/ChilitoTools/Ravan](https://github.com/ChilitoTools/Ravan)
- **مجوز انتشار / License:** [MIT License](LICENSE)

---

## مستندات / Documentation
- راهنمای سریع فارسی: [docs/QUICKSTART.fa.md](docs/QUICKSTART.fa.md)
- گزارش بنچمارک و راستی‌آزمایی: [docs/BENCHMARK_REPORT.md](docs/BENCHMARK_REPORT.md)
