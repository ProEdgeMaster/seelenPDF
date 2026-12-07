using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Dedicated Profile Options window (Mica, integrated title bar, DPI-aware size),
/// accessible from the Tray menu and from Print Preferences.
/// </summary>
internal sealed partial class ProfilesWindow : Window
{
    private readonly ProfilesPage _page;
    private bool _allowClose;
    private bool _confirming;

    public ProfilesWindow(Action? onClosed = null)
    {
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        _page = new ProfilesPage(() => { _allowClose = true; Close(); }, () => WindowNative.GetWindowHandle(this));
        Content = _page;
        SetTitleBar(_page.DragRegion);
        TitleBarInsets.Apply(this, _page.DragRegion);
        Title = Res.Get("ProfilesWindowTitle");

        var hwnd = WindowNative.GetWindowHandle(this);
        SettingsWindow.SizeForDisplay(AppWindow, hwnd, widthDip: 880, heightDip: 600);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: false);
        AppWindow.Closing += (sender, args) =>
        {
            if (_allowClose || !_page.IsDirty) return;
            args.Cancel = true;
            _ = ConfirmThenCloseAsync();
        };
        Closed += (_, _) => onClosed?.Invoke();

        Activate();
        SetForegroundWindow(hwnd);
    }

    private async Task ConfirmThenCloseAsync()
    {
        if (_confirming) return;
        _confirming = true;
        try
        {
            if (await _page.ConfirmDiscardAsync())
            {
                _allowClose = true;
                Close();
            }
        }
        finally
        {
            _confirming = false;
        }
    }

    public void ShowAndActivate()
    {
        Activate();
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);
}
