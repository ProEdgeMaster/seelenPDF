using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Accessible WCAG 2.2 AA landing Hub window shown when the app is launched directly.
/// Routes the user cleanly to Application Options (SettingsWindow) or Profile Options (ProfilesWindow).
/// </summary>
internal sealed partial class HubWindow : Window
{
    private readonly HubPage _page;

    public HubWindow(Action openAppSettings, Action openProfiles, Action? onClosed = null)
    {
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        _page = new HubPage(openAppSettings, openProfiles);
        Content = _page;
        SetTitleBar(_page.DragRegion);
        TitleBarInsets.Apply(this, _page.DragRegion);
        Title = Res.Get("HubWindowTitle");

        var hwnd = WindowNative.GetWindowHandle(this);
        SettingsWindow.SizeForDisplay(AppWindow, hwnd, widthDip: 560, heightDip: 410);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsMinimizable = true;
        }
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: false);
        Closed += (_, _) => onClosed?.Invoke();
    }

    public void RefreshStatus() => _page.RefreshPrinterStatus();

    public void ShowAndActivate()
    {
        _page.RefreshPrinterStatus();
        Activate();
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hWnd);
}
