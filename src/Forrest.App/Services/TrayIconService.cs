using System.Runtime.InteropServices;

namespace Forrest.App.Services;

/// <summary>
/// Native Win32 system tray icon and context menu service using Shell_NotifyIconW (zero WinForms dependency).
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint WmUser = 0x0400;
    private const uint WmTrayIcon = WmUser + 0x101;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;
    private const uint TpmReturnCmd = 0x0100;
    private const uint TpmRightButton = 0x0002;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private const uint CmdOpenForrest = 1001;
    private const uint CmdToggleDropTarget = 1002;
    private const uint CmdPauseAll = 1003;
    private const uint CmdExit = 1004;

    private readonly string _className;
    private readonly WndProcDelegate _wndProc;
    private readonly uint _wmTaskbarCreated;
    private nint _hwnd;
    private nint _hIcon;
    private string _tooltip = "Forrest Download Manager";
    private bool _added;
    private bool _disposed;

    public TrayIconService(string iconPath)
    {
        _className = $"ForrestDM_TrayWnd_{Guid.NewGuid():N}";
        _wndProc = WindowProc;
        _wmTaskbarCreated = RegisterWindowMessageW("TaskbarCreated");

        CreateMessageWindow();
        LoadTrayIcon(iconPath);
        AddOrUpdateTrayIcon(NimAdd);
    }

    public event EventHandler? ShowMainWindowRequested;
    public event EventHandler? ToggleDropTargetRequested;
    public event EventHandler? PauseAllRequested;
    public event EventHandler? ExitRequested;

    public void UpdateToolTip(string text)
    {
        if (_disposed) return;
        _tooltip = string.IsNullOrWhiteSpace(text)
            ? "Forrest Download Manager"
            : (text.Length > 127 ? text[..127] : text);

        if (_added)
        {
            AddOrUpdateTrayIcon(NimModify);
        }
    }

    private void CreateMessageWindow()
    {
        nint hInstance = GetModuleHandleW(null);
        var wc = new WndClassExW
        {
            cbSize = (uint)Marshal.SizeOf<WndClassExW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = _className
        };

        RegisterClassExW(ref wc);
        _hwnd = CreateWindowExW(
            0,
            _className,
            "ForrestTrayHiddenWindow",
            0,
            0, 0, 0, 0,
            0,
            0,
            hInstance,
            0);
    }

    private void LoadTrayIcon(string iconPath)
    {
        if (!File.Exists(iconPath))
        {
            return;
        }

        int cx = Math.Max(16, GetSystemMetrics(SmCxSmIcon));
        int cy = Math.Max(16, GetSystemMetrics(SmCySmIcon));
        _hIcon = LoadImageW(0, iconPath, ImageIcon, cx, cy, LrLoadFromFile);
    }

    private void AddOrUpdateTrayIcon(uint message)
    {
        if (_hwnd == 0) return;

        var data = new NotifyIconDataW
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NifMessage | NifTip | (_hIcon != 0 ? NifIcon : 0),
            uCallbackMessage = WmTrayIcon,
            hIcon = _hIcon,
            szTip = _tooltip
        };

        if (Shell_NotifyIconW(message, ref data) && message == NimAdd)
        {
            _added = true;
        }
    }

    private nint WindowProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == _wmTaskbarCreated && _wmTaskbarCreated != 0)
        {
            _added = false;
            AddOrUpdateTrayIcon(NimAdd);
            return 0;
        }

        if (msg == WmTrayIcon)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WmLButtonDblClk or WmLButtonUp)
            {
                ShowMainWindowRequested?.Invoke(this, EventArgs.Empty);
            }
            else if (mouseMsg is WmRButtonUp or WmContextMenu)
            {
                ShowContextMenu();
            }

            return 0;
        }

        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0) return;

        try
        {
            AppendMenuW(menu, MfString, CmdOpenForrest, "Open Forrest");
            AppendMenuW(menu, MfString, CmdToggleDropTarget, "Show / Hide Drop Target");
            AppendMenuW(menu, MfString, CmdPauseAll, "Pause All Downloads");
            AppendMenuW(menu, MfSeparator, 0, null);
            AppendMenuW(menu, MfString, CmdExit, "Exit Forrest");

            GetCursorPos(out PointStruct pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(menu, TpmReturnCmd | TpmRightButton, pt.X, pt.Y, _hwnd, 0);

            switch (cmd)
            {
                case CmdOpenForrest:
                    ShowMainWindowRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CmdToggleDropTarget:
                    ToggleDropTargetRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CmdPauseAll:
                    PauseAllRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CmdExit:
                    ExitRequested?.Invoke(this, EventArgs.Empty);
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_added && _hwnd != 0)
        {
            var data = new NotifyIconDataW
            {
                cbSize = (uint)Marshal.SizeOf<NotifyIconDataW>(),
                hWnd = _hwnd,
                uID = 1
            };
            Shell_NotifyIconW(NimDelete, ref data);
            _added = false;
        }

        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        if (_hIcon != 0)
        {
            DestroyIcon(_hIcon);
            _hIcon = 0;
        }

        UnregisterClassW(_className, GetModuleHandleW(null));
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassExW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconDataW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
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
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct
    {
        public int X;
        public int Y;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassExW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(
        uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle,
        int x, int y, int nWidth, int nHeight,
        nint hWndParent, nint hMenu, nint hInstance, nint lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint uMsg, nuint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint LoadImageW(nint hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint hIcon);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconDataW lpData);

    [DllImport("user32.dll")]
    private static extern nint CreatePopupMenu();

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(nint hMenu);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenuEx(nint hMenu, uint uFlags, int x, int y, nint hwnd, nint lptpm);
}
