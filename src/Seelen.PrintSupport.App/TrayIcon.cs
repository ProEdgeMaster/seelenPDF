using System.Runtime.InteropServices;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Notification-area icon (Shell_NotifyIcon) with a context menu. Must be created on the UI thread:
/// WinUI's message loop then delivers the callback messages to the hidden message-only window.
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    private const uint WmApp = 0x8000;
    private const uint WmTray = WmApp + 1;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint WmNull = 0;
    private const uint NimAdd = 0, NimDelete = 2, NimSetVersion = 4;
    private const uint NifMessage = 1, NifIcon = 2, NifTip = 4;
    private const uint MfString = 0, MfGrayed = 1, MfSeparator = 0x800;
    private const uint TpmReturnCmd = 0x100, TpmRightButton = 2;
    private const int SiidPrinter = 16;
    private const uint ShgsiIcon = 0x100, ShgsiSmallIcon = 1;
    private static readonly nint HwndMessage = -3;

    private const int CmdOpen = 1, CmdFolder = 2, CmdExit = 3, CmdProfiles = 4, CmdHub = 5, CmdAppOptions = 6;

    private readonly WndProc _proc; // kept alive for the native window
    private readonly string _className = "SeelenPrintSupportTray_" + Guid.NewGuid().ToString("N");
    private readonly string _tip;
    private nint _hwnd, _icon;
    private uint _taskbarCreated;
    private bool _disposed;

    public event Action? OpenRequested;
    public event Action? HubRequested;
    public event Action? ProfilesRequested;
    public event Action? AppOptionsRequested;
    public event Action? OpenFolderRequested;
    public event Action? ExitRequested;

    /// <summary>The "open folder of last PDF" item is greyed out while this is false.</summary>
    public Func<bool> HasLastDocument { get; set; } = () => false;

    public TrayIcon(string tooltip)
    {
        _tip = tooltip;
        _proc = HandleMessage;
        var wc = new WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = GetModuleHandle(null),
            lpszClassName = _className,
        };
        if (RegisterClassEx(ref wc) == 0) throw new InvalidOperationException("RegisterClassEx failed: " + Marshal.GetLastWin32Error());
        _hwnd = CreateWindowEx(0, _className, "Seelen tray", 0, 0, 0, 0, 0, HwndMessage, 0, wc.hInstance, 0);
        if (_hwnd == 0)
        {
            var err = Marshal.GetLastWin32Error();
            UnregisterClass(_className, wc.hInstance);
            throw new InvalidOperationException("CreateWindowEx failed: " + err);
        }

        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        var info = new StockIconInfo { cbSize = (uint)Marshal.SizeOf<StockIconInfo>() };
        if (SHGetStockIconInfo(SiidPrinter, ShgsiIcon | ShgsiSmallIcon, ref info) == 0) _icon = info.hIcon;
        AddIcon();
    }

    private void AddIcon()
    {
        var data = NewData();
        data.uFlags = NifMessage | NifIcon | NifTip;
        data.uCallbackMessage = WmTray;
        data.hIcon = _icon;
        data.szTip = _tip;
        Shell_NotifyIcon(NimAdd, ref data);
        data.uTimeoutOrVersion = 4; // NOTIFYICON_VERSION_4
        Shell_NotifyIcon(NimSetVersion, ref data);
    }

    private NotifyIconData NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
        hWnd = _hwnd,
        uID = 1,
    };

    private nint HandleMessage(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == _taskbarCreated && _taskbarCreated != 0) { AddIcon(); return 0; } // Explorer restarted
        if (msg == WmTray)
        {
            // With NOTIFYICON_VERSION_4 the mouse message is in the low word of lParam.
            var ev = (uint)((long)lParam & 0xFFFF);
            if (ev == WmLButtonUp) OpenRequested?.Invoke();
            else if (ev == WmRButtonUp || ev == WmContextMenu) ShowMenu();
            return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, MfString, CmdHub, Res.Get("TrayHub"));
            AppendMenu(menu, MfString, CmdOpen, Res.Get("TrayOpen"));
            AppendMenu(menu, MfString, CmdProfiles, Res.Get("ProfilesWindowTitle"));
            AppendMenu(menu, MfString, CmdAppOptions, Res.Get("AppOptionsPageTitle.Text"));
            AppendMenu(menu, MfString | (HasLastDocument() ? 0u : MfGrayed), CmdFolder, Res.Get("TrayShowLast"));
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, CmdExit, Res.Get("TrayExit"));

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd); // required so the menu closes when the user clicks elsewhere
            var cmd = TrackPopupMenu(menu, TpmReturnCmd | TpmRightButton, pt.x, pt.y, 0, _hwnd, 0);
            PostMessage(_hwnd, WmNull, 0, 0);
            switch (cmd)
            {
                case CmdHub: HubRequested?.Invoke(); break;
                case CmdOpen: OpenRequested?.Invoke(); break;
                case CmdProfiles: ProfilesRequested?.Invoke(); break;
                case CmdAppOptions: AppOptionsRequested?.Invoke(); break;
                case CmdFolder: OpenFolderRequested?.Invoke(); break;
                case CmdExit: ExitRequested?.Invoke(); break;
            }
        }
        finally { DestroyMenu(menu); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = NewData();
        Shell_NotifyIcon(NimDelete, ref data);
        if (_icon != 0) DestroyIcon(_icon);
        if (_hwnd != 0) DestroyWindow(_hwnd);
        UnregisterClass(_className, GetModuleHandle(null));
        _hwnd = 0;
    }

    private delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StockIconInfo
    {
        public uint cbSize;
        public nint hIcon;
        public int iSysImageIndex, iIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szPath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int x, y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern ushort RegisterClassEx(ref WndClassEx wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool UnregisterClass(string name, nint hInstance);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern int TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point pt);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll")] private static extern int SHGetStockIconInfo(int siid, uint flags, ref StockIconInfo info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
}
