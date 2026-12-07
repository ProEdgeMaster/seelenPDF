using System.Diagnostics;
using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Pdfa;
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
    string? pendingDir = null,
    IPdfArchiver? archiver = null,
    IPdfMetadataWriter? metadataWriter = null,
    IProgress<JobProgress>? progress = null,
    bool deferOxpsToUi = false)
{
    private const string Op = nameof(SeelenJobPipeline);
    private readonly TimeSpan _budget = budget ?? TimeSpan.FromMinutes(5);

    public async Task RunAsync(IWorkflowJobContext job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var sw = Stopwatch.StartNew();
        var outcome = JobOutcome.Failed;
        bool completedByUi = false;
        StagedPayload? staged = null;
        var lastStage = ProgressStage.Receiving;
        int stageIndex = 1;
        int stageCount = 1;
        bool finalSent = false;

        try
        {
            var s = settings.Load();
            var routing = Resolve(job.Ticket, s);
            bool expectConvert = !string.Equals(job.ContentType, PdfStager.Pdf, StringComparison.OrdinalIgnoreCase);
            bool deferToUi = pendingDir is not null && job.IsUiLaunchEnabled && !routing.SilentExport;
            bool deferOxps = deferToUi && deferOxpsToUi;
            bool willArchive = !deferToUi && routing.PdfA && archiver is not null;
            bool willMetadata = !deferToUi && s.ApplyMetadata && metadataWriter is not null;
            stageCount = 1 + (expectConvert && !deferOxps ? 1 : 0) + (willArchive ? 1 : 0) + (willMetadata ? 1 : 0);

            FileLog.Write($"pipeline: start job={job.JobId} type={job.ContentType} uiLaunch={job.IsUiLaunchEnabled} silent={routing.SilentExport} deferUi={deferToUi} deferOxps={deferOxps} stages={stageCount}");

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(_budget);

            // When deferOxps is true, OXPS->PDF runs in TrayHost (GhostXPS) outside AppContainer; otherwise here.
            var (pdf, wasPdf) = await StageAsPdfAsync(job, s, stageCount, deferOxps, (st, idx, cnt, frac) =>
            {
                lastStage = st;
                stageIndex = idx;
                stageCount = cnt;
                ReportProgress(job.JobId, st, idx, cnt, frac, final: false);
            }, cts.Token).ConfigureAwait(false);
            staged = pdf;
            FileLog.Write($"pipeline: staged pdf job={job.JobId} bytes={pdf.Length}");

            // If sniffed input was already PDF even though ContentType wasn't application/pdf, adjust stage count.
            if (wasPdf && expectConvert)
            {
                stageCount = 1 + (willArchive ? 1 : 0) + (willMetadata ? 1 : 0);
            }

            if (deferToUi)
            {
                ReportProgress(job.JobId, lastStage, stageIndex, stageCount, fraction: null, final: true);
                finalSent = true;
                try
                {
                    FileLog.Write($"pipeline: launching job UI job={job.JobId}");
                    pdf = PendingSaveStore.Enqueue(pdf, pendingDir!, note: null,
                        new PendingJobInfo(job.JobId, job.ContentType, pdf.Sha256Hex, job.PrinterName));
                    staged = pdf;
                    _ = SyslogClient.EmitAuditAsync(
                        new AuditEvent(
                            "JOB_CAPTURED", job.JobId, "-", "Captured", false, false, "None", null, 0,
                            InputFormat: job.ContentType,
                            InputSha256: pdf.Sha256Hex,
                            OutputSizeBytes: pdf.Length,
                            UserAccount: AuditEvent.CurrentUserAccount),
                        s.SyslogEnabled, s.SyslogHost, s.SyslogPort, s.SyslogUseTls);
                    if (await job.LaunchUiAndCompleteAsync(ct).ConfigureAwait(false))
                    {
                        completedByUi = true; // the UI saved (or the user cancelled) and owns the pending file
                        staged = null;
                        outcome = JobOutcome.Succeeded;
                        return;
                    }
                    SeelenPsaEventSource.Log.Error(Op, "UI launch failed, routing headlessly");
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    SeelenPsaEventSource.Log.Error(Op, "UI launch failed: " + ex.Message);
                }

                // Headless fallback: apply PDF/A + metadata before dispatching.
                willArchive = routing.PdfA && archiver is not null;
                willMetadata = s.ApplyMetadata && metadataWriter is not null;
            }

            // PDF/A and metadata for silent/headless jobs (interactive jobs run these in SaveCoordinator after user confirmation).
            string? note = null;
            if (willArchive)
            {
                stageIndex++;
                lastStage = ProgressStage.Archiving;
                FileLog.Write($"pipeline: stage job={job.JobId} Archiving ({stageIndex}/{stageCount})");
                ReportProgress(job.JobId, ProgressStage.Archiving, stageIndex, stageCount, fraction: null, final: false);

                var archiveProgress = new SyncProgress<double?>(frac =>
                    ReportProgress(job.JobId, ProgressStage.Archiving, stageIndex, stageCount, frac, final: false));
                (pdf, note) = await ArchiveAsync(pdf, s.PdfALevel, archiveProgress, cts.Token).ConfigureAwait(false);
                staged = pdf;
            }

            // Title, author, subject, keywords and language go in last, so they also land in the PDF/A XMP and apply without PDF/A.
            if (willMetadata)
            {
                stageIndex++;
                lastStage = ProgressStage.Metadata;
                FileLog.Write($"pipeline: stage job={job.JobId} Metadata ({stageIndex}/{stageCount})");
                ReportProgress(job.JobId, ProgressStage.Metadata, stageIndex, stageCount, fraction: null, final: false);
                (pdf, var metaNote) = await ApplyMetadataAsync(pdf, job.Title, s, cts.Token).ConfigureAwait(false);
                staged = pdf;
                note = metaNote is null ? note : note is null ? metaNote : note + " " + metaNote;
            }

            if (!finalSent)
            {
                ReportProgress(job.JobId, lastStage, stageIndex, stageCount, fraction: null, final: true);
                finalSent = true;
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
            if (staged is not null)
            {
                PdfStager.TryDelete(staged.Path);
                staged = null;
            }
            SeelenPsaEventSource.Log.Error(Op, "canceled or timed out");
        }
        catch (Exception ex)
        {
            // Staged file (if any) stays for the 24 h purge so a failed handoff is recoverable.
            SeelenPsaEventSource.Log.Error(Op, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            if (!finalSent)
                ReportProgress(job.JobId, lastStage, stageIndex, stageCount, fraction: null, final: true);

            FileLog.Write($"pipeline: end job={job.JobId} outcome={outcome} durationMs={sw.ElapsedMilliseconds}");
            if (!completedByUi) job.Complete(outcome);
        }
    }

    private void ReportProgress(string jobId, ProgressStage stage, int stageIndex, int stageCount, double? fraction, bool final)
    {
        if (progress is null) return;
        try { progress.Report(new JobProgress(jobId, stage, stageIndex, stageCount, fraction, final)); }
        catch (Exception) { } // fail-open: progress reporting never fails or delays the job
    }

    private async Task<(StagedPayload Pdf, string Note)> ArchiveAsync(
        StagedPayload pdf, PdfALevel level, IProgress<double?>? archiveProgress, CancellationToken ct)
    {
        var label = PdfALevels.Label(level);
        var target = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".pdf");
        PdfArchiveResult result;
        try
        {
            result = await archiver!.ArchiveAsync(pdf.Path, target, level, archiveProgress, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Write("pipeline: pdfa error " + ex.GetType().Name);
            result = PdfArchiveResult.NotApplied("unexpected error");
        }

        if (result.Applied)
        {
            try
            {
                var archived = await PdfStager.SealPdfAsync(target, ct).ConfigureAwait(false);
                PdfStager.TryDelete(pdf.Path);
                FileLog.Write($"pipeline: {label} applied by {result.Engine}, {archived.Length} bytes");
                return (archived, $"{label} applied ({(result.Engine == PdfaEngine.IText ? "pages unchanged" : "document rewritten")}).");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                FileLog.Write("pipeline: pdfa seal failed " + ex.GetType().Name);
                result = PdfArchiveResult.NotApplied("the result could not be read back");
            }
        }

        PdfStager.TryDelete(target);
        FileLog.Write($"pipeline: {label} not applied: {result.Detail}");
        return (pdf, $"{label} not applied: {result.Detail}. Saved as a regular PDF.");
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v;

    private async Task<(StagedPayload Pdf, string? Note)> ApplyMetadataAsync(StagedPayload pdf, string? jobTitle, SeelenSettings s, CancellationToken ct)
    {
        var md = new PdfMetadata(
            Blank(DocumentMetadata.CleanTitle(jobTitle)), Blank(s.DocAuthor), Blank(s.DocSubject), Blank(s.DocKeywords),
            DocumentMetadata.ResolveLanguage(s.DocLanguage));
        var target = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            if (await metadataWriter!.ApplyAsync(pdf.Path, target, md, ct).ConfigureAwait(false))
            {
                var withMeta = await PdfStager.SealPdfAsync(target, ct).ConfigureAwait(false);
                PdfStager.TryDelete(pdf.Path);
                FileLog.Write($"pipeline: metadata applied (lang {md.Language}, title {(string.IsNullOrEmpty(md.Title) ? "none" : "set")})");
                return (withMeta, null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Write("pipeline: metadata error " + ex.GetType().Name);
        }
        PdfStager.TryDelete(target);
        FileLog.Write("pipeline: metadata not applied");
        return (pdf, "Document metadata not applied.");
    }

    /// <summary>PDF passthrough is used as-is; OXPS is either deferred to TrayHost (GhostXPS) or converted via XpsToPdf.</summary>
    private async Task<(StagedPayload Payload, bool WasPdf)> StageAsPdfAsync(
        IWorkflowJobContext job, SeelenSettings s, int stageCount, bool deferOxps,
        Action<ProgressStage, int, int, double?> emit, CancellationToken ct)
    {
        FileLog.Write($"pipeline: stage job={job.JobId} Receiving (1/{stageCount})");
        var receiveProgress = new SyncProgress<double?>(frac => emit(ProgressStage.Receiving, 1, stageCount, frac));

        StagedInput raw;
        await using (var input = await job.OpenPayloadAsync(ct).ConfigureAwait(false))
        {
            try
            {
                raw = await PdfStager.StageAsync(input, stagingDir, s.MaxPayloadBytes, receiveProgress, ct).ConfigureAwait(false);
            }
            catch (UnsupportedPayloadException ex)
            {
                SeelenPsaEventSource.Log.JobInputFormat(job.ContentType, ex.Detected);
                throw;
            }
        }
        SeelenPsaEventSource.Log.JobInputFormat(job.ContentType, raw.ContentType);

        if (raw.IsPdf)
        {
            try { return (await PdfStager.SealPdfAsync(raw.Path, raw.Sha256Hex, ct).ConfigureAwait(false), true); }
            catch { PdfStager.TryDelete(raw.Path); throw; }
        }

        if (deferOxps && raw.ContentType is PdfStager.Oxps or PdfStager.PostScript)
        {
            return (new StagedPayload(raw.Path, raw.Length, raw.Sha256Hex ?? ""), false);
        }

        FileLog.Write($"pipeline: stage job={job.JobId} Converting (2/{stageCount})");
        emit(ProgressStage.Converting, 2, stageCount, null);

        var pdfPath = Path.Combine(stagingDir, Guid.NewGuid().ToString("N") + ".pdf");
        try
        {
            string? streamSha = null;
            if (raw.IsPostScript)
            {
                var gs = PdfArchiverFactory.CreateGhostscriptDefault(stagingDir)
                    ?? throw new InvalidOperationException("Ghostscript is required to convert PostScript jobs.");
                var res = await gs.ConvertPostScriptToPdfAsync(raw.Path, pdfPath, ct).ConfigureAwait(false);
                if (!res.Applied) throw new InvalidOperationException(res.Detail ?? "PostScript conversion failed.");
            }
            else
            {
                await using (var xps = new FileStream(raw.Path, new FileStreamOptions
                {
                    Mode = FileMode.Open, Access = FileAccess.Read, Share = FileShare.Read,
                    Options = FileOptions.Asynchronous | FileOptions.RandomAccess, BufferSize = 131072,
                }))
                await using (var pdf = new FileStream(pdfPath, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan, BufferSize = 131072,
                }))
                using (var hashingPdf = new HashingWriteStream(pdf))
                {
                    await job.ConvertXpsToPdfAsync(xps, hashingPdf, ct).ConfigureAwait(false);
                    await hashingPdf.FlushAsync(ct).ConfigureAwait(false);
                    if (hashingPdf.CanTrustHash)
                        streamSha = hashingPdf.GetHashHex().ToUpperInvariant();
                }
            }
            var sealedPdf = await PdfStager.SealPdfAsync(pdfPath, streamSha, ct).ConfigureAwait(false);
            PdfStager.TryDelete(raw.Path);
            return (sealedPdf, false);
        }
        catch
        {
            PdfStager.TryDelete(raw.Path);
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

    /// <summary>Synchronous IProgress&lt;T&gt; so reports arrive in order without SynchronizationContext hopping.</summary>
    private sealed class SyncProgress<T>(Action<T> handler) : IProgress<T>
    {
        public void Report(T value) => handler(value);
    }
}
