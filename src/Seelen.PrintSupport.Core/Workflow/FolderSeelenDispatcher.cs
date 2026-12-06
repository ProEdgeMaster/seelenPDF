using System.Text.Json;
using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>Fallback transport. Publication order: PDF as .partial, then JSON, then rename the PDF last.</summary>
public sealed class FolderSeelenDispatcher(ISettingsStore settings) : ISeelenWorkflowDispatcher
{
    public async ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct)
    {
        if (!Guid.TryParseExact(envelope.JobId, "N", out _))
            throw new ArgumentException("JobId must be a 32-digit GUID.", nameof(envelope));

        var docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        // In a packaged background task MyDocuments can come back empty, which would make the path relative to the package.
        var root = docs is { Length: > 0 } ? docs : Windows.Storage.ApplicationData.Current.LocalFolder.Path;
        var dir = settings.Load().WorkspaceFolder is { Length: > 0 } custom
            ? custom
            : Path.Combine(root, "Seelen", "PrintInbox");
        Directory.CreateDirectory(dir);

        var pdf = Path.Combine(dir, envelope.JobId + ".pdf");
        var partial = pdf + ".partial";
        var json = Path.Combine(dir, envelope.JobId + ".json");
        try
        {
            await using (var src = payload.OpenRead())
            await using (var dst = new FileStream(partial, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0,
            }))
            {
                await src.CopyToAsync(dst, 64 * 1024, ct).ConfigureAwait(false);
            }
            await File.WriteAllBytesAsync(json,
                JsonSerializer.SerializeToUtf8Bytes(envelope, SeelenJson.Default.SeelenJobEnvelope), ct).ConfigureAwait(false);
            File.Move(partial, pdf, overwrite: false); // publish last
        }
        catch
        {
            PdfStager.TryDelete(partial);
            PdfStager.TryDelete(json);
            throw;
        }
        return new DispatchResult(DispatchTransport.Folder, pdf);
    }
}
