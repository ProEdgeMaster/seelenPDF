using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Seelen.PrintSupport.Core.Workflow;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Always-on-top Mica window showing honest per-stage processing progress and an always-visible Cancel action.
/// </summary>
internal sealed partial class ProgressWindow : Window
{
    private readonly ProgressPage _page;
    private readonly Action _onCancel;
    private bool _programmaticClose;
    private bool _canceled;
    private bool _closed;

    public ProgressWindow(Action onCancel)
    {
        _onCancel = onCancel;
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        _page = new ProgressPage(TriggerCancel);
        Content = _page;
        SetTitleBar(_page.DragRegion);
        TitleBarInsets.Apply(this, _page.DragRegion);
        Title = Res.Get("ProgressWindowTitle");

        var hwnd = WindowNative.GetWindowHandle(this);
        SettingsWindow.SizeForDisplay(AppWindow, hwnd, widthDip: 440, heightDip: 220);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.IsMaximizable = false;
            p.IsMinimizable = false;
        }
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: true);
        AppWindow.Closing += (_, _) =>
        {
            if (!_programmaticClose)
                TriggerCancel();
            _closed = true;
        };

        Activate();
        SetForegroundWindow(hwnd);
    }

    public void Update(JobProgress progress)
    {
        if (_closed) return;
        _page.Update(progress);
    }

    public void CloseProgrammatically()
    {
        if (_closed) return;
        _programmaticClose = true;
        _closed = true;
        try { Close(); }
        catch (Exception) { }
    }

    private void TriggerCancel()
    {
        if (_canceled) return;
        _canceled = true;
        _onCancel();
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint hWnd);
}
