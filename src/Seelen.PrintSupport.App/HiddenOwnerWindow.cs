using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>
/// An invisible, taskbar-less window that owns the Save as dialog when no visible window exists,
/// so the dialog is brought to the foreground without leaving anything on screen.
/// </summary>
internal static class HiddenOwnerWindow
{
    private const int GwlExStyle = -20;
    private const nint WsExToolWindow = 0x80, WsExLayered = 0x80000, WsExNoActivate = 0x08000000;
    private const uint LwaAlpha = 2;

    public static Window Create()
    {
        var w = new Window { Title = "Seelen Print" };
        var hwnd = WindowNative.GetWindowHandle(w);

        var app = w.AppWindow;
        app.IsShownInSwitchers = false;
        if (app.Presenter is OverlappedPresenter p)
        {
            p.SetBorderAndTitleBar(false, false);
            p.IsResizable = false;
            p.IsMaximizable = false;
            p.IsMinimizable = false;
        }

        // Centered 1x1 so the common dialog opens in the middle of the screen, then fully transparent.
        var area = DisplayArea.Primary.WorkArea;
        app.MoveAndResize(new Windows.Graphics.RectInt32(area.X + area.Width / 2, area.Y + area.Height / 2, 1, 1));
        var ex = GetWindowLongPtr(hwnd, GwlExStyle);
        SetWindowLongPtr(hwnd, GwlExStyle, ex | WsExToolWindow | WsExLayered);
        SetLayeredWindowAttributes(hwnd, 0, 0, LwaAlpha);

        w.Activate();
        return w;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
}
