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
        TitleBarInsets.Apply(this, page.DragRegion);

        var hwnd = WindowNative.GetWindowHandle(this);
        page.OwnerHwnd = hwnd;
        if (ownerWindowId.Value != 0)
        {
            SetWindowLongPtr(hwnd, GwlHwndParent, (nint)ownerWindowId.Value);
        }

        var appWindow = AppWindow;
        SizeForDisplay(appWindow, hwnd, widthDip: 520, heightDip: 760);
        appWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        appWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (appWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = ownerWindowId.Value == 0;
            p.IsMinimizable = ownerWindowId.Value == 0;
        }
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: ownerWindowId.Value != 0);
        Title = Res.Get("WindowTitle");
        Closed += OnClosed;
        appWindow.Closing += (sender, args) =>
        {
            if (_hideOnClose && !_allowClose)
            {
                args.Cancel = true;
                sender.Hide();
                return;
            }
            if (_allowClose || _closeConfirmed || !_vm.IsDirty) return;

            // Unapplied edits: ask first, then close for real.
            args.Cancel = true;
            _ = ConfirmThenCloseAsync();
        };
    }

    private bool _closeConfirmed;

    /// <summary>
    /// AppWindow sizes are physical pixels, so a fixed number is tiny on a scaled display (WCAG 1.4.10).
    /// Size in device-independent pixels, never larger than the work area, and centre it there.
    /// </summary>
    internal static void SizeForDisplay(AppWindow appWindow, nint hwnd, int widthDip, int heightDip)
    {
        var scale = Math.Max(96u, GetDpiForWindow(hwnd)) / 96.0;
        var work = DisplayArea.GetFromWindowId(appWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var w = Math.Min((int)(widthDip * scale), work.Width);
        var h = Math.Min((int)(heightDip * scale), work.Height);
        appWindow.MoveAndResize(new Windows.Graphics.RectInt32(
            work.X + (work.Width - w) / 2, work.Y + (work.Height - h) / 2, w, h));
    }

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hWnd);

    private async Task ConfirmThenCloseAsync()
    {
        if (!await _vm.ConfirmDiscardIfDirtyAsync()) return;
        _closeConfirmed = true;
        Close();
    }

    /// <summary>False once the window was really closed (the platform then drops its AppWindow).</summary>
    public bool IsAlive { get { try { return AppWindow is not null; } catch (Exception) { return false; } } }

    public bool IsShown { get { try { return AppWindow is { IsVisible: true }; } catch (Exception) { return false; } } }

    /// <summary>Called when the whole app exits so the window really closes.</summary>
    public void AllowClose() => _allowClose = true;

    public void ShowAndActivate()
    {
        _vm.ReloadProfiles();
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
