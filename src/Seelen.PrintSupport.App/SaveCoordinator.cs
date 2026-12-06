using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>Asks where to save one pending PDF, writes it, and always removes the pending file.</summary>
internal static class SaveCoordinator
{
    public static async Task<SaveOutcome> SaveAsync(ISaveLocationPrompter prompter, string? title, StagedPayload pdf, CancellationToken ct)
    {
        bool delete = true;
        try
        {
            var dest = await prompter.PromptAsync(SaveAsSeelenDispatcher.SuggestName(title), ct).ConfigureAwait(false);
            if (dest is null) return new SaveOutcome(false, null, null);
            await SaveAsSeelenDispatcher.WriteAsync(pdf, dest, ct).ConfigureAwait(false);
            return new SaveOutcome(true, dest.Location, null);
        }
        catch (OperationCanceledException)
        {
            delete = false; // the app is exiting: leave the PDF so the job UI can save it itself
            throw;
        }
        catch (Exception ex)
        {
            VirtualPrinterInstaller.Diag("Save failed: " + ex);
            return new SaveOutcome(false, null, ex.Message);
        }
        finally
        {
            if (delete) PdfStager.TryDelete(pdf.Path);
        }
    }
}
