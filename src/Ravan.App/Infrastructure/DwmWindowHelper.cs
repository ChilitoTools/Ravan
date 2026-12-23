using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace Ravan.App.Infrastructure;

/// <summary>
/// Synchronizes native Windows 11 DWM window chrome attributes (dark mode, rounded corners,
/// crisp studio border tint) without affecting DPI or WPF RTL FlowDirection transforms.
/// </summary>
public static class DwmWindowHelper
{
    private const int DWMWA_USE_IMMERSIVE_DARK_MODE = 20;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_ROUND = 2;

    public static void ApplyWindowStyling(Window window, bool isDark)
    {
        try
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            var darkValue = isDark ? 1 : 0;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMERSIVE_DARK_MODE, ref darkValue, sizeof(int));

            var cornerValue = DWMWCP_ROUND;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref cornerValue, sizeof(int));

            // COLORREF is 0x00BBGGRR
            var borderColorRef = isDark ? 0x004A2E1E : 0x00E5D7C6;
            _ = DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref borderColorRef, sizeof(int));
        }
        catch
        {
            // Ignore cleanly on older Windows builds that omit DWM attributes
        }
    }

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);
}
