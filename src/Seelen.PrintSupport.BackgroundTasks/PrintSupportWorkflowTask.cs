using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Schema;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;
using Windows.ApplicationModel.Background;
using Windows.Graphics.Printing.Workflow;
using Windows.Storage;

namespace Seelen.PrintSupport.BackgroundTasks;

/// <summary>Serves both windows.printSupportWorkflow (physical IPP printers) and windows.printSupportVirtualPrinterWorkflow.</summary>
public sealed class PrintSupportWorkflowTask : IBackgroundTask
{
    private const string TaskName = nameof(PrintSupportWorkflowTask);

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly ISettingsStore _settings = new LocalSettingsStore();
    private readonly ISeelenWorkflowDispatcher _dispatcher;
    private readonly string _stagingDir = Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "staging");
    private readonly Core.Pdfa.IPdfArchiver? _archiver;
    private readonly Core.Pdfa.IPdfMetadataWriter _metadataWriter = new Core.Pdfa.ITextMetadataWriter();

    private BackgroundTaskDeferral? _deferral;
    private PrintWorkflowJobBackgroundSession? _jobSession;
    private PrintWorkflowVirtualPrinterSession? _virtualSession;
    private bool _finishWhenIdle;
    private bool _finished;
    private int _inFlight;

    public PrintSupportWorkflowTask()
    {
        FileLog.Write("PrintSupportWorkflowTask constructed");
        _dispatcher = new ResilientSeelenDispatcher(new NamedPipeSeelenDispatcher(), new FolderSeelenDispatcher(_settings));
        _archiver = Core.Pdfa.PdfArchiverFactory.CreateDefault(_stagingDir);
    }

    public void Run(IBackgroundTaskInstance taskInstance)
    {
        _deferral = taskInstance.GetDeferral();
        FileLog.Write("Run: trigger=" + taskInstance.TriggerDetails?.GetType().Name);
        taskInstance.Canceled += (_, reason) => Finish(reason.ToString());
        SeelenPsaEventSource.Log.TaskStarted(TaskName);
        PdfStager.PurgeStale(_stagingDir, TimeSpan.FromHours(24));
        PdfStager.PurgeStale(PendingSaveStore.DefaultDir, TimeSpan.FromHours(24));

        bool badTrigger = false;
        lock (_gate)
        {
            if (_finished) return;
            switch (taskInstance.TriggerDetails)
            {
                case PrintWorkflowVirtualPrinterTriggerDetails vp:
                    _finishWhenIdle = true; // one data event per job; end the task when it is done
                    _virtualSession = vp.VirtualPrinterSession;
                    _virtualSession.VirtualPrinterDataAvailable += OnVirtualPrinterData;
                    _virtualSession.Start();
                    break;
                case PrintWorkflowJobTriggerDetails job:
                    _jobSession = job.PrintWorkflowJobSession;
                    _jobSession.PdlModificationRequested += OnPdlModificationRequested;
                    _jobSession.Start();
                    break;
                default:
                    badTrigger = true;
                    break;
            }
        }
        if (badTrigger)
        {
            SeelenPsaEventSource.Log.Error(TaskName, "Unsupported trigger details");
            Finish("bad trigger");
        }
    }

    // ---- Virtual printer: capture the job as PDF and route it to Seelen ----
    private async void OnVirtualPrinterData(PrintWorkflowVirtualPrinterSession sender,
                                            PrintWorkflowVirtualPrinterDataAvailableEventArgs args)
    {
        Interlocked.Increment(ref _inFlight);
        try
        {
            FileLog.Configure(_settings.Load());
            FileLog.Write("VirtualPrinterDataAvailable");
            var ctx = new VirtualPrinterJobContext(args, SafePrinterName(sender));
            var gsRoot = Path.Combine(Windows.ApplicationModel.Package.Current.InstalledPath, "gs");
            var canDeferToUi = new Seelen.PrintSupport.Core.Pdfa.GhostxpsConverter(gsRoot, _stagingDir).IsAvailable
                            || new Seelen.PrintSupport.Core.Pdfa.GhostscriptPdfaConverter(gsRoot, _stagingDir).IsAvailable;
            var pipeline = new SeelenJobPipeline(
                _settings, _dispatcher, _stagingDir,
                pendingDir: PendingSaveStore.DefaultDir,
                archiver: _archiver,
                metadataWriter: _metadataWriter,
                progress: JobProgressIpc.CreateReporter(),
                deferOxpsToUi: canDeferToUi);
            await pipeline.RunAsync(ctx, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SeelenPsaEventSource.Log.Error(TaskName, ex.GetType().Name + ": " + ex.Message);
            try { args.CompleteJob(PrintWorkflowSubmittedStatus.Failed); }
            catch (Exception) { }
        }
        finally
        {
            if (Interlocked.Decrement(ref _inFlight) == 0 && _finishWhenIdle) Finish("idle");
        }
    }

    // ---- Physical IPP printers: forward the PDL unchanged, tee a PDF copy to Seelen ----
    private async void OnPdlModificationRequested(PrintWorkflowJobBackgroundSession sender,
                                                  PrintWorkflowPdlModificationRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var s = _settings.Load();
            FileLog.Configure(s);

            // No UI here: there is nothing to ask for a physical printer, and a UI launch would end the job
            // without ever forwarding it to the printer. The Save as prompt belongs to the virtual printer only.
            await RelayAsync(args, s, _shutdown.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            SeelenPsaEventSource.Log.Error(TaskName, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private async Task RelayAsync(PrintWorkflowPdlModificationRequestedEventArgs args, SeelenSettings s, CancellationToken ct)
    {
        var contentType = args.SourceContent.ContentType;
        var target = args.CreateJobOnPrinter(contentType);
        var status = PrintWorkflowSubmittedStatus.Failed;
        StagedPayload? staged = null;
        try
        {
            await using var input = args.SourceContent.GetInputStream().AsStreamForRead(0);
            await using var output = target.GetOutputStream().AsStreamForWrite(0);

            bool route = s.AutoRoute && string.Equals(contentType, PdfStager.Pdf, StringComparison.OrdinalIgnoreCase);
            if (route)
            {
                // Spool once to disk, then feed both the printer and Seelen from that copy.
                var raw = await PdfStager.StageAsync(input, _stagingDir, s.MaxPayloadBytes, ct).ConfigureAwait(false);
                staged = await PdfStager.SealPdfAsync(raw.Path, ct).ConfigureAwait(false);
                await using (var file = staged.OpenRead())
                    await file.CopyToAsync(output, 64 * 1024, ct).ConfigureAwait(false);
            }
            else
            {
                await input.CopyToAsync(output, 64 * 1024, ct).ConfigureAwait(false);
            }
            await output.FlushAsync(ct).ConfigureAwait(false);
            status = PrintWorkflowSubmittedStatus.Succeeded;
        }
        catch (OperationCanceledException)
        {
            status = PrintWorkflowSubmittedStatus.Canceled;
            throw;
        }
        finally
        {
            target.CompleteStreamSubmission(status); // the printer job always gets a verdict
        }

        // Seelen hand-off happens after the printer has its data; its failure never affects printing.
        if (staged is null) return;
        try
        {
            var routing = new Core.Contracts.SeelenRouting(s.AutoRoute, s.PdfA, s.SilentExport, s.Watermark,
                s.Watermark ? s.WatermarkText : null);
            var envelope = new Core.Contracts.SeelenJobEnvelope(
                Core.Contracts.SeelenJobEnvelope.CurrentProtocolVersion, Guid.NewGuid().ToString("N"),
                Trim(args.Configuration.JobTitle, 256), Trim(args.Configuration.SourceAppDisplayName, 128),
                null, PdfStager.Pdf, staged.Length, staged.Sha256Hex, DateTimeOffset.UtcNow, routing);
            var result = await _dispatcher.DispatchAsync(envelope, staged, ct).ConfigureAwait(false);
            SeelenPsaEventSource.Log.IpcHandoff(envelope.JobId, result.Transport.ToString(), staged.Length);
            PdfStager.TryDelete(staged.Path);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.Error(TaskName, "Seelen copy failed: " + ex.GetType().Name);
        }
    }

    private static string? Trim(string? value, int max)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var v = value.Length > max ? value[..max] : value;
        return string.Create(v.Length, v, static (span, src) =>
        {
            for (int i = 0; i < span.Length; i++) span[i] = char.IsControl(src[i]) ? ' ' : src[i];
        });
    }

    private static string SafePrinterName(PrintWorkflowVirtualPrinterSession session)
    {
        try { return session.Printer?.PrinterName ?? ""; }
        catch (Exception) { return ""; }
    }

    private void Finish(string reason)
    {
        BackgroundTaskDeferral? deferral;
        lock (_gate)
        {
            if (_finished) return;
            _finished = true;
            if (_virtualSession is not null) _virtualSession.VirtualPrinterDataAvailable -= OnVirtualPrinterData;
            if (_jobSession is not null) _jobSession.PdlModificationRequested -= OnPdlModificationRequested;
            _virtualSession = null;
            _jobSession = null;
            deferral = _deferral;
            _deferral = null;
        }
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        _shutdown.Dispose();
        SeelenPsaEventSource.Log.TaskStopped(TaskName, reason);
        deferral?.Complete();
    }
}

// ---------------- WinRT adapter (the only platform-bound surface of the virtual-printer path) ----------------

internal sealed class VirtualPrinterJobContext(PrintWorkflowVirtualPrinterDataAvailableEventArgs args, string printerName)
    : IWorkflowJobContext
{
    private SeelenTicketSelection? _ticket;
    private bool _ticketRead;

    public string JobId { get; } = Guid.NewGuid().ToString("N");
    public string? Title => args.Configuration.JobTitle;
    public string? SourceApp => args.Configuration.SourceAppDisplayName;
    public string? PrinterName => string.IsNullOrEmpty(printerName) ? null : printerName;
    public string ContentType => args.SourceContent.ContentType;
    public bool IsUiLaunchEnabled => args.UILauncher.IsUILaunchEnabled();

    public SeelenTicketSelection? Ticket
    {
        get
        {
            if (!_ticketRead) { _ticket = SeelenTicketIo.TryRead(args.GetJobPrintTicket()); _ticketRead = true; }
            return _ticket;
        }
    }

    public ValueTask<Stream> OpenPayloadAsync(CancellationToken ct)
        => ValueTask.FromResult(args.SourceContent.GetInputStream().AsStreamForRead(0));

    public async ValueTask ConvertXpsToPdfAsync(Stream xpsInput, Stream pdfOutput, CancellationToken ct)
    {
        var converter = args.GetPdlConverter(PrintWorkflowPdlConversionType.XpsToPdf);
        await converter.ConvertPdlAsync(args.GetJobPrintTicket(), xpsInput.AsInputStream(), pdfOutput.AsOutputStream())
                       .AsTask(ct).ConfigureAwait(false);
    }

    public async ValueTask<bool> LaunchUiAndCompleteAsync(CancellationToken ct)
    {
        var status = await args.UILauncher.LaunchAndCompleteUIAsync().AsTask(ct).ConfigureAwait(false);
        return status != PrintWorkflowUICompletionStatus.LaunchFailed;
    }

    public void Complete(JobOutcome outcome) => args.CompleteJob(outcome switch
    {
        JobOutcome.Succeeded => PrintWorkflowSubmittedStatus.Succeeded,
        JobOutcome.Canceled => PrintWorkflowSubmittedStatus.Canceled,
        _ => PrintWorkflowSubmittedStatus.Failed,
    });
}
