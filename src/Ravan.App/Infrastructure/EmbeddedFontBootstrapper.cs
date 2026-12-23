using System.IO;
using System.Windows;
using System.Windows.Media;

namespace Ravan.App.Infrastructure;

/// <summary>
/// Extracts embedded Vazirmatn TrueType weights to %LOCALAPPDATA%\Ravan\Fonts and points
/// dynamic FontFamily resources directly to that filesystem directory so DirectWrite renders
/// crisp Persian &amp; Latin typography reliably inside standalone single-file EXE builds on any PC.
/// </summary>
public static class EmbeddedFontBootstrapper
{
    private static readonly string[] FontFiles =
    {
        "Vazirmatn-Regular.ttf",
        "Vazirmatn-Medium.ttf",
        "Vazirmatn-Bold.ttf"
    };

    private static readonly object SyncLock = new();
    private static FontFamily? _cachedUiFont;
    private static FontFamily? _cachedMonoFont;

    public static string FontsDirectory =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Ravan",
            "Fonts");

    public static void EnsureInitialized(ResourceDictionary resources)
    {
        ArgumentNullException.ThrowIfNull(resources);

        lock (SyncLock)
        {
            if (_cachedUiFont is null || _cachedMonoFont is null)
            {
                try
                {
                    var dir = FontsDirectory;
                    Directory.CreateDirectory(dir);

                    foreach (var fileName in FontFiles)
                    {
                        var targetPath = Path.Combine(dir, fileName);
                        var packUri = new Uri($"pack://application:,,,/Ravan;component/Fonts/{fileName}", UriKind.Absolute);
                        var streamInfo = Application.GetResourceStream(packUri);
                        if (streamInfo?.Stream is null)
                        {
                            continue;
                        }

                        using var src = streamInfo.Stream;
                        var expectedLength = src.CanSeek ? src.Length : -1L;

                        if (File.Exists(targetPath) && expectedLength > 0 && new FileInfo(targetPath).Length == expectedLength)
                        {
                            continue;
                        }

                        using var dst = File.Create(targetPath);
                        src.CopyTo(dst);
                    }

                    var baseUri = new Uri(dir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, UriKind.Absolute);
                    _cachedUiFont = new FontFamily(baseUri, "./#Vazirmatn, Tahoma, Segoe UI");
                    _cachedMonoFont = new FontFamily(baseUri, "./#Vazirmatn, Cascadia Mono, Consolas, Tahoma, Segoe UI");
                }
                catch
                {
                    // Fallback to pack URI if LocalAppData is read-only or unavailable
                    _cachedUiFont = new FontFamily("pack://application:,,,/Ravan;component/Fonts/#Vazirmatn, Tahoma, Segoe UI");
                    _cachedMonoFont = new FontFamily("pack://application:,,,/Ravan;component/Fonts/#Vazirmatn, Cascadia Mono, Consolas, Tahoma, Segoe UI");
                }
            }

            resources["UiFontFamily"] = _cachedUiFont;
            resources["TelemetryMonoFont"] = _cachedMonoFont;
        }
    }
}
