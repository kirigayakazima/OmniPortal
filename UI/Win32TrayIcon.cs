using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace OmniPortal.UI;

/// <summary>
/// Pure Win32 Shell_NotifyIconW tray host (0 WinForms DLL overhead):
/// - Left-click: toggles Twinkle-Tray/G-Helper style Quick Flyout
/// - Middle-click: instant Game Mode toggle
/// - Right-click: native Win32 context menu
/// </summary>
internal sealed class Win32TrayIcon : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 42;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MBUTTONUP = 0x0208;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;

    private const int CMD_OPEN_DASHBOARD = 1001;
    private const int CMD_OPEN_FLYOUT = 1002;
    private const int CMD_TOGGLE_MODE = 1003;
    private const int CMD_CLEAN_MEM = 1004;
    private const int CMD_EXIT = 1005;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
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
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hWnd, uint message, uint action, IntPtr pChangeFilterStruct);

    private const uint MSGFLT_ALLOW = 1;

    private readonly HwndSource _msgWindow;
    private readonly uint _wmTaskbarCreated;
    private readonly IntPtr _hIconNormal;
    private readonly IntPtr _hIconGame;
    private bool _visible;
    private bool _inGameMode;
    private string _tooltip = "OmniPortal · 全能性能与屏幕门户";
    private bool _disposed;

    public event Action<int, int>? FlyoutRequested;
    public event Action? OpenDashboardRequested;
    public event Action? ToggleModeRequested;
    public event Action? CleanMemoryRequested;
    public event Action? ExitRequested;

    public Win32TrayIcon()
    {
        _hIconNormal = NativeWindowHelper.CreateTrayHIcon(false);
        _hIconGame = NativeWindowHelper.CreateTrayHIcon(true);

        var p = new HwndSourceParameters("OmniPortalTrayHost")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };
        _msgWindow = new HwndSource(p);
        _msgWindow.AddHook(WndProc);
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        if (_wmTaskbarCreated != 0)
        {
            // Allow TaskbarCreated from non-elevated explorer.exe when OmniPortal runs as Admin (UIPI)
            try { ChangeWindowMessageFilterEx(_msgWindow.Handle, _wmTaskbarCreated, MSGFLT_ALLOW, IntPtr.Zero); } catch { }
        }
    }

    public bool IsVisible => _visible;

    public void Show(string? balloonTitle = null, string? balloonText = null)
    {
        if (_disposed) return;
        var nid = CreateData(NIF_MESSAGE | NIF_ICON | NIF_TIP | (balloonText != null ? NIF_INFO : 0u));
        if (balloonTitle != null) nid.szInfoTitle = Truncate(balloonTitle, 63);
        if (balloonText != null) nid.szInfo = Truncate(balloonText, 255);
        nid.dwInfoFlags = 1;

        Shell_NotifyIconW(_visible ? NIM_MODIFY : NIM_ADD, ref nid);
        _visible = true;
    }

    public void Hide()
    {
        if (!_visible || _disposed) return;
        var nid = CreateData(0);
        Shell_NotifyIconW(NIM_DELETE, ref nid);
        _visible = false;
    }

    public void UpdateState(bool inGameMode, string tooltip)
    {
        _inGameMode = inGameMode;
        _tooltip = Truncate(tooltip, 127);
        if (!_visible || _disposed) return;
        var nid = CreateData(NIF_ICON | NIF_TIP);
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    public void ShowBalloon(string title, string text)
    {
        if (!_visible || _disposed) return;
        var nid = CreateData(NIF_INFO);
        nid.szInfoTitle = Truncate(title, 63);
        nid.szInfo = Truncate(text, 255);
        nid.dwInfoFlags = 1;
        Shell_NotifyIconW(NIM_MODIFY, ref nid);
    }

    private NOTIFYICONDATA CreateData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _msgWindow.Handle,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _inGameMode ? _hIconGame : _hIconNormal,
        szTip = _tooltip,
        szInfo = "",
        szInfoTitle = ""
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_wmTaskbarCreated != 0 && msg == (int)_wmTaskbarCreated)
        {
            // explorer.exe restarted -> re-register tray icon automatically!
            if (_visible && !_disposed)
            {
                _visible = false;
                Show();
            }
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WM_TRAYICON)
        {
            int ev = lParam.ToInt32() & 0xFFFF;
            if (ev == WM_LBUTTONUP)
            {
                GetCursorPos(out var pt);
                FlyoutRequested?.Invoke(pt.X, pt.Y);
                handled = true;
            }
            else if (ev == WM_MBUTTONUP)
            {
                ToggleModeRequested?.Invoke();
                handled = true;
            }
            else if (ev == WM_RBUTTONUP)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        IntPtr menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            GetCursorPos(out var pt);
            AppendMenuW(menu, MF_STRING, CMD_OPEN_DASHBOARD, "打开完整主控制台");
            AppendMenuW(menu, MF_STRING, CMD_OPEN_FLYOUT, "快捷屏幕亮度与模式悬浮窗");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, CMD_TOGGLE_MODE, _inGameMode ? "恢复日常模式" : "开启游戏模式");
            AppendMenuW(menu, MF_STRING, CMD_CLEAN_MEM, "深度清理内存");
            AppendMenuW(menu, MF_SEPARATOR, 0, null);
            AppendMenuW(menu, MF_STRING, CMD_EXIT, "彻底退出（零残留）");

            SetForegroundWindow(_msgWindow.Handle);
            uint cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, _msgWindow.Handle, IntPtr.Zero);
            PostMessageW(_msgWindow.Handle, 0, IntPtr.Zero, IntPtr.Zero);

            switch (cmd)
            {
                case CMD_OPEN_DASHBOARD: OpenDashboardRequested?.Invoke(); break;
                case CMD_OPEN_FLYOUT: FlyoutRequested?.Invoke(pt.X, pt.Y); break;
                case CMD_TOGGLE_MODE: ToggleModeRequested?.Invoke(); break;
                case CMD_CLEAN_MEM: CleanMemoryRequested?.Invoke(); break;
                case CMD_EXIT: ExitRequested?.Invoke(); break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];

    public void Dispose()
    {
        if (_disposed) return;
        Hide();
        _disposed = true;
        _msgWindow.RemoveHook(WndProc);
        _msgWindow.Dispose();
        NativeWindowHelper.FreeHIcon(_hIconNormal);
        NativeWindowHelper.FreeHIcon(_hIconGame);
    }
}
