using System.Text.Json;
using Seelen.PrintSupport.Core.Contracts;

namespace Seelen.PrintSupport.Core.Workflow;

public sealed record PendingJobInfo(string JobId, string InputFormat, string InputSha256, string? PrinterName = null);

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
    private const string JobExt = ".job.json";

    /// <summary>
    /// Moves a staged PDF into the pending folder and returns the payload at its new location.
    /// An optional one-line note and job provenance info travel with it.
    /// </summary>
    public static StagedPayload Enqueue(StagedPayload staged, string pendingDir, string? note = null, PendingJobInfo? jobInfo = null)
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
        if (jobInfo is not null)
        {
            try { File.WriteAllText(dest + JobExt, JsonSerializer.Serialize(jobInfo, SeelenJson.Default.PendingJobInfo), System.Text.Encoding.UTF8); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return staged with { Path = dest };
    }

    /// <summary>Reads and removes the job provenance info of a claimed PDF. Null when absent.</summary>
    public static PendingJobInfo? TakeJobInfo(string claimedPath)
    {
        var basePath = claimedPath.EndsWith(ClaimedExt, StringComparison.OrdinalIgnoreCase)
            ? claimedPath[..^ClaimedExt.Length]
            : claimedPath;
        var infoPath = basePath + JobExt;
        try
        {
            if (!File.Exists(infoPath)) return null;
            var json = File.ReadAllText(infoPath, System.Text.Encoding.UTF8);
            File.Delete(infoPath);
            return JsonSerializer.Deserialize(json, SeelenJson.Default.PendingJobInfo);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return null; }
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

    /// <summary>Atomically takes the oldest pending PDF, OXPS, or PostScript job (rename), so concurrent UI instances never share a job.</summary>
    public static StagedPayload? TryClaim(string pendingDir)
    {
        if (!Directory.Exists(pendingDir)) return null;
        var candidates = Directory.EnumerateFiles(pendingDir)
            .Where(f => f.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".oxps", StringComparison.OrdinalIgnoreCase)
                     || f.EndsWith(".ps", StringComparison.OrdinalIgnoreCase))
            .OrderBy(File.GetCreationTimeUtc);
        foreach (var f in candidates)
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

    /// <summary>Removes orphaned pending/claimed/sidecar files older than <paramref name="maxAge"/>.</summary>
    public static void PurgeStale(string pendingDir, TimeSpan maxAge)
    {
        try
        {
            if (!Directory.Exists(pendingDir)) return;
            var cutoff = DateTime.UtcNow - maxAge;
            foreach (var f in Directory.EnumerateFiles(pendingDir))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(f) < cutoff) File.Delete(f);
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
