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

    /// <summary>Moves a staged PDF into the pending folder and returns the payload at its new location.</summary>
    public static StagedPayload Enqueue(StagedPayload staged, string pendingDir)
    {
        Directory.CreateDirectory(pendingDir);
        var dest = Path.Combine(pendingDir, Path.GetFileName(staged.Path));
        File.Move(staged.Path, dest, overwrite: false);
        return staged with { Path = dest };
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
