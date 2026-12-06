namespace Seelen.PrintSupport.Core.Schema;

public sealed record SeelenTicketSelection(
    bool AutoRoute, bool PdfA, bool SilentExport, bool Watermark, string? WatermarkText);

public enum TicketRuleStatus { Resolved, Conflicting, Invalid }

public sealed record TicketRuleResult(TicketRuleStatus Status, string Detail);

public static class SeelenTicketRules
{
    public static TicketRuleResult Evaluate(SeelenTicketSelection s)
    {
        ArgumentNullException.ThrowIfNull(s);

        if (s.Watermark)
        {
            var text = s.WatermarkText?.Trim();
            if (string.IsNullOrEmpty(text))
                return new(TicketRuleStatus.Conflicting, "Watermark is on but no text is set.");
            if (text.Length > PrintSchemaNames.WatermarkMaxLength)
                return new(TicketRuleStatus.Invalid, $"Watermark text exceeds {PrintSchemaNames.WatermarkMaxLength} characters.");
            if (text.Any(char.IsControl))
                return new(TicketRuleStatus.Invalid, "Watermark text contains control characters.");
        }
        if (s.PdfA && !s.AutoRoute && !s.SilentExport)
            return new(TicketRuleStatus.Conflicting, "PDF/A archival needs Auto-route or Silent export as its destination.");

        return new(TicketRuleStatus.Resolved, "ok");
    }
}
