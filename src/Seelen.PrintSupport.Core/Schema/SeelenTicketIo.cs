using Seelen.PrintSupport.Core.Diagnostics;
using Windows.Graphics.Printing.PrintTicket;

namespace Seelen.PrintSupport.Core.Schema;

/// <summary>Reads and writes the Seelen features of a WorkflowPrintTicket.</summary>
public static class SeelenTicketIo
{
    public static SeelenTicketSelection? TryRead(WorkflowPrintTicket? ticket)
    {
        if (ticket is null) return null;
        try
        {
            var caps = ticket.GetCapabilities();
        bool hasSeelenSchema = caps.GetFeature(PrintSchemaNames.Features.AutoRoute, PrintSchemaNames.SeelenUri) is not null;
        if (!hasSeelenSchema) return null;

        var watermark = IsOn(caps, PrintSchemaNames.Features.Watermark);
            var rawText = ReadText(ticket, PrintSchemaNames.Features.WatermarkText);
            var normalizedText = !watermark && string.Equals(rawText, PrintSchemaNames.WatermarkEmptySentinel, StringComparison.Ordinal)
                ? ""
                : rawText;
            return new SeelenTicketSelection(
                IsOn(caps, PrintSchemaNames.Features.AutoRoute),
                IsOn(caps, PrintSchemaNames.Features.PdfA),
                IsOn(caps, PrintSchemaNames.Features.SilentExport),
                watermark,
                normalizedText);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.Error(nameof(SeelenTicketIo), ex.GetType().Name);
            return null;
        }
    }

    /// <summary>Writes the selection into the ticket and asks the platform to validate it.</summary>
    public static async Task<bool> ApplyAsync(WorkflowPrintTicket ticket, SeelenTicketSelection s, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(s);
        var caps = ticket.GetCapabilities();
        bool hasSeelenSchema = caps.GetFeature(PrintSchemaNames.Features.AutoRoute, PrintSchemaNames.SeelenUri) is not null;
        if (hasSeelenSchema)
        {
            Select(caps, PrintSchemaNames.Features.AutoRoute, s.AutoRoute);
            Select(caps, PrintSchemaNames.Features.PdfA, s.PdfA);
            Select(caps, PrintSchemaNames.Features.SilentExport, s.SilentExport);
            Select(caps, PrintSchemaNames.Features.Watermark, s.Watermark);
            if (caps.GetParameterDefinition(PrintSchemaNames.Features.WatermarkText, PrintSchemaNames.SeelenUri) is not null)
            {
                var textToWrite = s.Watermark && !string.IsNullOrWhiteSpace(s.WatermarkText)
                    ? s.WatermarkText.Trim()
                    : PrintSchemaNames.WatermarkEmptySentinel;
                ticket.SetParameterInitializerAsString(PrintSchemaNames.Features.WatermarkText, PrintSchemaNames.SeelenUri, textToWrite);
            }
            await ticket.NotifyXmlChangedAsync().AsTask(ct).ConfigureAwait(false);
        }

        var validation = await ticket.ValidateAsync().AsTask(ct).ConfigureAwait(false);
        return validation.Validated;
    }

    private static bool IsOn(PrintTicketCapabilities caps, string feature) =>
        caps.GetFeature(feature, PrintSchemaNames.SeelenUri)?.GetSelectedOption() is { } o &&
        o.XmlNamespace == PrintSchemaNames.SeelenUri && o.Name == PrintSchemaNames.OptionOn;

    private static string? ReadText(WorkflowPrintTicket ticket, string name)
    {
        var value = ticket.GetParameterInitializer(name, PrintSchemaNames.SeelenUri)?.Value;
        return value is { Type: PrintTicketValueType.String } ? value.GetValueAsString() : null;
    }

    private static void Select(PrintTicketCapabilities caps, string featureName, bool on)
    {
        var feature = caps.GetFeature(featureName, PrintSchemaNames.SeelenUri);
        if (feature is null) return; // feature not exposed by the current PDC
        var option = feature.GetOption(on ? PrintSchemaNames.OptionOn : PrintSchemaNames.OptionOff, PrintSchemaNames.SeelenUri);
        if (option is not null) feature.SetSelectedOption(option);
    }
}
