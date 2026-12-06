using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Schema;
using Seelen.PrintSupport.Core.Settings;
using Windows.Devices.Printers;
using Windows.Graphics.Printing.PrintSupport;

namespace Seelen.PrintSupport.App;

public sealed record SettingsApplyResult(bool Succeeded, string? Message);

public interface ISettingsSession
{
    bool IsStandalone { get; }
    IppPrintDevice? Printer { get; }
    string PrinterName { get; }
    string? DocumentTitle { get; }
    bool IsUserDefaultsMode { get; }
    SeelenTicketSelection? ReadSelection();
    PrintLayout? ReadLayout();
    ValueTask<SettingsApplyResult> ApplyAsync(SeelenTicketSelection selection, PrintLayout? layout, CancellationToken ct);
}

public sealed class StandaloneSettingsSession : ISettingsSession
{
    public bool IsStandalone => true;
    public IppPrintDevice? Printer => null;
    public string PrinterName => VirtualPrinterInstaller.PrinterName;
    public string? DocumentTitle => null;
    public bool IsUserDefaultsMode => true;
    public SeelenTicketSelection? ReadSelection() => null;
    public PrintLayout? ReadLayout() => null;
    public ValueTask<SettingsApplyResult> ApplyAsync(SeelenTicketSelection selection, PrintLayout? layout, CancellationToken ct)
        => ValueTask.FromResult(new SettingsApplyResult(true, null));
}

public sealed class PrintSupportSettingsSession(PrintSupportSettingsUISession session) : ISettingsSession
{
    public bool IsStandalone => false;

    public IppPrintDevice? Printer
    {
        get
        {
            try { return session.SessionInfo?.Printer; }
            catch (Exception) { return null; }
        }
    }

    public string PrinterName
    {
        get
        {
            try
            {
                var name = session.SessionInfo?.Printer?.PrinterName;
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch (Exception) { }
            return VirtualPrinterInstaller.PrinterName;
        }
    }

    public string? DocumentTitle
    {
        get
        {
            try
            {
                if (IsUserDefaultsMode) return null;
                var title = session.DocumentTitle;
                return string.IsNullOrWhiteSpace(title) ? null : title;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    public bool IsUserDefaultsMode
    {
        get
        {
            try { return session.LaunchKind == SettingsLaunchKind.UserDefaultPrintTicket; }
            catch (Exception) { return true; }
        }
    }

    public SeelenTicketSelection? ReadSelection()
    {
        try { return SeelenTicketIo.TryRead(session.SessionPrintTicket); }
        catch (Exception) { return null; }
    }

    public PrintLayout? ReadLayout()
    {
        try { return SeelenTicketIo.ReadLayout(session.SessionPrintTicket); }
        catch (Exception) { return null; }
    }

    public async ValueTask<SettingsApplyResult> ApplyAsync(SeelenTicketSelection selection, PrintLayout? layout, CancellationToken ct)
    {
        try
        {
            var ticket = session.SessionPrintTicket;
            if (ticket is null) return new SettingsApplyResult(true, null);

            if (!await SeelenTicketIo.ApplyAsync(ticket, selection, layout, ct))
                return new SettingsApplyResult(false, "The print system rejected these settings.");

            session.UpdatePrintTicket(ticket);
            return new SettingsApplyResult(true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.Error("SettingsApply", ex.GetType().Name + ": " + ex.Message);
            VirtualPrinterInstaller.Diag($"SettingsApply failed: {ex.GetType().Name} 0x{ex.HResult:X8} {ex.Message}");
            return new SettingsApplyResult(false, "Could not update the print ticket.");
        }
    }
}
