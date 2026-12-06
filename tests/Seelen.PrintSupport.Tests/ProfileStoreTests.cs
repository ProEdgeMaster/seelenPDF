using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class ProfileStoreTests
{
    [Fact]
    public void SaveAndLoad_PersistsCustomProfileAndPreservesBuiltIns()
    {
        using var dir = new TempDir("SeelenProf_");
        var store = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));

        var initial = store.Load();
        Assert.Contains(initial.Profiles, p => p.Id == PrintProfile.DefaultId);
        Assert.Contains(initial.Profiles, p => p.Id == PrintProfile.PdfA2bId);

        var custom = PrintProfile.CreateDefault("Faturas") with
        {
            Id = "custom-1",
            IsBuiltIn = false,
            AutoSave = new AutoSaveProfileOptions(Enabled: true, UniqueFilenamesOnly: true, TargetFolderTemplate: dir.Path),
        };
        store.Save(new PrintProfileSet("custom-1", [.. initial.Profiles, custom]));

        var reloaded = store.Load();
        Assert.Equal("custom-1", reloaded.ActiveProfileId);
        Assert.Contains(reloaded.Profiles, p => p.Id == "custom-1" && p.AutoSave.Enabled);
    }

    [Fact]
    public void ResolveActive_AppliesGpoOverridesOverCustomProfile()
    {
        using var dir = new TempDir("SeelenProfGpo_");
        var store = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var custom = PrintProfile.CreateDefault("Custom") with
        {
            Id = "custom-1",
            IsBuiltIn = false,
            Pdf = new PdfGeneralOptions(PdfA: false, PdfALevel.PdfA2b),
        };
        store.Save(new PrintProfileSet("custom-1", [PrintProfile.CreateDefault(), PrintProfile.CreatePdfA2b(), custom]));

        var effective = new EffectiveSettings(
            new SeelenSettings(PdfA: true, PdfALevel: PdfALevel.PdfA3b, SilentExport: true, WorkspaceFolder: @"C:\CorpOut"),
            new Dictionary<string, SettingSource>
            {
                [SettingKeys.PdfA] = SettingSource.MachinePolicy,
                [SettingKeys.PdfALevel] = SettingSource.MachinePolicy,
                [SettingKeys.SilentExport] = SettingSource.MachinePolicy,
                [SettingKeys.WorkspaceFolder] = SettingSource.MachinePolicy,
            });

        var resolved = store.ResolveActive(effective);
        Assert.True(resolved.Pdf.PdfA);
        Assert.Equal(PdfALevel.PdfA3b, resolved.Pdf.PdfALevel);
        Assert.True(resolved.AutoSave.Enabled);
        Assert.Equal(@"C:\CorpOut", resolved.AutoSave.TargetFolderTemplate);
    }

    [Fact]
    public void ResolveActive_UsesPrinterMappedProfileWhenPresent()
    {
        using var dir = new TempDir("SeelenProf_");
        var path = Path.Combine(dir.Path, "profiles.json");
        var store = new FileProfileStore(path);
        var loaded = store.Load();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Seelen Print - Arquivo"] = PrintProfile.PdfA2bId
        };
        store.Save(loaded with { ActiveProfileId = PrintProfile.DefaultId, PrinterProfiles = map });

        var effective = new EffectiveSettings(new SeelenSettings(), new Dictionary<string, SettingSource>());
        var resolvedForArchive = store.ResolveActive(effective, printerName: "Seelen Print - Arquivo");
        var resolvedForDefault = store.ResolveActive(effective, printerName: "Seelen Print");

        Assert.Equal(PrintProfile.PdfA2bId, resolvedForArchive.Id);
        Assert.Equal(PrintProfile.DefaultId, resolvedForDefault.Id);
    }
}
