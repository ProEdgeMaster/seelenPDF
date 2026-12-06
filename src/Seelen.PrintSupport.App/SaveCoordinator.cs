using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>Confirms the document details, asks where to save one pending PDF, writes it, and always removes the pending file.</summary>
internal static class SaveCoordinator
{
    public static async Task<SaveOutcome> SaveAsync(ISaveLocationPrompter prompter, string? title, StagedPayload pdf, CancellationToken ct)
    {
        bool delete = true;
        string? retitled = null;
        try
        {
            var name = DocumentMetadata.CleanTitle(title);
            var toWrite = pdf;

            // The pipeline already wrote the print-preferences values. The user confirms them here, and only what changed is rewritten.
            var settings = new LocalSettingsStore().Load();
            if (prompter is IDetailsPrompter details && settings.ApplyMetadata)
            {
                var start = new DocumentDetails(name, settings.DocSubject, settings.DocAuthor, settings.DocLanguage);
                var chosen = await details.PromptDetailsAsync(start, ct).ConfigureAwait(false);
                if (chosen is null) return new SaveOutcome(false, null, null); // cancelled: nothing is saved

                var change = new PdfMetadata(
                    chosen.Title.Length > 0 && chosen.Title != start.Title ? chosen.Title : null,
                    chosen.Author != start.Author ? chosen.Author : null,
                    chosen.Subject != start.Subject ? chosen.Subject : null,
                    null,
                    chosen.Language != start.Language ? DocumentMetadata.ResolveLanguage(chosen.Language) : null);
                if (chosen.Title.Length > 0) name = chosen.Title;
                if (!change.IsEmpty)
                {
                    retitled = pdf.Path + ".details";
                    if (await new ITextMetadataWriter().ApplyAsync(pdf.Path, retitled, change, ct).ConfigureAwait(false))
                        toWrite = await PdfStager.SealPdfAsync(retitled, ct).ConfigureAwait(false);
                    else
                    {
                        retitled = null; // keep what is already inside the PDF
                        VirtualPrinterInstaller.Diag("Document details could not be applied; saving with the preferences values");
                    }
                }
            }

            var dest = await prompter.PromptAsync(SaveAsSeelenDispatcher.SuggestName(name.Length > 0 ? name : title), ct).ConfigureAwait(false);
            if (dest is null) return new SaveOutcome(false, null, null);
            await SaveAsSeelenDispatcher.WriteAsync(toWrite, dest, ct).ConfigureAwait(false);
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
            if (retitled is not null) PdfStager.TryDelete(retitled);
            if (delete) PdfStager.TryDelete(pdf.Path);
        }
    }
}
