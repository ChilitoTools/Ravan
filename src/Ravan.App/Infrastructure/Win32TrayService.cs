using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Ravan.Core.Interop;
using Ravan.Core.Profiles;

namespace Ravan.App.Infrastructure;

/// <summary>
/// Pure Win32 system tray icon and context menu (Shell_NotifyIconW + TrackPopupMenuEx)
/// plus WM_POWERBROADCAST listener attached to MainWindow's HwndSource.
/// Zero Windows.Forms assembly dependency.
/// </summary>
public sealed class Win32TrayService : IDisposable
{
    private const int WM_APP_TRAY = 0x8000 + 42;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_CHECKED = 0x00000008;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;

    private const uint CmdShowWindow = 1001;
    private const uint CmdProfileEveryday = 1002;
    private const uint CmdProfileGaming = 1003;
    private const uint CmdProfileBattery = 1004;
    private const uint CmdTogglePause = 1005;
    private const uint CmdStopAndRestore = 1006;
    private const uint CmdExitApp = 1007;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    private readonly Window _window;
    private readonly Func<RavanProfileKind> _getActiveProfile;
    private readonly Func<bool> _getIsPaused;
    private readonly Action _onShowDashboard;
    private readonly Action<RavanProfileKind> _onSelectProfile;
    private readonly Action _onTogglePause;
    private readonly Action _onStopAndRestore;
    private readonly Action _onPowerStatusChanged;
    private readonly Action _onExitApplication;

    private HwndSource? _hwndSource;
    private NOTIFYICONDATAW _nid;
    private bool _iconAdded;
    private bool _disposed;

    public Win32TrayService(
        Window window,
        Func<RavanProfileKind> getActiveProfile,
        Func<bool> getIsPaused,
        Action onShowDashboard,
        Action<RavanProfileKind> onSelectProfile,
        Action onTogglePause,
        Action onStopAndRestore,
        Action onPowerStatusChanged,
        Action onExitApplication)
    {
        _window = window;
        _getActiveProfile = getActiveProfile;
        _getIsPaused = getIsPaused;
        _onShowDashboard = onShowDashboard;
        _onSelectProfile = onSelectProfile;
        _onTogglePause = onTogglePause;
        _onStopAndRestore = onStopAndRestore;
        _onPowerStatusChanged = onPowerStatusChanged;
        _onExitApplication = onExitApplication;
    }

    public void Attach()
    {
        var helper = new WindowInteropHelper(_window);
        if (helper.Handle == IntPtr.Zero)
        {
            return;
        }

        _hwndSource = HwndSource.FromHwnd(helper.Handle);
        _hwndSource?.AddHook(WndProc);

        var hIcon = LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION
        _nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = helper.Handle,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_APP_TRAY,
            hIcon = hIcon,
            szTip = "Ravan — Performance Monitor & Targeted Optimizer",
            szInfo = "",
            szInfoTitle = ""
        };

        _iconAdded = Shell_NotifyIconW(NIM_ADD, ref _nid);
    }

    public void UpdateTooltip(string tooltip)
    {
        if (!_iconAdded || _disposed)
        {
            return;
        }

        _nid.szTip = tooltip.Length > 120 ? tooltip[..120] : tooltip;
        _ = Shell_NotifyIconW(NIM_MODIFY, ref _nid);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_POWERBROADCAST &&
            wParam.ToInt32() == NativeMethods.PBT_APMPOWERSTATUSCHANGE)
        {
            _onPowerStatusChanged();
        }
        else if (msg == WM_APP_TRAY)
        {
            var mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONDBLCLK)
            {
                _onShowDashboard();
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                ShowTrayContextMenu(hwnd);
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowTrayContextMenu(IntPtr hwnd)
    {
        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            var profile = _getActiveProfile();
            var paused = _getIsPaused();

            _ = AppendMenuW(hMenu, MF_STRING, CmdShowWindow, "Open Ravan Dashboard");
            _ = AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            _ = AppendMenuW(hMenu, MF_STRING | (profile == RavanProfileKind.Everyday ? MF_CHECKED : 0), CmdProfileEveryday, "Profile: Everyday (Advisory / Accepted Rules)");
            _ = AppendMenuW(hMenu, MF_STRING | (profile == RavanProfileKind.Gaming ? MF_CHECKED : 0), CmdProfileGaming, "Profile: Gaming");
            _ = AppendMenuW(hMenu, MF_STRING | (profile == RavanProfileKind.Battery ? MF_CHECKED : 0), CmdProfileBattery, "Profile: Battery");
            _ = AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            _ = AppendMenuW(hMenu, MF_STRING, CmdTogglePause, paused ? "Resume Optimizations" : "Pause Optimizations (15 min)");
            _ = AppendMenuW(hMenu, MF_STRING, CmdStopAndRestore, "Stop rules and restore settings");
            _ = AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            _ = AppendMenuW(hMenu, MF_STRING, CmdExitApp, "Exit Ravan (Restore Owned Settings)");

            GetCursorPos(out var pt);
            SetForegroundWindow(hwnd);
            var selected = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, hwnd, IntPtr.Zero);

            switch (selected)
            {
                case CmdShowWindow:
                    _onShowDashboard();
                    break;
                case CmdProfileEveryday:
                    _onSelectProfile(RavanProfileKind.Everyday);
                    break;
                case CmdProfileGaming:
                    _onSelectProfile(RavanProfileKind.Gaming);
                    break;
                case CmdProfileBattery:
                    _onSelectProfile(RavanProfileKind.Battery);
                    break;
                case CmdTogglePause:
                    _onTogglePause();
                    break;
                case CmdStopAndRestore:
                    _onStopAndRestore();
                    break;
                case CmdExitApp:
                    _onExitApplication();
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwndSource is not null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource = null;
        }

        if (_iconAdded)
        {
            _ = Shell_NotifyIconW(NIM_DELETE, ref _nid);
            _iconAdded = false;
        }
    }
}
