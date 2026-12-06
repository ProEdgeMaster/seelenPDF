using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

public sealed partial class SettingsWindow : Window
{
    private const int GwlHwndParent = -8;
    private const int SwRestore = 9;

    private readonly SettingsViewModel _vm;
    private readonly SettingsHost _host;
    private readonly Action? _onClosedCleanup;
    private readonly bool _hideOnClose;
    private bool _allowClose;

    /// <param name="hideOnClose">Resident (tray) mode: the close button only hides the window.</param>
    public SettingsWindow(SettingsViewModel vm, SettingsHost host, Windows.UI.WindowId ownerWindowId = default,
                          Action? onClosedCleanup = null, bool hideOnClose = false)
    {
        _vm = vm;
        _host = host;
        _onClosedCleanup = onClosedCleanup;
        _hideOnClose = hideOnClose;

        SystemBackdrop = new MicaBackdrop();          // follows the system light/dark theme
        ExtendsContentIntoTitleBar = true;
        var page = new SettingsPage(vm);
        Content = page;
        SetTitleBar(page.DragRegion);

        var hwnd = WindowNative.GetWindowHandle(this);
        if (ownerWindowId.Value != 0)
        {
            SetWindowLongPtr(hwnd, GwlHwndParent, (nint)ownerWindowId.Value);
        }

        var appWindow = AppWindow;
        appWindow.Resize(new Windows.Graphics.SizeInt32(480, 700));
        appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (appWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsMinimizable = ownerWindowId.Value == 0;
            if (ownerWindowId.Value != 0) p.IsAlwaysOnTop = true;
        }
        Title = "Seelen Print";
        Closed += OnClosed;
        appWindow.Closing += (sender, args) =>
        {
            if (!_hideOnClose || _allowClose) return;
            args.Cancel = true;
            sender.Hide();
        };
    }

    public bool IsShown => AppWindow.IsVisible;

    /// <summary>Called when the whole app exits so the window really closes.</summary>
    public void AllowClose() => _allowClose = true;

    public void ShowAndActivate()
    {
        AppWindow.Show();
        ActivateForeground();
    }

    public void ActivateForeground()
    {
        Activate();
        var hwnd = WindowNative.GetWindowHandle(this);
        ShowWindow(hwnd, SwRestore);
        SetForegroundWindow(hwnd);
    }

    private void OnClosed(object sender, WindowEventArgs args)
    {
        _vm.Dispose();
        _host.Complete(); // Apply, Cancel and the close button all end here
        _onClosedCleanup?.Invoke();
    }

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int nCmdShow);
}
