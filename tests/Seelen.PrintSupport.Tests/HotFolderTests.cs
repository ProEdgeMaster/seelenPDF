using System.Text;
using Seelen.PrintSupport.App;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class HotFolderTests
{
    [Fact]
    public void IsHotFolderOutputConflict_DetectsSameAndNestedFolders()
    {
        Assert.True(TemplateEngine.IsHotFolderOutputConflict(@"C:\HotFolder\In", @"C:\HotFolder\In"));
        Assert.True(TemplateEngine.IsHotFolderOutputConflict(@"C:\HotFolder\In\Sub", @"C:\HotFolder\In"));
        Assert.True(TemplateEngine.IsHotFolderOutputConflict(@"C:\HotFolder", @"C:\HotFolder\Out"));
        Assert.False(TemplateEngine.IsHotFolderOutputConflict(@"C:\HotFolder\In", @"C:\HotFolder\Out"));
    }

    [Fact]
    public async Task HotFolderWatcher_E2E_ProcessesValidPdfToProcessados_AndSpoofedToFalhados()
    {
        using var dir = new TempDir("SeelenHotFolderE2E_");
        var hotIn = Path.Combine(dir.Path, "In");
        var outDir = Path.Combine(dir.Path, "Out");
        var staging = Path.Combine(dir.Path, "Staging");
        Directory.CreateDirectory(hotIn);

        var profileStore = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var hfProfile = PrintProfile.CreateDefault("HotFolder") with
        {
            Id = "hf-1",
            IsBuiltIn = false,
            Save = new SaveProfileOptions(ShowProgress: false, SkipDetailsWindow: true, FileNameTemplate: "<Title>"),
            AutoSave = new AutoSaveProfileOptions(
                Enabled: true,
                UniqueFilenamesOnly: true,
                TargetFolderTemplate: outDir,
                HotFolderEnabled: true,
                HotFolderPath: hotIn),
            Pdf = new PdfGeneralOptions(PdfA: false, PdfALevel.PdfA2b),
        };
        profileStore.Save(new PrintProfileSet("hf-1", [PrintProfile.CreateDefault(), hfProfile]));

        var saved = new List<string>();
        await using var watcher = new HotFolderWatcher(
            staging,
            (loc, _) => saved.Add(loc),
            new MemSettings(new SeelenSettings(ApplyMetadata: false)),
            profileStore);

        var validPdf = Path.Combine(hotIn, "invoice.pdf");
        await File.WriteAllBytesAsync(validPdf, TestData.CreatePdf(1));
        var validOutcome = await watcher.ProcessFileAsync(validPdf, "hf-1", hotIn, CancellationToken.None);

        Assert.True(validOutcome.Saved, validOutcome.Error);
        Assert.Single(saved);
        Assert.True(File.Exists(Path.Combine(outDir, "invoice.pdf")));
        Assert.False(File.Exists(validPdf));
        Assert.True(File.Exists(Path.Combine(hotIn, "Processados", "invoice.pdf")));

        var spoofedPdf = Path.Combine(hotIn, "malware.pdf");
        await File.WriteAllBytesAsync(spoofedPdf, Encoding.ASCII.GetBytes("MZ\x90\x00not-a-pdf"));
        var spoofOutcome = await watcher.ProcessFileAsync(spoofedPdf, "hf-1", hotIn, CancellationToken.None);

        Assert.False(spoofOutcome.Saved);
        Assert.False(File.Exists(spoofedPdf));
        Assert.True(File.Exists(Path.Combine(hotIn, "Falhados", "malware.pdf")));
    }
}
