using Seelen.PrintSupport.Core.Diagnostics;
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
    string DocLanguage = "",
    string DefaultProfileId = "default",
    bool LockProfileSelection = false,
    bool OcrEnabled = false,
    bool EmitOaisSidecar = false,
    LogLevel LogLevel = LogLevel.Info,
    bool SyslogEnabled = false,
    string SyslogHost = "",
    int SyslogPort = 6514,
    bool SyslogUseTls = true,
    string AppTheme = "System",
    string UiLanguage = "",
    bool AlwaysOnTop = true,
    int LogMaxSizeMb = 2,
    int LogMaxArchives = 5,
    bool DisableLocalIppServer = false);

public interface ISettingsStore
{
    SeelenSettings Load();
    void Save(SeelenSettings settings);
    EffectiveSettings LoadEffective() => new(Load(), new Dictionary<string, SettingSource>());
}

/// <summary>Per-user settings in the packaged app's LocalSettings (shared by UI and background tasks).</summary>
public sealed class LocalSettingsStore : ISettingsStore
{
    private const string Prefix = "seelen.";

    private static IDictionary<string, object> Values => ApplicationData.Current.LocalSettings.Values;

    public SeelenSettings Load() => LoadEffective().Values;

    public EffectiveSettings LoadEffective()
    {
        var d = new SeelenSettings();
        var userSources = new Dictionary<string, SettingSource>(StringComparer.Ordinal);
        void Track(string key, string storageKey) =>
            userSources[key] = Values.ContainsKey(Prefix + storageKey) ? SettingSource.User : SettingSource.Default;

        Track(SettingKeys.AutoRoute, "autoRoute");
        Track(SettingKeys.PdfA, "pdfA");
        Track(SettingKeys.SilentExport, "silentExport");
        Track(SettingKeys.WorkspaceFolder, "workspaceFolder");
        Track(SettingKeys.MaxPayloadBytes, "maxPayloadBytes");
        Track(SettingKeys.PdfALevel, "pdfALevel");
        Track(SettingKeys.ResolutionDpi, "resolutionDpi");
        Track(SettingKeys.Sides, "sides");
        Track(SettingKeys.ApplyMetadata, "applyMetadata");
        Track(SettingKeys.DocAuthor, "docAuthor");
        Track(SettingKeys.DocSubject, "docSubject");
        Track(SettingKeys.DocKeywords, "docKeywords");
        Track(SettingKeys.DocLanguage, "docLanguage");
        Track(SettingKeys.DefaultProfileId, "defaultProfileId");
        Track(SettingKeys.LockProfileSelection, "lockProfileSelection");
        Track(SettingKeys.OcrEnabled, "ocrEnabled");
        Track(SettingKeys.EmitOaisSidecar, "emitOaisSidecar");
        Track(SettingKeys.LogLevel, "logLevel");
        Track(SettingKeys.SyslogEnabled, "syslogEnabled");
        Track(SettingKeys.SyslogHost, "syslogHost");
        Track(SettingKeys.SyslogPort, "syslogPort");
        Track(SettingKeys.SyslogUseTls, "syslogUseTls");
        Track(SettingKeys.DisableLocalIppServer, "disableLocalIppServer");

        var max = Get("maxPayloadBytes", d.MaxPayloadBytes);
        var user = new SeelenSettings(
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
            DocLanguage: DocumentMetadata.NormalizeLanguage(Get("docLanguage", d.DocLanguage)),
            DefaultProfileId: Get("defaultProfileId", d.DefaultProfileId),
            LockProfileSelection: Get("lockProfileSelection", d.LockProfileSelection),
            OcrEnabled: Get("ocrEnabled", d.OcrEnabled),
            EmitOaisSidecar: Get("emitOaisSidecar", d.EmitOaisSidecar),
            LogLevel: Enum.TryParse<LogLevel>(Get("logLevel", ""), out var ll) && Enum.IsDefined(ll) ? ll : d.LogLevel,
            SyslogEnabled: Get("syslogEnabled", d.SyslogEnabled),
            SyslogHost: Get("syslogHost", d.SyslogHost),
            SyslogPort: Get("syslogPort", d.SyslogPort),
            SyslogUseTls: Get("syslogUseTls", d.SyslogUseTls),
            AppTheme: NormalizeTheme(Get("appTheme", d.AppTheme)),
            UiLanguage: NormalizeUiLanguage(Get("uiLanguage", d.UiLanguage)),
            AlwaysOnTop: Get("alwaysOnTop", d.AlwaysOnTop),
            LogMaxSizeMb: Math.Clamp(Get("logMaxSizeMb", d.LogMaxSizeMb), 1, 50),
            LogMaxArchives: Math.Clamp(Get("logMaxArchives", d.LogMaxArchives), 1, 20),
            DisableLocalIppServer: Get("disableLocalIppServer", d.DisableLocalIppServer));

        return SeelenPolicyStore.Resolve(user, userSources);
    }

    public void Save(SeelenSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var effective = LoadEffective();
        var v = Values;
        if (!effective.IsLocked(SettingKeys.AutoRoute)) v[Prefix + "autoRoute"] = settings.AutoRoute;
        if (!effective.IsLocked(SettingKeys.PdfA)) v[Prefix + "pdfA"] = settings.PdfA;
        if (!effective.IsLocked(SettingKeys.SilentExport)) v[Prefix + "silentExport"] = settings.SilentExport;
        v[Prefix + "watermark"] = settings.Watermark;
        v[Prefix + "watermarkText"] = settings.WatermarkText ?? "";
        if (!effective.IsLocked(SettingKeys.WorkspaceFolder)) v[Prefix + "workspaceFolder"] = settings.WorkspaceFolder ?? "";
        if (!effective.IsLocked(SettingKeys.MaxPayloadBytes)) v[Prefix + "maxPayloadBytes"] = settings.MaxPayloadBytes;
        if (!effective.IsLocked(SettingKeys.PdfALevel)) v[Prefix + "pdfALevel"] = settings.PdfALevel.ToString();
        if (!effective.IsLocked(SettingKeys.ResolutionDpi)) v[Prefix + "resolutionDpi"] = PrintLayoutOptions.NormalizeResolution(settings.ResolutionDpi);
        if (!effective.IsLocked(SettingKeys.Sides)) v[Prefix + "sides"] = PrintLayoutOptions.NormalizeSides(settings.Sides);
        if (!effective.IsLocked(SettingKeys.ApplyMetadata)) v[Prefix + "applyMetadata"] = settings.ApplyMetadata;
        if (!effective.IsLocked(SettingKeys.DocAuthor)) v[Prefix + "docAuthor"] = DocumentMetadata.Clean(settings.DocAuthor, DocumentMetadata.MaxAuthor);
        if (!effective.IsLocked(SettingKeys.DocSubject)) v[Prefix + "docSubject"] = DocumentMetadata.Clean(settings.DocSubject, DocumentMetadata.MaxSubject);
        if (!effective.IsLocked(SettingKeys.DocKeywords)) v[Prefix + "docKeywords"] = DocumentMetadata.Clean(settings.DocKeywords, DocumentMetadata.MaxKeywords);
        if (!effective.IsLocked(SettingKeys.DocLanguage)) v[Prefix + "docLanguage"] = DocumentMetadata.NormalizeLanguage(settings.DocLanguage);
        if (!effective.IsLocked(SettingKeys.LogLevel)) v[Prefix + "logLevel"] = settings.LogLevel.ToString();
        if (!effective.IsLocked(SettingKeys.SyslogEnabled)) v[Prefix + "syslogEnabled"] = settings.SyslogEnabled;
        if (!effective.IsLocked(SettingKeys.SyslogHost)) v[Prefix + "syslogHost"] = (settings.SyslogHost ?? "").Trim();
        if (!effective.IsLocked(SettingKeys.SyslogPort)) v[Prefix + "syslogPort"] = Math.Clamp(settings.SyslogPort, 1, 65535);
        if (!effective.IsLocked(SettingKeys.SyslogUseTls)) v[Prefix + "syslogUseTls"] = settings.SyslogUseTls;
        v[Prefix + "appTheme"] = NormalizeTheme(settings.AppTheme);
        v[Prefix + "uiLanguage"] = NormalizeUiLanguage(settings.UiLanguage);
        v[Prefix + "alwaysOnTop"] = settings.AlwaysOnTop;
        v[Prefix + "logMaxSizeMb"] = Math.Clamp(settings.LogMaxSizeMb, 1, 50);
        v[Prefix + "logMaxArchives"] = Math.Clamp(settings.LogMaxArchives, 1, 20);
        if (!effective.IsLocked(SettingKeys.DisableLocalIppServer)) v[Prefix + "disableLocalIppServer"] = settings.DisableLocalIppServer;
    }

    private static string NormalizeTheme(string? value) => value?.Trim() switch
    {
        "Light" => "Light",
        "Dark" => "Dark",
        _ => "System",
    };

    private static string NormalizeUiLanguage(string? value) => value?.Trim() switch
    {
        "pt-PT" => "pt-PT",
        "en-US" => "en-US",
        _ => "",
    };

    private static T Get<T>(string key, T fallback) =>
        Values.TryGetValue(Prefix + key, out var o) && o is T t ? t : fallback;
}
