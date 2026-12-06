using System.Diagnostics.Tracing;

namespace Seelen.PrintSupport.Core.Diagnostics;

[EventSource(Name = "Seelen-PrintSupport-PSA")]
public sealed class SeelenPsaEventSource : EventSource
{
    public static readonly SeelenPsaEventSource Log = new();

    public static class Keywords
    {
        public const EventKeywords Spooler = (EventKeywords)0x1;
        public const EventKeywords Pdc     = (EventKeywords)0x2;
        public const EventKeywords Ipc     = (EventKeywords)0x4;
        public const EventKeywords Ipp     = (EventKeywords)0x8;
    }

    private SeelenPsaEventSource() { }

    [Event(1, Level = EventLevel.Informational, Keywords = Keywords.Spooler, Message = "{0} started")]
    public void TaskStarted(string task) { FileLog.Write(task + " started"); WriteEvent(1, task); }

    [Event(2, Level = EventLevel.Informational, Keywords = Keywords.Spooler, Message = "{0} stopped: {1}")]
    public void TaskStopped(string task, string reason) { FileLog.Write(task + " stopped: " + reason); WriteEvent(2, task, reason); }

    [Event(3, Level = EventLevel.Informational, Keywords = Keywords.Pdc, Message = "PDC changed for {0}")]
    public void PdcChangedStart(string printer) { FileLog.Write("PDC changed for " + printer); WriteEvent(3, printer); }

    [Event(4, Level = EventLevel.Informational, Keywords = Keywords.Pdc,
           Message = "PDC mutated: removed {0} options, added {1} features, {2} -> {3} chars")]
    public void PdcMutated(int optionsRemoved, int featuresAdded, int bytesBefore, int bytesAfter)
        => WriteEvent(4, optionsRemoved, featuresAdded, bytesBefore, bytesAfter);

    [Event(5, Level = EventLevel.Informational, Keywords = Keywords.Spooler, Message = "Ticket validation: {0} ({1})")]
    public void TicketValidated(string status, string detail) { FileLog.Write($"ticket validation {status} ({detail})"); WriteEvent(5, status, detail); }

    [Event(6, Level = EventLevel.Informational, Keywords = Keywords.Ipp, Message = "IPP read {0}: {1} attributes in {2} ms")]
    public void IppRead(string printer, int attributes, long elapsedMs) => WriteEvent(6, printer, attributes, elapsedMs);

    [Event(7, Level = EventLevel.Informational, Keywords = Keywords.Ipp, Message = "IPP write {0}: success={1}, errors={2}")]
    public void IppWrite(string printer, bool success, string errors) => WriteEvent(7, printer, success, errors);

    [Event(8, Level = EventLevel.Informational, Keywords = Keywords.Ipc, Message = "Seelen handoff {0} via {1}: {2} bytes")]
    public void IpcHandoff(string jobId, string transport, long bytes) { FileLog.Write($"handoff {jobId} via {transport}: {bytes} bytes"); WriteEvent(8, jobId, transport, bytes); }

    [Event(9, Level = EventLevel.Warning, Keywords = Keywords.Ipc, Message = "Seelen pipe unavailable ({0}), falling back to folder")]
    public void IpcFallback(string reason) { FileLog.Write("pipe fallback: " + reason); WriteEvent(9, reason); }

    [Event(10, Level = EventLevel.Error, Keywords = Keywords.Spooler, Message = "{0} failed: {1}")]
    public void Error(string operation, string message) { FileLog.Write("ERROR " + operation + ": " + message); WriteEvent(10, operation, message); }

    // Spike (option A): records which input format Windows actually delivers to the virtual printer.
    [Event(11, Level = EventLevel.Informational, Keywords = Keywords.Spooler,
           Message = "Job input: declared={0} sniffed={1}")]
    public void JobInputFormat(string declaredContentType, string sniffedFormat) { FileLog.Write($"job input declared={declaredContentType} sniffed={sniffedFormat}"); WriteEvent(11, declaredContentType, sniffedFormat); }
}
