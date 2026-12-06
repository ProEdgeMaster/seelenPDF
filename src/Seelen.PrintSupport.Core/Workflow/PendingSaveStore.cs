namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>
/// Hand-off between the headless workflow task (which converts the job to PDF) and the job UI
/// (which asks the user where to save it). Both run in the same package, so they share this folder.
/// </summary>
public static class PendingSaveStore
{
    private const string ClaimedExt = ".claimed";

    /// <summary>Shared by the task and the UI (same package LocalCache).</summary>
    public static string DefaultDir => Path.Combine(Windows.Storage.ApplicationData.Current.LocalCacheFolder.Path, "pending");

    private const string NoteExt = ".note";

    /// <summary>
    /// Moves a staged PDF into the pending folder and returns the payload at its new location.
    /// An optional one-line note travels with it (shown to the user after saving, e.g. "PDF/A-2b applied").
    /// </summary>
    public static StagedPayload Enqueue(StagedPayload staged, string pendingDir, string? note = null)
    {
        Directory.CreateDirectory(pendingDir);
        var dest = Path.Combine(pendingDir, Path.GetFileName(staged.Path));
        File.Move(staged.Path, dest, overwrite: false);
        if (!string.IsNullOrWhiteSpace(note))
        {
            try { File.WriteAllText(dest + NoteExt, note.ReplaceLineEndings(" ").Trim(), System.Text.Encoding.UTF8); }
            catch (IOException) { } // a missing note must not lose the document
            catch (UnauthorizedAccessException) { }
        }
        return staged with { Path = dest };
    }

    /// <summary>Reads and removes the note of a claimed PDF. Null when there is none.</summary>
    public static string? TakeNote(string claimedPath)
    {
        var notePath = (claimedPath.EndsWith(ClaimedExt, StringComparison.OrdinalIgnoreCase) ? claimedPath[..^ClaimedExt.Length] : claimedPath) + NoteExt;
        try
        {
            if (!File.Exists(notePath)) return null;
            var text = File.ReadAllText(notePath, System.Text.Encoding.UTF8).Trim();
            File.Delete(notePath);
            return text.Length == 0 ? null : text;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Atomically takes the oldest pending PDF (rename), so concurrent UI instances never share a job.</summary>
    public static StagedPayload? TryClaim(string pendingDir)
    {
        if (!Directory.Exists(pendingDir)) return null;
        foreach (var f in Directory.EnumerateFiles(pendingDir, "*.pdf").OrderBy(File.GetCreationTimeUtc))
        {
            var claimed = f + ClaimedExt;
            try
            {
                File.Move(f, claimed, overwrite: false);
                return new StagedPayload(claimed, new FileInfo(claimed).Length, "");
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }
}
