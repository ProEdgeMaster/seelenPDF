using System.Security;
using Microsoft.Win32;
using Seelen.PrintSupport.Core.Diagnostics;

namespace Seelen.PrintSupport.Core.Settings;

/// <summary>Abstraction over Windows Registry policy hives for deterministic unit testing.</summary>
public interface IPolicyReader
{
    object? ReadValue(SettingSource scope, string valueName);
}

public sealed class RegistryPolicyReader : IPolicyReader
{
    public const string PolicySubKey = @"SOFTWARE\Policies\Seelen\PrintSupport";

    public object? ReadValue(SettingSource scope, string valueName)
    {
        var hive = scope switch
        {
            SettingSource.MachinePolicy => RegistryHive.LocalMachine,
            SettingSource.UserPolicy => RegistryHive.CurrentUser,
            _ => throw new ArgumentOutOfRangeException(nameof(scope))
        };

        try
        {
            using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
            using var subKey = baseKey.OpenSubKey(PolicySubKey, writable: false);
            return subKey?.GetValue(valueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        }
        catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException or IOException)
        {
            FileLog.Write($"policy: failed reading {hive}\\{PolicySubKey}\\{valueName} ({ex.GetType().Name})");
            return null;
        }
    }
}

/// <summary>
/// Resolves effective <see cref="SeelenSettings"/> with Windows Group Policy precedence:
/// Machine GPO (HKLM) &gt; User GPO (HKCU) &gt; User LocalSettings &gt; Defaults.
/// </summary>
public static class SeelenPolicyStore
{
    private static readonly RegistryPolicyReader DefaultReader = new();

    public static EffectiveSettings Resolve(
        SeelenSettings userSettings,
        IReadOnlyDictionary<string, SettingSource>? userSources = null,
        IPolicyReader? reader = null)
    {
        reader ??= DefaultReader;
        var sources = new Dictionary<string, SettingSource>(StringComparer.Ordinal);
        if (userSources is not null)
        {
            foreach (var kv in userSources)
                sources[kv.Key] = kv.Value;
        }

        T ResolveBoolOrValue<T>(string key, T userValue, Func<object, (bool Ok, T Value)> parser)
        {
            if (TryRead(reader, SettingSource.MachinePolicy, key, parser, out var machineVal))
            {
                sources[key] = SettingSource.MachinePolicy;
                return machineVal;
            }
            if (TryRead(reader, SettingSource.UserPolicy, key, parser, out var userPolVal))
            {
                sources[key] = SettingSource.UserPolicy;
                return userPolVal;
            }
            if (!sources.ContainsKey(key))
                sources[key] = SettingSource.Default;
            return userValue;
        }

        var effective = new SeelenSettings(
            AutoRoute: ResolveBoolOrValue(SettingKeys.AutoRoute, userSettings.AutoRoute, ParseBool),
            PdfA: ResolveBoolOrValue(SettingKeys.PdfA, userSettings.PdfA, ParseBool),
            SilentExport: ResolveBoolOrValue(SettingKeys.SilentExport, userSettings.SilentExport, ParseBool),
            Watermark: userSettings.Watermark,
            WatermarkText: userSettings.WatermarkText,
            WorkspaceFolder: ResolveBoolOrValue(SettingKeys.WorkspaceFolder, userSettings.WorkspaceFolder, ParseFolder),
            MaxPayloadBytes: ResolveBoolOrValue(SettingKeys.MaxPayloadBytes, userSettings.MaxPayloadBytes, ParsePositiveLong),
            PdfALevel: ResolveBoolOrValue(SettingKeys.PdfALevel, userSettings.PdfALevel, ParsePdfALevel),
            ResolutionDpi: ResolveBoolOrValue(SettingKeys.ResolutionDpi, userSettings.ResolutionDpi, ParseResolution),
            Sides: ResolveBoolOrValue(SettingKeys.Sides, userSettings.Sides, ParseSides),
            ApplyMetadata: ResolveBoolOrValue(SettingKeys.ApplyMetadata, userSettings.ApplyMetadata, ParseBool),
            DocAuthor: ResolveBoolOrValue(SettingKeys.DocAuthor, userSettings.DocAuthor, v => ParseCleanString(v, DocumentMetadata.MaxAuthor)),
            DocSubject: ResolveBoolOrValue(SettingKeys.DocSubject, userSettings.DocSubject, v => ParseCleanString(v, DocumentMetadata.MaxSubject)),
            DocKeywords: ResolveBoolOrValue(SettingKeys.DocKeywords, userSettings.DocKeywords, v => ParseCleanString(v, DocumentMetadata.MaxKeywords)),
            DocLanguage: ResolveBoolOrValue(SettingKeys.DocLanguage, userSettings.DocLanguage, ParseLanguage),
            DefaultProfileId: ResolveBoolOrValue(SettingKeys.DefaultProfileId, userSettings.DefaultProfileId, v => ParseCleanString(v, 64)),
            LockProfileSelection: ResolveBoolOrValue(SettingKeys.LockProfileSelection, userSettings.LockProfileSelection, ParseBool),
            OcrEnabled: ResolveBoolOrValue(SettingKeys.OcrEnabled, userSettings.OcrEnabled, ParseBool),
            EmitOaisSidecar: ResolveBoolOrValue(SettingKeys.EmitOaisSidecar, userSettings.EmitOaisSidecar, ParseBool),
            LogLevel: ResolveBoolOrValue(SettingKeys.LogLevel, userSettings.LogLevel, ParseLogLevel),
            SyslogEnabled: ResolveBoolOrValue(SettingKeys.SyslogEnabled, userSettings.SyslogEnabled, ParseBool),
            SyslogHost: ResolveBoolOrValue(SettingKeys.SyslogHost, userSettings.SyslogHost, v => ParseCleanString(v, 255)),
            SyslogPort: ResolveBoolOrValue(SettingKeys.SyslogPort, userSettings.SyslogPort, ParsePort),
            SyslogUseTls: ResolveBoolOrValue(SettingKeys.SyslogUseTls, userSettings.SyslogUseTls, ParseBool),
            DisableLocalIppServer: ResolveBoolOrValue(SettingKeys.DisableLocalIppServer, userSettings.DisableLocalIppServer, ParseBool));

        return new EffectiveSettings(effective, sources);
    }

    private static bool TryRead<T>(IPolicyReader reader, SettingSource scope, string key, Func<object, (bool Ok, T Value)> parser, out T value)
    {
        var raw = reader.ReadValue(scope, key);
        if (raw is not null)
        {
            var (ok, parsed) = parser(raw);
            if (ok)
            {
                value = parsed;
                return true;
            }
        }
        value = default!;
        return false;
    }

    private static (bool, bool) ParseBool(object raw) => raw switch
    {
        int i => (true, i != 0),
        long l => (true, l != 0),
        bool b => (true, b),
        string s when int.TryParse(s.Trim(), out var n) => (true, n != 0),
        string s when bool.TryParse(s.Trim(), out var b) => (true, b),
        _ => (false, false)
    };

    private static (bool, long) ParsePositiveLong(object raw)
    {
        long? n = raw switch
        {
            int i => i,
            long l => l,
            string s when long.TryParse(s.Trim(), out var parsed) => parsed,
            _ => null
        };
        return n is > 0 ? (true, n.Value) : (false, 0);
    }

    private static (bool, LogLevel) ParseLogLevel(object raw)
    {
        if (raw is int i && Enum.IsDefined(typeof(LogLevel), i))
            return (true, (LogLevel)i);
        if (raw is string s && Enum.TryParse<LogLevel>(s.Trim(), ignoreCase: true, out var lvl) && Enum.IsDefined(lvl))
            return (true, lvl);
        return (false, LogLevel.Info);
    }

    private static (bool, int) ParsePort(object raw)
    {
        int? n = raw switch
        {
            int i => i,
            string s when int.TryParse(s.Trim(), out var parsed) => parsed,
            _ => null
        };
        return n is > 0 and <= 65535 ? (true, n.Value) : (false, 6514);
    }

    private static (bool, PdfALevel) ParsePdfALevel(object raw)
    {
        if (raw is int i && Enum.IsDefined(typeof(PdfALevel), i))
            return (true, (PdfALevel)i);
        if (raw is string s && Enum.TryParse<PdfALevel>(s.Trim(), ignoreCase: true, out var lvl) && Enum.IsDefined(lvl))
            return (true, lvl);
        return (false, PdfALevel.PdfA2b);
    }

    private static (bool, int) ParseResolution(object raw) => raw switch
    {
        int i => (true, PrintLayoutOptions.NormalizeResolution(i)),
        string s when int.TryParse(s.Trim(), out var i) => (true, PrintLayoutOptions.NormalizeResolution(i)),
        _ => (false, PrintLayoutOptions.DefaultResolutionDpi)
    };

    private static (bool, string) ParseSides(object raw) =>
        raw is string s && !string.IsNullOrWhiteSpace(s)
            ? (true, PrintLayoutOptions.NormalizeSides(s.Trim()))
            : (false, PrintLayoutOptions.DefaultSides);

    private static (bool, string) ParseCleanString(object raw, int maxLen) =>
        raw is string s ? (true, DocumentMetadata.Clean(s, maxLen)) : (false, "");

    private static (bool, string) ParseLanguage(object raw) =>
        raw is string s ? (true, DocumentMetadata.NormalizeLanguage(s)) : (false, "");

    private static (bool, string?) ParseFolder(object raw)
    {
        if (raw is not string s) return (false, null);
        var trimmed = s.Trim();
        if (trimmed.Length == 0) return (true, null);

        var expanded = ExpandSafeUserVars(trimmed);
        return expanded.IndexOfAny(Path.GetInvalidPathChars()) >= 0 ? (false, null) : (true, expanded);
    }

    internal static string ExpandSafeUserVars(string path)
    {
        var map = new (string Token, string? Value)[]
        {
            ("%USERPROFILE%", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)),
            ("%LOCALAPPDATA%", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            ("%DOCUMENTS%", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            ("%ONEDRIVE%", Environment.GetEnvironmentVariable("OneDrive")),
            ("%USERNAME%", Environment.UserName),
        };

        var result = path;
        foreach (var (token, val) in map)
        {
            if (!string.IsNullOrEmpty(val))
                result = result.Replace(token, val, StringComparison.OrdinalIgnoreCase);
        }
        return result;
    }
}
