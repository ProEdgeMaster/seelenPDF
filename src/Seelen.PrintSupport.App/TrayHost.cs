using System.Diagnostics;
using Microsoft.UI.Dispatching;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Ipp;
using Seelen.PrintSupport.Core.Ipp.Server;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>
/// The resident instance: tray icon, settings window (hidden until asked for), the local IPP endpoint and the
/// pipe that job-UI instances use to have a PDF saved. Everything that touches UI runs on <c>ui</c>.
/// </summary>
internal sealed class TrayHost(DispatcherQueue ui) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private TrayIcon? _tray;
    private IProgressPresenter? _progressPresenter;
    private SettingsWindow? _window;
    private ProfilesWindow? _profilesWindow;
    private AppOptionsWindow? _appOptionsWindow;
    private HubWindow? _hubWindow;
    private SeelenIppServer? _ipp;
    private HotFolderWatcher? _hotFolders;
    private string? _lastSaved;
    private bool _exiting;
    private int _openDialogs;

    public void Start(bool showSettings)
    {
        _tray = new TrayIcon("Seelen Print");
        _tray.HasLastDocument = () => _lastSaved is not null && File.Exists(_lastSaved);
        _tray.OpenRequested += OpenSettings;
        _tray.HubRequested += OpenHub;
        _tray.ProfilesRequested += OpenProfiles;
        _tray.AppOptionsRequested += OpenAppOptions;
        _tray.OpenFolderRequested += ShowLastSaved;
        _tray.ExitRequested += Exit;

        RegisterNotifications();

        var prompter = new TrackingPrompter(new SaveFilePrompter(ui, () => _window is { IsShown: true } ? _window : null),
            delta => Interlocked.Add(ref _openDialogs, delta));
        _prompter = prompter;

        StartIpp(prompter);
        StartHotFolders();
        PendingSaveStore.PurgeStale(PendingSaveStore.DefaultDir, TimeSpan.FromMinutes(15));
        _progressPresenter = new WindowProgressPresenter(ui);
        _ = JobProgressIpc.ListenAsync(p => _progressPresenter?.ShowOrUpdate(p, () => { }), _cts.Token);
        _ = TrayLink.ServeAsync(async (title, pdf) =>
        {
            if (_progressPresenter is not null)
                await _progressPresenter.CloseAllAsync().ConfigureAwait(false);
            var note = PendingSaveStore.TakeNote(pdf.Path);
            var outcome = await SaveCoordinator.SaveAsync(prompter, title, pdf, _cts.Token, _progressPresenter).ConfigureAwait(false);
            var toastNote = string.IsNullOrWhiteSpace(outcome.Notice) ? note
                : string.IsNullOrWhiteSpace(note) ? outcome.Notice : $"{outcome.Notice} ({note})";
            if (outcome.Saved && outcome.Location is not null) OnSaved(outcome.Location, toastNote);
            return outcome;
        }, _cts.Token);
        VirtualPrinterInstaller.Diag("Tray started");
        _ = VirtualPrinterInstaller.EnsurePostScriptUpgradedAsync(_cts.Token);
        if (showSettings) OpenHub();
    }

    private ISaveLocationPrompter? _prompter;

    public void OpenHub()
    {
        if (!ui.HasThreadAccess) { ui.TryEnqueue(OpenHub); return; }
        if (_exiting) return;
        _hubWindow ??= new HubWindow(OpenAppOptions, OpenProfiles, () => _hubWindow = null);
        _hubWindow.ShowAndActivate();
    }

    public void OpenAppOptions()
    {
        if (!ui.HasThreadAccess) { ui.TryEnqueue(OpenAppOptions); return; }
        if (_exiting) return;
        _appOptionsWindow ??= new AppOptionsWindow(() =>
        {
            _appOptionsWindow = null;
            _hubWindow?.RefreshStatus();
        });
        _appOptionsWindow.ShowAndActivate();
    }

    public void OpenSettings()
    {
        if (!ui.HasThreadAccess) { ui.TryEnqueue(OpenSettings); return; }
        if (_exiting) return;
        if (_window is { IsAlive: false }) _window = null; // a window closed for real cannot be shown again
        if (_window is null)
        {
            var vm = new SettingsViewModel(new StandaloneSettingsSession(), new IppAttributeService(), new LocalSettingsStore());
            _window = new SettingsWindow(vm, new SettingsHost(null), default, onClosedCleanup: null, hideOnClose: true);
            vm.CloseRequested += (_, _) => _window?.Close(); // hides in resident mode
        }
        _window.ShowAndActivate();
    }

    public void OpenProfiles()
    {
        if (!ui.HasThreadAccess) { ui.TryEnqueue(OpenProfiles); return; }
        if (_exiting) return;
        if (_profilesWindow is null)
            _profilesWindow = new ProfilesWindow(() =>
            {
                _profilesWindow = null;
                _hotFolders?.StartOrReload();
            });
        _profilesWindow.ShowAndActivate();
    }

    private void ShowLastSaved()
    {
        if (_lastSaved is null || !File.Exists(_lastSaved)) return;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_lastSaved}\"") { UseShellExecute = true }); }
        catch (Exception ex) { VirtualPrinterInstaller.Diag("Show last saved failed: " + ex.Message); }
    }

    private void StartIpp(ISaveLocationPrompter prompter)
    {
        try
        {
            var settings = new LocalSettingsStore();
            if (settings.Load().DisableLocalIppServer)
            {
                VirtualPrinterInstaller.Diag("IPP endpoint disabled (DisableLocalIppServer)");
                return;
            }
            var staging = Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "ipp-staging");
            PdfStager.PurgeStale(staging, TimeSpan.FromHours(24));
            _ipp = new SeelenIppServer(new IppPrinterOptions(), settings, new SaveAsSeelenDispatcher(prompter, p => OnSaved(p)), staging)
            { Trace = m => VirtualPrinterInstaller.Diag("IPP " + m) };
            _ipp.Start();
            VirtualPrinterInstaller.Diag("IPP endpoint listening on " + _ipp.PrinterUri);
        }
        catch (Exception ex)
        {
            VirtualPrinterInstaller.Diag("IPP endpoint failed: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    private void StartHotFolders()
    {
        try
        {
            var staging = Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "hotfolder-staging");
            PdfStager.PurgeStale(staging, TimeSpan.FromHours(24));
            _hotFolders = new HotFolderWatcher(staging, (path, note) => OnSaved(path, note));
            _hotFolders.StartOrReload();
        }
        catch (Exception ex)
        {
            VirtualPrinterInstaller.Diag("HotFolder start failed: " + ex.GetType().Name + " " + ex.Message);
        }
    }

    public void Exit()
    {
        if (!ui.HasThreadAccess) { ui.TryEnqueue(Exit); return; }
        if (_exiting) return;
        if (Volatile.Read(ref _openDialogs) > 0 && !ConfirmExit()) return;
        _exiting = true;
        Dispose();
        _window?.AllowClose();
        _window?.Close();
        Application.Current.Exit();
    }

    /// <summary>A Save as dialog is open: exiting now would drop that document, so ask first.</summary>
    private static bool ConfirmExit()
    {
        const uint YesNo = 4, IconWarning = 0x30, DefaultNo = 0x100, SetForeground = 0x10000, TopMost = 0x40000;
        const int IdYes = 6;
        return MessageBox(0, "A document is waiting to be saved. If you exit now, it will not be saved.\n\nExit anyway?",
            "Seelen Print", YesNo | IconWarning | DefaultNo | SetForeground | TopMost) == IdYes;
    }

    // ---- "Saved" toast ----
    private void RegisterNotifications()
    {
        try
        {
            AppNotificationManager.Default.NotificationInvoked += OnToastInvoked;
            AppNotificationManager.Default.Register();
        }
        catch (Exception ex) { VirtualPrinterInstaller.Diag("Notifications unavailable: " + ex.Message); }
    }

    private static readonly Lock SavedPathsGate = new();
    private static readonly HashSet<string> RecentSavedPaths = new(StringComparer.OrdinalIgnoreCase);

    private void OnSaved(string path, string? note = null)
    {
        _lastSaved = path;
        lock (SavedPathsGate)
        {
            if (RecentSavedPaths.Count >= 64) RecentSavedPaths.Clear();
            RecentSavedPaths.Add(Path.GetFullPath(path));
        }
        try
        {
            var builder = new AppNotificationBuilder()
                .AddText("PDF saved")
                .AddText(Path.GetFileName(path));
            if (!string.IsNullOrWhiteSpace(note)) builder.AddText(note);
            var toast = builder
                .AddButton(new AppNotificationButton("Open").AddArgument("a", "open").AddArgument("p", path))
                .AddButton(new AppNotificationButton("Show in folder").AddArgument("a", "show").AddArgument("p", path))
                .BuildNotification();
            AppNotificationManager.Default.Show(toast);
        }
        catch (Exception ex) { VirtualPrinterInstaller.Diag("Toast failed: " + ex.Message); }
    }

    private static void OnToastInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        try
        {
            if (!args.Arguments.TryGetValue("a", out var action) || !args.Arguments.TryGetValue("p", out var path)) return;
            // Only PDFs this app instance actually saved, never an arbitrary path.
            string fullPath;
            try { fullPath = Path.GetFullPath(path); }
            catch (Exception) { return; }
            bool known;
            lock (SavedPathsGate) { known = RecentSavedPaths.Contains(fullPath); }
            if (!known || !File.Exists(fullPath) || !fullPath.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) return;
            if (action == "open") Process.Start(new ProcessStartInfo(fullPath) { UseShellExecute = true });
            else if (action == "show") Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{fullPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex) { VirtualPrinterInstaller.Diag("Toast action failed: " + ex.Message); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBox(nint hwnd, string text, string caption, uint type);

    public void Dispose()
    {
        try { AppNotificationManager.Default.Unregister(); } catch (Exception) { }
        try { _cts.Cancel(); } catch (ObjectDisposedException) { }
        _cts.Dispose();
        var ipp = Interlocked.Exchange(ref _ipp, null);
        if (ipp is not null) _ = Task.Run(async () => { try { await ipp.DisposeAsync(); } catch (Exception) { } });
        var hf = Interlocked.Exchange(ref _hotFolders, null);
        if (hf is not null) _ = Task.Run(async () => { try { await hf.DisposeAsync(); } catch (Exception) { } });
        _tray?.Dispose();
        _tray = null;
    }

    /// <summary>Counts open Save as dialogs so Exit can warn before dropping a document.</summary>
    private sealed class TrackingPrompter(ISaveLocationPrompter inner, Action<int> track) : ISaveLocationPrompter, IDetailsPrompter
    {
        public async ValueTask<DocumentDetails?> PromptDetailsAsync(DocumentDetails suggested, CancellationToken ct)
        {
            if (inner is not IDetailsPrompter t) return suggested;
            track(+1);
            try { return await t.PromptDetailsAsync(suggested, ct).ConfigureAwait(false); }
            finally { track(-1); }
        }

        public async ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
        {
            track(+1);
            try { return await inner.PromptAsync(suggestedFileName, ct).ConfigureAwait(false); }
            finally { track(-1); }
        }
    }
}
