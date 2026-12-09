using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>Window chrome identical to <see cref="SettingsWindow"/>: Mica, integrated title bar, DPI-aware size.</summary>
internal sealed partial class DocumentDetailsWindow : Window
{
    private readonly TaskCompletionSource<DocumentDetails?> _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _answered;

    public Task<DocumentDetails?> Result => _result.Task;

    public DocumentDetailsWindow(DocumentDetails start, CancellationToken ct = default)
    {
        SystemBackdrop = new MicaBackdrop();          // follows the system light/dark theme
        ExtendsContentIntoTitleBar = true;
        var page = new DocumentDetailsPage(start, Answer);
        Content = page;
        SetTitleBar(page.DragRegion);
        TitleBarInsets.Apply(this, page.DragRegion);
        Title = Res.Get("DetailsWindowTitle");

        var hwnd = WindowNative.GetWindowHandle(this);
        SettingsWindow.SizeForDisplay(AppWindow, hwnd, widthDip: 520, heightDip: 640);
        AppWindow.TitleBar.ButtonBackgroundColor = Colors.Transparent;
        AppWindow.TitleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        if (AppWindow.Presenter is OverlappedPresenter p) { p.IsMaximizable = false; p.IsMinimizable = false; }
        AppPreferencesRuntime.RegisterWindow(this, alwaysOnTopEligible: true);
        var cancelReg = ct.Register(() => DispatcherQueue.TryEnqueue(() => Answer(null)));
        Closed += (_, _) => cancelReg.Dispose();
        AppWindow.Closing += (_, _) => Answer(null); // the close button counts as cancel
        Activate();
        SetForegroundWindow(hwnd);
    }

    private void Answer(DocumentDetails? details)
    {
        if (_answered) return;
        _answered = true;
        _result.TrySetResult(details);
        Close();
    }

    [LibraryImport("user32.dll")][return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetForegroundWindow(nint hWnd);
}
