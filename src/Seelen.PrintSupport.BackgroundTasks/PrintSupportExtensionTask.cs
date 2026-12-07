using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Ipp;
using Seelen.PrintSupport.Core.Schema;
using Windows.ApplicationModel.Background;
using Windows.Data.Xml.Dom;
using Windows.Graphics.Printing.PrintSupport;

namespace Seelen.PrintSupport.BackgroundTasks;

public sealed class PrintSupportExtensionTask : IBackgroundTask
{
    private const string TaskName = nameof(PrintSupportExtensionTask);
    private static readonly TimeSpan PdcBudget = TimeSpan.FromSeconds(20);

    // Windows rejects custom-namespace features in the PDC of a PSA virtual printer (install and update both fail
    // with 0x80040004), so once that is seen for a printer it is not retried and the manifest PDC stays as is.
    private const int PdcUpdateNotSupported = unchecked((int)0x80040004);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> PdcUnsupported = new();

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _shutdown = new();
    private readonly IIppAttributeService _ipp = new IppAttributeService(TimeSpan.FromSeconds(10));
    private readonly IPrintSchemaService _schema = new PrintSchemaService();

    private BackgroundTaskDeferral? _deferral;
    private PrintSupportExtensionSession? _session;
    private bool _finished;

    public void Run(IBackgroundTaskInstance taskInstance)
    {
        _deferral = taskInstance.GetDeferral();
        taskInstance.Canceled += (_, reason) => Finish(reason.ToString());
        SeelenPsaEventSource.Log.TaskStarted(TaskName);

        if (taskInstance.TriggerDetails is not PrintSupportExtensionTriggerDetails details)
        {
            SeelenPsaEventSource.Log.Error(TaskName, "TriggerDetails is not PrintSupportExtensionTriggerDetails");
            Finish("bad trigger");
            return;
        }

        lock (_gate)
        {
            if (_finished) return;
            _session = details.Session;
            _session.PrintDeviceCapabilitiesChanged += OnPdcChanged;
            _session.PrintTicketValidationRequested += OnPrintTicketValidationRequested;
            _session.CommunicationErrorDetected += OnCommunicationError;
            _session.Start(); // events are only delivered after Start()
        }
        // The deferral is held until the platform cancels the task, which keeps the session alive.
    }

    private void Finish(string reason)
    {
        BackgroundTaskDeferral? deferral;
        lock (_gate)
        {
            if (_finished) return;
            _finished = true;
            if (_session is not null)
            {
                _session.PrintDeviceCapabilitiesChanged -= OnPdcChanged;
                _session.PrintTicketValidationRequested -= OnPrintTicketValidationRequested;
                _session.CommunicationErrorDetected -= OnCommunicationError;
                _session = null;
            }
            deferral = _deferral;
            _deferral = null;
        }
        try { _shutdown.Cancel(); } catch (ObjectDisposedException) { }
        _shutdown.Dispose();
        SeelenPsaEventSource.Log.TaskStopped(TaskName, reason);
        deferral?.Complete();
    }

    private static void OnCommunicationError(PrintSupportExtensionSession sender, PrintSupportCommunicationErrorDetectedEventArgs args)
        => SeelenPsaEventSource.Log.Error(TaskName, "Printer communication error detected");

    // ---- PDC ----
    private async void OnPdcChanged(PrintSupportExtensionSession sender, PrintSupportPrintDeviceCapabilitiesChangedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var printer = sender.Printer;
            var printerName = SafePrinterName(printer);
            SeelenPsaEventSource.Log.PdcChangedStart(printerName);
            if (PdcUnsupported.ContainsKey(printerName)) return; // known limitation, nothing to do

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_shutdown.Token);
            cts.CancelAfter(PdcBudget);

            IppSnapshot snapshot;
            try
            {
                snapshot = await _ipp.ReadSnapshotAsync(printer, cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is TimeoutException or OperationCanceledException or InvalidOperationException
                                          or System.Runtime.InteropServices.COMException)
            {
                // Printer offline, slow, or a virtual queue with IPP disabled: still expose Seelen features.
                SeelenPsaEventSource.Log.Error("ReadSnapshot", ex.GetType().Name);
                snapshot = IppSnapshot.Empty;
            }

            var current = args.GetCurrentPrintDeviceCapabilities().GetXml();
            var mutated = _schema.ApplySeelenFeatures(current, snapshot, new SeelenCapabilityProfile());

            var updated = new XmlDocument();
            updated.LoadXml(mutated.Xml);
            try
            {
                args.UpdatePrintDeviceCapabilities(updated);
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == PdcUpdateNotSupported)
            {
                PdcUnsupported[printerName] = true;
                FileLog.Write($"PDC update not supported for '{printerName}' (0x80040004): keeping the manifest PDC; settings are kept in local settings instead");
            }
        }
        catch (Exception ex)
        {
            // On failure the platform keeps the current PDC.
            SeelenPsaEventSource.Log.Error("OnPdcChanged", ex.ToString());
        }
        finally
        {
            deferral.Complete();
        }
    }

    // ---- Ticket validation ----
    private async void OnPrintTicketValidationRequested(
        PrintSupportExtensionSession sender, PrintSupportPrintTicketValidationRequestedEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            var ticket = args.PrintTicket;

            // No ticket.ValidateAsync() here: it re-enters this handler through the platform and loops forever
            // (thousands of requests per minute, which froze the print dialog).
            // Seelen feature constraints
            var selection = SeelenTicketIo.TryRead(ticket);
            if (selection is null)
            {
                args.SetPrintTicketValidationStatus(WorkflowPrintTicketValidationStatus.Resolved);
                return;
            }

            var outcome = SeelenTicketRules.Evaluate(selection);
            Report(args, outcome.Status switch
            {
                TicketRuleStatus.Resolved => WorkflowPrintTicketValidationStatus.Resolved,
                TicketRuleStatus.Conflicting => WorkflowPrintTicketValidationStatus.Conflicting,
                _ => WorkflowPrintTicketValidationStatus.Invalid,
            }, outcome.Detail);
        }
        catch (OperationCanceledException)
        {
            Report(args, WorkflowPrintTicketValidationStatus.Resolved, "canceled, accepting ticket");
        }
        catch (Exception ex)
        {
            // Fail open: a bug in Seelen rules must not block printing.
            SeelenPsaEventSource.Log.Error("OnPrintTicketValidationRequested", ex.ToString());
            Report(args, WorkflowPrintTicketValidationStatus.Resolved, "exception, accepting ticket");
        }
        finally
        {
            deferral.Complete();
        }
    }

    private static void Report(PrintSupportPrintTicketValidationRequestedEventArgs args,
                               WorkflowPrintTicketValidationStatus status, string detail)
    {
        args.SetPrintTicketValidationStatus(status);
        SeelenPsaEventSource.Log.TicketValidated(status.ToString(), detail);
    }

    private static string SafePrinterName(Windows.Devices.Printers.IppPrintDevice? printer)
    {
        try { return printer?.PrinterName ?? "<unknown>"; }
        catch (Exception) { return "<unknown>"; }
    }
}
