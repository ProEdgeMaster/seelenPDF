using System.Text.Json;
using iText.Kernel.Pdf;
using Seelen.PrintSupport.App;
using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class ArchivalAndSecurityTests
{
    [Fact]
    public void ApplyPolicies_PdfAEnabled_DisablesEncryptionPerIso19005()
    {
        var profile = PrintProfile.CreateDefault("Secure") with
        {
            Id = "sec-1",
            IsBuiltIn = false,
            Pdf = new PdfGeneralOptions(PdfA: true, PdfALevel.PdfA2b),
            Security = new PdfSecurityOptions(Encrypt: true, EncryptionLevel: PdfEncryptionLevel.Aes256),
        };

        var effective = new EffectiveSettings(new SeelenSettings(), new Dictionary<string, SettingSource>());
        var resolved = FileProfileStore.ApplyPolicies(profile, effective);

        Assert.True(resolved.Pdf.PdfA);
        Assert.False(resolved.EffectiveSecurity.Encrypt);
    }

    [Fact]
    public async Task ITextSecurityWriter_EncryptsWithAes256AndProtectsPasswordWithDpapi()
    {
        using var dir = new TempDir("SeelenSec_");
        var input = Path.Combine(dir.Path, "in.pdf");
        var output = Path.Combine(dir.Path, "enc.pdf");
        await File.WriteAllBytesAsync(input, TestData.CreatePdf(1));

        var protectedPwd = DpapiProtector.Protect("S3cret!2026");
        Assert.NotNull(protectedPwd);
        Assert.StartsWith("dpapi:", protectedPwd);
        Assert.Equal("S3cret!2026", DpapiProtector.Unprotect(protectedPwd));

        var sec = new PdfSecurityOptions(
            Encrypt: true,
            EncryptionLevel: PdfEncryptionLevel.Aes256,
            RequireOpenPassword: true,
            ProtectedUserPassword: protectedPwd,
            ProtectedOwnerPassword: DpapiProtector.Protect("Owner!2026"));

        var ok = await new ITextSecurityWriter().ApplyAsync(input, output, sec, CancellationToken.None);
        Assert.True(ok);
        Assert.True(new FileInfo(output).Length > 0);

        // Opening without password must fail with BadPasswordException; opening with user password succeeds
        Assert.ThrowsAny<Exception>(() =>
        {
            using var r = new PdfReader(output);
            using var d = new PdfDocument(r);
        });

        using var authReader = new PdfReader(output, new ReaderProperties().SetPassword("S3cret!2026"u8.ToArray()));
        using var authDoc = new PdfDocument(authReader);
        Assert.Equal(1, authDoc.GetNumberOfPages());
    }

    [Fact]
    public async Task SaveCoordinator_EmitsOaisSidecarAndWritesArchivalMetadata()
    {
        using var dir = new TempDir("SeelenOais_");
        var pendingDir = Path.Combine(dir.Path, "pending");
        Directory.CreateDirectory(pendingDir);
        var pendingPath = Path.Combine(pendingDir, "job.pdf");
        await File.WriteAllBytesAsync(pendingPath, TestData.CreatePdf(1));
        var staged = await PdfStager.SealPdfAsync(pendingPath, CancellationToken.None);

        var outDir = Path.Combine(dir.Path, "sgd_inbox");
        var profileStore = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var archivalProfile = PrintProfile.CreateDefault("Municipal") with
        {
            Id = "mun-1",
            IsBuiltIn = false,
            Save = new SaveProfileOptions(ShowProgress: false, SkipDetailsWindow: true, FileNameTemplate: "processo_01"),
            AutoSave = new AutoSaveProfileOptions(Enabled: true, UniqueFilenamesOnly: true, TargetFolderTemplate: outDir),
            Pdf = new PdfGeneralOptions(PdfA: false, PdfALevel.PdfA2b),
            Archival = new ArchivalProfileOptions("100.10.200", "DOM", "2026/123", "Despacho", EmitOaisSidecar: true),
        };
        profileStore.Save(new PrintProfileSet("mun-1", [PrintProfile.CreateDefault(), PrintProfile.CreatePdfA2b(), archivalProfile]));

        var metadataWriter = new RecordingMetadataWriter();
        var outcome = await SaveCoordinator.SaveAsync(
            new DummyPrompter(),
            "Despacho",
            staged,
            CancellationToken.None,
            settingsStore: new MemSettings(new SeelenSettings(ApplyMetadata: true, DocLanguage: "pt-PT")),
            metadataWriter: metadataWriter,
            profileStore: profileStore);

        Assert.True(outcome.Saved);
        Assert.NotNull(outcome.Location);
        Assert.Equal("100.10.200", metadataWriter.LastMetadata?.ClassificationCode);
        Assert.Equal("DOM", metadataWriter.LastMetadata?.OrganizationalUnit);
        Assert.Equal("2026/123", metadataWriter.LastMetadata?.ProcessNumber);
        Assert.Equal("Despacho", metadataWriter.LastMetadata?.DocumentType);

        var sidecarPath = outcome.Location + ".metadata.json";
        Assert.True(File.Exists(sidecarPath));
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(sidecarPath));
        Assert.Equal("100.10.200", doc.RootElement.GetProperty("classificationCode").GetString());
        Assert.Equal(64, doc.RootElement.GetProperty("sha256").GetString()?.Length);
    }

    [Fact]
    public async Task SaveCoordinator_WhenOcrAndPdfAEnabled_RunsOcrBeforeArchiving()
    {
        using var dir = new TempDir("SeelenOcrOrder_");
        var pendingDir = Path.Combine(dir.Path, "pending");
        Directory.CreateDirectory(pendingDir);
        var pendingPath = Path.Combine(pendingDir, "job.pdf");
        await File.WriteAllBytesAsync(pendingPath, TestData.CreatePdf(1));
        var staged = await PdfStager.SealPdfAsync(pendingPath, CancellationToken.None);

        var outPath = Path.Combine(dir.Path, "out.pdf");
        var profileStore = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var ocrPdfaProfile = PrintProfile.CreateDefault("OCR+PDFA") with
        {
            Id = "ocr-pdfa",
            IsBuiltIn = false,
            Save = new SaveProfileOptions(ShowProgress: true, SkipDetailsWindow: true, FileNameTemplate: "out"),
            AutoSave = new AutoSaveProfileOptions(Enabled: true, UniqueFilenamesOnly: false, TargetFolderTemplate: dir.Path),
            Pdf = new PdfGeneralOptions(PdfA: true, PdfALevel.PdfA2b),
            Ocr = new OcrProfileOptions(Enabled: true, Language: "pt-PT", SkipPagesWithText: true),
        };
        profileStore.Save(new PrintProfileSet("ocr-pdfa", [PrintProfile.CreateDefault(), PrintProfile.CreatePdfA2b(), ocrPdfaProfile]));

        var stages = new List<ProgressStage>();
        var presenter = new StageRecordingPresenter(stages);
        var outcome = await SaveCoordinator.SaveAsync(
            new DummyPrompter(),
            "Scan",
            staged,
            CancellationToken.None,
            progressPresenter: presenter,
            settingsStore: new MemSettings(new SeelenSettings(ApplyMetadata: false)),
            archiver: new RecordingArchiver(),
            profileStore: profileStore);

        Assert.True(outcome.Saved);
        Assert.True(File.Exists(outPath));
        Assert.Equal([ProgressStage.Ocr, ProgressStage.Archiving, ProgressStage.Metadata], stages);
    }

    [Theory]
    [InlineData(PdfALevel.PdfA3u, PdfALevel.PdfA3b, "PDF/A-3b")]
    [InlineData(PdfALevel.PdfA2u, PdfALevel.PdfA2b, "PDF/A-2b")]
    public async Task SaveCoordinator_WhenPdfAULevelFails_FallsBackToBAndSetsNotice(
        PdfALevel requested,
        PdfALevel expectedFallback,
        string expectedLabel)
    {
        using var dir = new TempDir("SeelenPdfAUFallback_");
        var pendingDir = Path.Combine(dir.Path, "pending");
        Directory.CreateDirectory(pendingDir);
        var pendingPath = Path.Combine(pendingDir, "job.pdf");
        await File.WriteAllBytesAsync(pendingPath, TestData.CreatePdf(1));
        var staged = await PdfStager.SealPdfAsync(pendingPath, CancellationToken.None);

        var outDir = Path.Combine(dir.Path, "out");
        var profileStore = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var profileU = PrintProfile.CreateDefault(requested.ToString()) with
        {
            Id = "pdfa-u",
            IsBuiltIn = false,
            Save = new SaveProfileOptions(ShowProgress: false, SkipDetailsWindow: true, FileNameTemplate: "fallback_test"),
            AutoSave = new AutoSaveProfileOptions(Enabled: true, UniqueFilenamesOnly: true, TargetFolderTemplate: outDir),
            Pdf = new PdfGeneralOptions(PdfA: true, requested),
        };
        profileStore.Save(new PrintProfileSet("pdfa-u", [PrintProfile.CreateDefault(), profileU]));

        var archiver = new RejectUAcceptBArchiver();
        var outcome = await SaveCoordinator.SaveAsync(
            new DummyPrompter(),
            "UnicodeCheck",
            staged,
            CancellationToken.None,
            settingsStore: new MemSettings(new SeelenSettings(ApplyMetadata: false)),
            archiver: archiver,
            profileStore: profileStore);

        Assert.True(outcome.Saved);
        Assert.Equal([requested, expectedFallback], archiver.RequestedLevels);
        Assert.NotNull(outcome.Notice);
        Assert.Contains(expectedLabel, outcome.Notice);
    }

    private sealed class RejectUAcceptBArchiver : IPdfArchiver
    {
        public List<PdfALevel> RequestedLevels { get; } = [];

        public Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, CancellationToken ct)
        {
            RequestedLevels.Add(level);
            if (PdfALevels.Conformance(level) == "U")
                return Task.FromResult(PdfArchiveResult.NotApplied("some text has no Unicode mapping"));
            File.Copy(input, output, overwrite: true);
            return Task.FromResult(PdfArchiveResult.Done(PdfaEngine.IText));
        }
    }

    private sealed class StageRecordingPresenter(List<ProgressStage> stages) : IProgressPresenter
    {
        public void ShowOrUpdate(JobProgress progress, Action onCancelRequested) => stages.Add(progress.Stage);
        public void Close(string jobId) { }
        public Task CloseAllAsync() => Task.CompletedTask;
    }

    private sealed class DummyPrompter : ISaveLocationPrompter
    {
        public ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
            => ValueTask.FromResult<SaveDestination?>(null);
    }
}
