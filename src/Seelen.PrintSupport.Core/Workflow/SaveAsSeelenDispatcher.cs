using Seelen.PrintSupport.Core.Contracts;

namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>A user-chosen, writable destination. Disposing the stream completes the file.</summary>
public sealed record SaveDestination(Stream Stream, string Location);

/// <summary>Shows the "Save as" UI. Implemented by the App (needs a window); returns null when the user cancels.</summary>
public interface ISaveLocationPrompter
{
    ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct);
}

/// <summary>Lets the user choose where the PDF goes. A cancelled dialog discards the job without failing it.</summary>
public sealed class SaveAsSeelenDispatcher(ISaveLocationPrompter prompter, Action<string>? onSaved = null) : ISeelenWorkflowDispatcher
{
    public async ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct)
    {
        var dest = await prompter.PromptAsync(SuggestName(envelope.Title), ct).ConfigureAwait(false);
        if (dest is null) return new DispatchResult(DispatchTransport.SaveAs, "");

        await WriteAsync(payload, dest, ct).ConfigureAwait(false);
        try { onSaved?.Invoke(dest.Location); } catch (Exception) { } // a failed notification must not fail the job
        return new DispatchResult(DispatchTransport.SaveAs, dest.Location);
    }

    public static async Task WriteAsync(StagedPayload payload, SaveDestination dest, CancellationToken ct)
    {
        await using (dest.Stream.ConfigureAwait(false))
        await using (var src = payload.OpenRead())
        {
            if (dest.Stream.CanSeek) dest.Stream.SetLength(0);
            await src.CopyToAsync(dest.Stream, 64 * 1024, ct).ConfigureAwait(false);
            await dest.Stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    public static string SuggestName(string? title)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "document" : title.Trim();
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        name = name.TrimEnd('.', ' ');
        if (name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        if (name.Length > 120) name = name[..120];
        return name.Length == 0 ? "document" : name;
    }
}
