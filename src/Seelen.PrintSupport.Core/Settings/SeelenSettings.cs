using Windows.Storage;

namespace Seelen.PrintSupport.Core.Settings;

public sealed record SeelenSettings(
    bool AutoRoute = true,
    bool PdfA = false,
    bool SilentExport = false,
    bool Watermark = false,
    string WatermarkText = "",
    string? WorkspaceFolder = null,
    long MaxPayloadBytes = 2L * 1024 * 1024 * 1024);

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
            MaxPayloadBytes: max > 0 ? max : d.MaxPayloadBytes);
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
    }

    private static T Get<T>(string key, T fallback) =>
        Values.TryGetValue(Prefix + key, out var o) && o is T t ? t : fallback;
}
