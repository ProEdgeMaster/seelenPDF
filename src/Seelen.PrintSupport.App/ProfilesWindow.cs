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
    private const int GwlHwndParent = -8;
    private const int SwRestore = 9;

    private readonly ProfilesPage _page;
    private bool _allowClose;
    private bool _confirming;

    public ProfilesWindow(Action? onClosed = null, nint ownerHwnd = 0)
    {
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        _page = new ProfilesPage(() => { _allowClose = true; Close(); }, () => WindowNative.GetWindowHandle(this));
        Content = _page;
        SetTitleBar(_page.DragRegion);
        TitleBarInsets.Apply(this, _page.DragRegion);
        Title = Res.Get("ProfilesWindowTitle");

        var hwnd = WindowNative.GetWindowHandle(this);
        if (ownerHwnd != 0)
            SetWindowLongPtr(hwnd, GwlHwndParent, ownerHwnd);

        SettingsWindow.SizeForDisplay(AppWindow, hwnd, widthDip: 880, heightDip: 600);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        // Inherit AlwaysOnTop eligibility when owned by Print Preferences so it never opens behind it.
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: ownerHwnd != 0);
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
        var hwnd = WindowNative.GetWindowHandle(this);
        ShowWindow(hwnd, SwRestore);
        Activate();
        SetForegroundWindow(hwnd);
    }

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int nCmdShow);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);
}
