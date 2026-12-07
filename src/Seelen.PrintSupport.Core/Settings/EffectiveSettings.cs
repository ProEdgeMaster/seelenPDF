namespace Seelen.PrintSupport.Core.Settings;

public enum SettingSource
{
    Default = 0,
    User = 1,
    UserPolicy = 2,
    MachinePolicy = 3,
}

public static class SettingKeys
{
    public const string AutoRoute = "AutoRoute";
    public const string PdfA = "PdfA";
    public const string PdfALevel = "PdfALevel";
    public const string SilentExport = "SilentExport";
    public const string WorkspaceFolder = "WorkspaceFolder";
    public const string MaxPayloadBytes = "MaxPayloadBytes";
    public const string ResolutionDpi = "ResolutionDpi";
    public const string Sides = "Sides";
    public const string ApplyMetadata = "ApplyMetadata";
    public const string DocAuthor = "DocAuthor";
    public const string DocSubject = "DocSubject";
    public const string DocKeywords = "DocKeywords";
    public const string DocLanguage = "DocLanguage";
    public const string DefaultProfileId = "DefaultProfileId";
    public const string LockProfileSelection = "LockProfileSelection";
    public const string OcrEnabled = "OcrEnabled";
    public const string EmitOaisSidecar = "EmitOaisSidecar";
    public const string LogLevel = "LogLevel";
    public const string SyslogEnabled = "SyslogEnabled";
    public const string SyslogHost = "SyslogHost";
    public const string SyslogPort = "SyslogPort";
    public const string SyslogUseTls = "SyslogUseTls";
    public const string DisableLocalIppServer = "DisableLocalIppServer";
}

public sealed record EffectiveSettings(
    SeelenSettings Values,
    IReadOnlyDictionary<string, SettingSource> Sources)
{
    public bool HasPolicies => Sources.Values.Any(s => s is SettingSource.UserPolicy or SettingSource.MachinePolicy);

    public bool IsLocked(string key) =>
        Sources.TryGetValue(key, out var s) && s is SettingSource.UserPolicy or SettingSource.MachinePolicy;
}
