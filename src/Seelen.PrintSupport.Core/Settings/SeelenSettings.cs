using Windows.Storage;

namespace Seelen.PrintSupport.Core.Settings;

/// <summary>PDF/A conformance targets offered to the user (ISO 19005-2 and -3, levels B and U).</summary>
public enum PdfALevel { PdfA2b = 0, PdfA2u = 1, PdfA3b = 2, PdfA3u = 3 }

public static class PdfALevels
{
    public static IReadOnlyList<PdfALevel> All { get; } = [PdfALevel.PdfA2b, PdfALevel.PdfA2u, PdfALevel.PdfA3b, PdfALevel.PdfA3u];

    /// <summary>ISO 19005 part (2 or 3).</summary>
    public static int Part(PdfALevel l) => l is PdfALevel.PdfA2b or PdfALevel.PdfA2u ? 2 : 3;

    /// <summary>XMP <c>pdfaid:conformance</c>: "B" or "U".</summary>
    public static string Conformance(PdfALevel l) => l is PdfALevel.PdfA2b or PdfALevel.PdfA3b ? "B" : "U";

    public static string Label(PdfALevel l) => $"PDF/A-{Part(l)}{Conformance(l).ToLowerInvariant()}";
}

public sealed record SeelenSettings(
    bool AutoRoute = true,
    bool PdfA = false,
    bool SilentExport = false,
    bool Watermark = false,
    string WatermarkText = "",
    string? WorkspaceFolder = null,
    long MaxPayloadBytes = 2L * 1024 * 1024 * 1024,
    PdfALevel PdfALevel = PdfALevel.PdfA2b,
    int ResolutionDpi = PrintLayoutOptions.DefaultResolutionDpi,
    string Sides = PrintLayoutOptions.DefaultSides,
    bool ApplyMetadata = true,
    string DocAuthor = "",
    string DocSubject = "",
    string DocKeywords = "",
    string DocLanguage = "");

public interface ISettingsStore
{
    SeelenSettings Load();
    void Save(SeelenSettings settings);
}

/// <summary>Per-user settings in the packaged app's LocalSettings (shared by UI and background tasks).</summary>
public sealed class LocalSettingsStore : ISettingsStore
{
    private const string Prefix = "seelen.";

    private static IDictionary<string, object> Values => ApplicationData.Current.LocalSettings.Values;

    public SeelenSettings Load()
    {
        var d = new SeelenSettings();
        var max = Get("maxPayloadBytes", d.MaxPayloadBytes);
        return new SeelenSettings(
            AutoRoute: Get("autoRoute", d.AutoRoute),
            PdfA: Get("pdfA", d.PdfA),
            SilentExport: Get("silentExport", d.SilentExport),
            Watermark: Get("watermark", d.Watermark),
            WatermarkText: Get("watermarkText", d.WatermarkText),
            WorkspaceFolder: Get("workspaceFolder", "") is { Length: > 0 } w ? w : null,
            MaxPayloadBytes: max > 0 ? max : d.MaxPayloadBytes,
            PdfALevel: Enum.TryParse<PdfALevel>(Get("pdfALevel", ""), out var lvl) && Enum.IsDefined(lvl) ? lvl : d.PdfALevel,
            ResolutionDpi: PrintLayoutOptions.NormalizeResolution(Get("resolutionDpi", d.ResolutionDpi)),
            Sides: PrintLayoutOptions.NormalizeSides(Get("sides", d.Sides)),
            ApplyMetadata: Get("applyMetadata", d.ApplyMetadata),
            DocAuthor: DocumentMetadata.Clean(Get("docAuthor", d.DocAuthor), DocumentMetadata.MaxAuthor),
            DocSubject: DocumentMetadata.Clean(Get("docSubject", d.DocSubject), DocumentMetadata.MaxSubject),
            DocKeywords: DocumentMetadata.Clean(Get("docKeywords", d.DocKeywords), DocumentMetadata.MaxKeywords),
            DocLanguage: DocumentMetadata.NormalizeLanguage(Get("docLanguage", d.DocLanguage)));
    }

    public void Save(SeelenSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var v = Values;
        v[Prefix + "autoRoute"] = settings.AutoRoute;
        v[Prefix + "pdfA"] = settings.PdfA;
        v[Prefix + "silentExport"] = settings.SilentExport;
        v[Prefix + "watermark"] = settings.Watermark;
        v[Prefix + "watermarkText"] = settings.WatermarkText ?? "";
        v[Prefix + "workspaceFolder"] = settings.WorkspaceFolder ?? "";
        v[Prefix + "maxPayloadBytes"] = settings.MaxPayloadBytes;
        v[Prefix + "pdfALevel"] = settings.PdfALevel.ToString();
        v[Prefix + "resolutionDpi"] = PrintLayoutOptions.NormalizeResolution(settings.ResolutionDpi);
        v[Prefix + "sides"] = PrintLayoutOptions.NormalizeSides(settings.Sides);
        v[Prefix + "applyMetadata"] = settings.ApplyMetadata;
        v[Prefix + "docAuthor"] = DocumentMetadata.Clean(settings.DocAuthor, DocumentMetadata.MaxAuthor);
        v[Prefix + "docSubject"] = DocumentMetadata.Clean(settings.DocSubject, DocumentMetadata.MaxSubject);
        v[Prefix + "docKeywords"] = DocumentMetadata.Clean(settings.DocKeywords, DocumentMetadata.MaxKeywords);
        v[Prefix + "docLanguage"] = DocumentMetadata.NormalizeLanguage(settings.DocLanguage);
    }

    private static T Get<T>(string key, T fallback) =>
        Values.TryGetValue(Prefix + key, out var o) && o is T t ? t : fallback;
}
