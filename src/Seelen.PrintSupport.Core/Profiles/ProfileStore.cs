using System.Text.Json;
using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Profiles;

public interface IProfileStore
{
    PrintProfileSet Load();
    void Save(PrintProfileSet set);
    PrintProfile ResolveActive(EffectiveSettings effective, string? requestedProfileId = null, string? printerName = null);
}

public sealed class FileProfileStore : IProfileStore
{
    private readonly string _filePath;
    private static readonly object Gate = new();

    public FileProfileStore(string? filePath = null)
    {
        _filePath = filePath ?? Path.Combine(DefaultDir(), "profiles.json");
    }

    public PrintProfileSet Load()
    {
        lock (Gate)
        {
            try
            {
                if (File.Exists(_filePath))
                {
                    var json = File.ReadAllText(_filePath);
                    var loaded = JsonSerializer.Deserialize(json, SeelenJson.Default.PrintProfileSet);
                    if (loaded is { Profiles.Count: > 0 })
                        return EnsureBuiltIns(loaded);
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                FileLog.Write("profiles: load failed " + ex.GetType().Name);
            }

            return EnsureBuiltIns(new PrintProfileSet(PrintProfile.DefaultId, []));
        }
    }

    public void Save(PrintProfileSet set)
    {
        ArgumentNullException.ThrowIfNull(set);
        lock (Gate)
        {
            var normalized = EnsureBuiltIns(set);
            var dir = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = $"{_filePath}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            var json = JsonSerializer.Serialize(normalized, SeelenJson.Default.PrintProfileSet);
            File.WriteAllText(tmp, json);
            File.Move(tmp, _filePath, overwrite: true);
        }
    }

    public PrintProfile ResolveActive(EffectiveSettings effective, string? requestedProfileId = null, string? printerName = null)
    {
        var set = Load();
        string? printerMappedId = !string.IsNullOrWhiteSpace(printerName)
                                  && set.PrinterProfiles is not null
                                  && set.PrinterProfiles.TryGetValue(printerName, out var mapped)
            ? mapped
            : null;

        var targetId = effective.IsLocked(SettingKeys.DefaultProfileId)
            ? effective.Values.DefaultProfileId
            : !string.IsNullOrWhiteSpace(requestedProfileId)
                ? requestedProfileId
                : (effective.IsLocked(SettingKeys.LockProfileSelection) && effective.Values.LockProfileSelection
                    ? effective.Values.DefaultProfileId
                    : printerMappedId ?? set.ActiveProfileId);

        var profile = set.Profiles.FirstOrDefault(p => string.Equals(p.Id, targetId, StringComparison.OrdinalIgnoreCase))
                      ?? set.Profiles.FirstOrDefault(p => string.Equals(p.Id, set.ActiveProfileId, StringComparison.OrdinalIgnoreCase))
                      ?? set.Profiles[0];

        return ApplyPolicies(profile, effective);
    }

    public static PrintProfile ApplyPolicies(PrintProfile profile, EffectiveSettings effective)
    {
        var v = effective.Values;
        var doc = profile.Document with
        {
            ApplyMetadata = effective.IsLocked(SettingKeys.ApplyMetadata) ? v.ApplyMetadata : profile.Document.ApplyMetadata,
            AuthorTemplate = effective.IsLocked(SettingKeys.DocAuthor) ? v.DocAuthor : profile.Document.AuthorTemplate,
            Subject = effective.IsLocked(SettingKeys.DocSubject) ? v.DocSubject : profile.Document.Subject,
            Keywords = effective.IsLocked(SettingKeys.DocKeywords) ? v.DocKeywords : profile.Document.Keywords,
            Language = effective.IsLocked(SettingKeys.DocLanguage) ? v.DocLanguage : profile.Document.Language,
        };
        var autoSave = profile.AutoSave with
        {
            Enabled = effective.IsLocked(SettingKeys.SilentExport) ? v.SilentExport : profile.AutoSave.Enabled,
            TargetFolderTemplate = effective.IsLocked(SettingKeys.WorkspaceFolder)
                ? (v.WorkspaceFolder ?? "")
                : profile.AutoSave.TargetFolderTemplate,
        };
        var pdf = profile.Pdf with
        {
            PdfA = effective.IsLocked(SettingKeys.PdfA) ? v.PdfA : profile.Pdf.PdfA,
            PdfALevel = effective.IsLocked(SettingKeys.PdfALevel) ? v.PdfALevel : profile.Pdf.PdfALevel,
        };
        var ocr = profile.EffectiveOcr with
        {
            Enabled = effective.IsLocked(SettingKeys.OcrEnabled) ? v.OcrEnabled : profile.EffectiveOcr.Enabled,
        };
        var archival = profile.EffectiveArchival with
        {
            EmitOaisSidecar = effective.IsLocked(SettingKeys.EmitOaisSidecar) ? v.EmitOaisSidecar : profile.EffectiveArchival.EmitOaisSidecar,
        };
        // ISO 19005: PDF/A forbids encryption.
        var sec = pdf.PdfA
            ? profile.EffectiveSecurity with { Encrypt = false }
            : profile.EffectiveSecurity;
        return profile with { Document = doc, AutoSave = autoSave, Pdf = pdf, Ocr = ocr, Archival = archival, Security = sec };
    }

    private static PrintProfileSet EnsureBuiltIns(PrintProfileSet set)
    {
        var list = set.Profiles.ToList();
        if (!list.Any(p => p.Id == PrintProfile.DefaultId))
            list.Insert(0, PrintProfile.CreateDefault());
        if (!list.Any(p => p.Id == PrintProfile.PdfA2bId))
            list.Insert(1, PrintProfile.CreatePdfA2b());

        var active = list.Any(p => p.Id == set.ActiveProfileId) ? set.ActiveProfileId : list[0].Id;
        var validIds = list.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var printerProfiles = set.PrinterProfiles is null
            ? null
            : set.PrinterProfiles
                .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && validIds.Contains(kv.Value))
                .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.OrdinalIgnoreCase);
        return new PrintProfileSet(active, list, printerProfiles);
    }

    private static string DefaultDir()
    {
        try { return Windows.Storage.ApplicationData.Current.LocalFolder.Path; }
        catch (InvalidOperationException) { return AppContext.BaseDirectory; }
    }
}
