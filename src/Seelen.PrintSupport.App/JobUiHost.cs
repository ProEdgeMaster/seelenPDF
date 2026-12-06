using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Seelen.PrintSupport.Core.Workflow;
using Windows.Graphics.Printing.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>
/// windows.printSupportJobUI. The workflow task already produced the PDF and parked it in the pending folder.
/// This short-lived instance shows no window of its own: it hands the PDF to the resident tray instance and keeps
/// the platform deferral until the user has answered. Without a tray it asks for the destination itself,
/// through an invisible owner window. Completing the deferral lets the platform finish the job.
/// </summary>
public sealed class JobUiHost(PrintWorkflowJobUISession session, string pendingDir, DispatcherQueue ui)
{
    public void Start()
    {
        session.JobNotification += (s0, e) => { var d = e.GetDeferral(); d.Complete(); };
        session.VirtualPrinterUIDataAvailable += (s1, e) =>
        {
            var deferral = e.GetDeferral();
            var title = e.Configuration.JobTitle;
            _ = Task.Run(() => HandleAsync(deferral, title));
        };
        session.Start();
    }

    private async Task HandleAsync(Windows.Foundation.Deferral deferral, string? title)
    {
        try
        {
            var claimed = PendingSaveStore.TryClaim(pendingDir);
            if (claimed is null)
            {
                VirtualPrinterInstaller.Diag("JobUI: no pending PDF to save");
                return;
            }

            var viaTray = await TrayLink.TrySaveViaTrayAsync(title ?? "", claimed.Path, CancellationToken.None).ConfigureAwait(false);
            if (viaTray is not null)
            {
                VirtualPrinterInstaller.Diag("JobUI: handled by tray: " + Describe(viaTray));
                return;
            }

            VirtualPrinterInstaller.Diag("JobUI: no tray running, saving from this instance. " + PendingSaveStore.TakeNote(claimed.Path));
            var local = await SaveCoordinator.SaveAsync(new SaveFilePrompter(ui, () => null), title, claimed, CancellationToken.None, new WindowProgressPresenter(ui))
                .ConfigureAwait(false);
            VirtualPrinterInstaller.Diag("JobUI: " + Describe(local));
        }
        catch (Exception ex)
        {
            VirtualPrinterInstaller.Diag("JobUI failed: " + ex);
        }
        finally
        {
            deferral.Complete();
            Exit();
        }
    }

    private static string Describe(SaveOutcome o) => o.Saved ? "saved " + o.Location : o.Error is null ? "save cancelled" : "error " + o.Error;

    private void Exit() => ui.TryEnqueue(() => Application.Current.Exit());
}
