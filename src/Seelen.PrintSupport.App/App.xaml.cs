using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Ipp;
using Seelen.PrintSupport.Core.Ipp.Server;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;
using Windows.Graphics.Printing.PrintSupport;
using WinRT;

namespace Seelen.PrintSupport.App;

public partial class App : Application
{
    private const string TrayKey = "seelen-print-tray";

    private SettingsWindow? _window;
    private JobUiHost? _jobUi;
    private TrayHost? _tray;

    public App()
    {
        InitializeComponent();
        // Windows are opened and closed freely (hidden owner, hidden settings); the app ends only on an explicit Exit.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) => FileLog.Error("UnhandledException: " + e.Exception);
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            AppPreferencesRuntime.ApplyProcessPreferences();
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            VirtualPrinterInstaller.Diag($"OnLaunched kind={activation.Kind} data={activation.Data?.GetType().FullName ?? "null"}");
            var ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();

            // 1. Job UI: short-lived, windowless; the tray (or this instance, hidden) asks where to save.
            var job = TryGetJobActivation(activation);
            if (job is not null)
            {
                VirtualPrinterInstaller.Diag("PrintSupportJobUI activated");
                _jobUi = new JobUiHost(job.Session, PendingSaveStore.DefaultDir, ui);
                _jobUi.Start();
                return;
            }

            // 2. Print preferences opened from a print dialog: its own process and window, ends with the window.
            var ps = TryGetSettingsActivation(activation);
            if (ps is not null)
            {
                Windows.UI.WindowId ownerWindowId = default;
                try { ownerWindowId = ps.OwnerWindowId; } catch (Exception) { }
                VirtualPrinterInstaller.Diag($"PrintSupportSettingsUI activated (owner=0x{ownerWindowId.Value:X})");
                var host = new SettingsHost(ps.GetDeferral()); // held until Apply, Cancel or window close
                var vm = new SettingsViewModel(new PrintSupportSettingsSession(ps.Session), new IppAttributeService(), new LocalSettingsStore());
                _window = new SettingsWindow(vm, host, ownerWindowId, onClosedCleanup: () => Exit());
                vm.CloseRequested += (_, _) => _window?.Close();
                _window.ActivateForeground();
                return;
            }

            // 3. Normal launch or login startup: become the single resident tray instance.
            var key = AppInstance.FindOrRegisterForKey(TrayKey);
            if (!key.IsCurrent)
            {
                _ = RedirectToTrayAsync(key, activation, ui);
                return;
            }

            bool quiet = activation.Kind is ExtendedActivationKind.StartupTask or ExtendedActivationKind.ToastNotification;
            _tray = new TrayHost(ui);
            AppInstance.GetCurrent().Activated += (_, e) =>
            {
                // A second launch (start menu, shortcut) brings the Hub window up.
                if (e.Kind is not (ExtendedActivationKind.StartupTask or ExtendedActivationKind.ToastNotification)) ui.TryEnqueue(() => _tray?.OpenHub());
            };
            _tray.Start(showSettings: !quiet);
        }
        catch (Exception ex)
        {
            VirtualPrinterInstaller.Diag("OnLaunched failed: " + ex);
            throw;
        }
    }

    private static async Task RedirectToTrayAsync(AppInstance tray, AppActivationArguments activation, Microsoft.UI.Dispatching.DispatcherQueue ui)
    {
        try { await tray.RedirectActivationToAsync(activation); }
        catch (Exception ex) { VirtualPrinterInstaller.Diag("Redirect to tray failed: " + ex.Message); }
        ui.TryEnqueue(() => Current.Exit());
    }

    private static Windows.Graphics.Printing.Workflow.PrintWorkflowJobActivatedEventArgs? TryGetJobActivation(AppActivationArguments activation)
    {
        if (activation.Data is Windows.Graphics.Printing.Workflow.PrintWorkflowJobActivatedEventArgs direct) return direct;
        if (activation.Data is not null)
        {
            try { return activation.Data.As<Windows.Graphics.Printing.Workflow.PrintWorkflowJobActivatedEventArgs>(); }
            catch (Exception) { }
        }
        try
        {
            var uwpArgs = Windows.ApplicationModel.AppInstance.GetActivatedEventArgs();
            if (uwpArgs is Windows.Graphics.Printing.Workflow.PrintWorkflowJobActivatedEventArgs uwpDirect) return uwpDirect;
            if (uwpArgs is { Kind: Windows.ApplicationModel.Activation.ActivationKind.PrintSupportJobUI })
                return uwpArgs.As<Windows.Graphics.Printing.Workflow.PrintWorkflowJobActivatedEventArgs>();
        }
        catch (Exception) { }
        return null;
    }

    private static PrintSupportSettingsActivatedEventArgs? TryGetSettingsActivation(AppActivationArguments activation)
    {
        if (activation.Data is PrintSupportSettingsActivatedEventArgs direct) return direct;
        if (activation.Data is not null)
        {
            try { return activation.Data.As<PrintSupportSettingsActivatedEventArgs>(); }
            catch (Exception) { }
        }
        try
        {
            var uwpArgs = Windows.ApplicationModel.AppInstance.GetActivatedEventArgs();
            if (uwpArgs is not null)
            {
                VirtualPrinterInstaller.Diag($"Fallback AppInstance args={uwpArgs.Kind} type={uwpArgs.GetType().FullName}");
                if (uwpArgs is PrintSupportSettingsActivatedEventArgs uwpDirect) return uwpDirect;
                return uwpArgs.As<PrintSupportSettingsActivatedEventArgs>();
            }
        }
        catch (Exception) { }
        return null;
    }
}
