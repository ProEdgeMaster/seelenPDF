using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Schema;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Workflow;

public enum JobOutcome { Succeeded, Failed, Canceled }

/// <summary>WinRT-free view of one virtual-printer job; the background task adapts the platform event args to it.</summary>
public interface IWorkflowJobContext
{
    string JobId { get; }               // 32-digit GUID ("N")
    string? Title { get; }
    string? SourceApp { get; }
    string? PrinterName { get; }
    string ContentType { get; }         // as declared by the platform
    bool IsUiLaunchEnabled { get; }
    SeelenTicketSelection? Ticket { get; }
    ValueTask<Stream> OpenPayloadAsync(CancellationToken ct);
    /// <summary>System XPS-to-PDF conversion (PrintWorkflowPdlConverter, XpsToPdf).</summary>
    ValueTask ConvertXpsToPdfAsync(Stream xpsInput, Stream pdfOutput, CancellationToken ct);
    /// <summary>Wraps LaunchAndCompleteUIAsync(). Returns true if the UI completed the job, false if the launch failed.</summary>
    ValueTask<bool> LaunchUiAndCompleteAsync(CancellationToken ct);
    void Complete(JobOutcome outcome);
}

public sealed class SeelenJobPipeline(
    ISettingsStore settings,
    ISeelenWorkflowDispatcher dispatcher,
    string stagingDir,
    TimeSpan? budget = null,
    string? pendingDir = null)
{
    private const string Op = nameof(SeelenJobPipeline);
    private readonly TimeSpan _budget = budget ?? TimeSpan.FromMinutes(5);

    public async Task RunAsync(IWorkflowJobContext job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var outcome = JobOutcome.Failed;
        bool completedByUi = false;
        StagedPayload? staged = null;
        try
        {
            var s = settings.Load();
            var routing = Resolve(job.Ticket, s);
            FileLog.Write($"pipeline: job {job.JobId} type={job.ContentType} uiLaunch={job.IsUiLaunchEnabled} silent={routing.SilentExport}");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_budget);

            // The UI cannot convert XPS, so the PDF is produced here first and the UI only asks where to save it.
            var pdf = await StageAsPdfAsync(job, s, cts.Token).ConfigureAwait(false);
            staged = pdf;
            FileLog.Write($"pipeline: staged pdf {pdf.Length} bytes");

            // UI only when the platform allows it AND the user opted in AND the job is not silent.
            // Asking where to save is the default behaviour; only silent export and platforms without UI skip it.
            if (pendingDir is not null && job.IsUiLaunchEnabled && !routing.SilentExport)
            {
                try
                {
                    FileLog.Write("pipeline: launching job UI");
                    pdf = PendingSaveStore.Enqueue(pdf, pendingDir);
                    staged = pdf;
                    if (await job.LaunchUiAndCompleteAsync(ct).ConfigureAwait(false))
                    {
                        completedByUi = true; // the UI saved (or the user cancelled) and owns the pending file
                        staged = null;
                        return;
                    }
                    SeelenPsaEventSource.Log.Error(Op, "UI launch failed, routing headlessly");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    SeelenPsaEventSource.Log.Error(Op, "UI launch threw, routing headlessly: " + ex.GetType().Name);
                }
            }

            var envelope = new SeelenJobEnvelope(
                SeelenJobEnvelope.CurrentProtocolVersion, job.JobId, Sanitize(job.Title, 256), Sanitize(job.SourceApp, 128),
                Sanitize(job.PrinterName, 128), PdfStager.Pdf, pdf.Length, pdf.Sha256Hex, DateTimeOffset.UtcNow, routing);

            var result = await dispatcher.DispatchAsync(envelope, pdf, cts.Token).ConfigureAwait(false);
            SeelenPsaEventSource.Log.IpcHandoff(job.JobId, result.Transport.ToString(), pdf.Length);

            PdfStager.TryDelete(pdf.Path);
            staged = null;
            outcome = JobOutcome.Succeeded;
        }
        catch (OperationCanceledException)
        {
            outcome = JobOutcome.Canceled;
            SeelenPsaEventSource.Log.Error(Op, "canceled or timed out");
        }
        catch (Exception ex)
        {
            // Staged file (if any) stays for the 24 h purge so a failed handoff is recoverable.
            SeelenPsaEventSource.Log.Error(Op, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (!completedByUi) job.Complete(outcome);
        }
    }

    /// <summary>PDF passthrough is used as-is; OXPS goes through the system XpsToPdf converter.</summary>
    private async Task<StagedPayload> StageAsPdfAsync(IWorkflowJobContext job, SeelenSettings s, CancellationToken ct)
    {
        StagedInput raw;
        await using (var input = await job.OpenPayloadAsync(ct).ConfigureAwait(false))
        {
            try
            {
                raw = await PdfStager.StageAsync(input, stagingDir, s.MaxPayloadBytes, ct).ConfigureAwait(false);
            }
            catch (UnsupportedPayloadException ex)
            {
                SeelenPsaEventSource.Log.JobInputFormat(job.ContentType, ex.Detected);
                throw;
            }
        }
        SeelenPsaEventSource.Log.JobInputFormat(job.ContentType, raw.ContentType);

        if (raw.IsPdf) return await PdfStager.SealPdfAsync(raw.Path, ct).ConfigureAwait(false);

        var pdfPath = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            await using (var xps = new FileStream(raw.Path, new FileStreamOptions
            {
                Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
                Options = FileOptions.Asynchronous | FileOptions.RandomAccess, BufferSize = 0,
            }))
            await using (var pdf = new FileStream(pdfPath, new FileStreamOptions
            {
                Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 0,
            }))
            {
                await job.ConvertXpsToPdfAsync(xps, pdf, ct).ConfigureAwait(false);
                await pdf.FlushAsync(ct).ConfigureAwait(false);
            }
            var sealedPdf = await PdfStager.SealPdfAsync(pdfPath, ct).ConfigureAwait(false);
            PdfStager.TryDelete(raw.Path);
            return sealedPdf;
        }
        catch
        {
            PdfStager.TryDelete(pdfPath);
            throw;
        }
    }

    private static SeelenRouting Resolve(SeelenTicketSelection? t, SeelenSettings s) => t is null
        ? new SeelenRouting(s.AutoRoute, s.PdfA, s.SilentExport, s.Watermark, s.Watermark ? s.WatermarkText : null)
        : new SeelenRouting(t.AutoRoute, t.PdfA, t.SilentExport, t.Watermark, t.Watermark ? t.WatermarkText : null);

    private static string? Sanitize(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return null;
        return string.Create(Math.Min(value.Length, max), value, static (span, src) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(src[i]) ? ' ' : src[i];
        });
    }
}
