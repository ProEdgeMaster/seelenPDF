using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Dedicated Application Options window (Theme, UI Language, Always-on-Top, Log Rotation, and Virtual Printers),
/// opened from the Hub or Tray menu.
/// </summary>
internal sealed partial class AppOptionsWindow : Window
{
    private readonly AppOptionsViewModel _vm;
    private readonly AppOptionsPage _page;
    private bool _allowClose;
    private bool _confirming;

    public AppOptionsWindow(Action? onClosed = null)
    {
        _vm = new AppOptionsViewModel();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        _page = new AppOptionsPage(_vm);
        Content = _page;
        SetTitleBar(_page.DragRegion);
        TitleBarInsets.Apply(this, _page.DragRegion);
        Title = Res.Get("AppOptionsWindowTitle");

        var hwnd = WindowNative.GetWindowHandle(this);
        SettingsWindow.SizeForDisplay(AppWindow, hwnd, widthDip: 540, heightDip: 700);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsMinimizable = true;
        }
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: false);
        _vm.CloseRequested += (_, _) => { _allowClose = true; Close(); };
        AppWindow.Closing += (sender, args) =>
        {
            if (_allowClose || !_vm.IsDirty) return;
            args.Cancel = true;
            _ = ConfirmThenCloseAsync();
        };
        Closed += (_, _) =>
        {
            _vm.Dispose();
            onClosed?.Invoke();
        };
    }

    public void ShowAndActivate()
    {
        _vm.RefreshVirtualPrinters();
        Activate();
        SetForegroundWindow(WindowNative.GetWindowHandle(this));
    }

    private async Task ConfirmThenCloseAsync()
    {
        if (_confirming) return;
        _confirming = true;
        try
        {
            if (_vm.ConfirmDiscard is not null && await _vm.ConfirmDiscard())
            {
                _allowClose = true;
                Close();
            }
        }
        finally { _confirming = false; }
    }

    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hWnd);
}
