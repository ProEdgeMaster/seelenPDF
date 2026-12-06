using Seelen.PrintSupport.App;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class SaveCoordinatorTests
{
    private sealed class FakePrompter(
        DocumentDetails? detailsResponse,
        string? destinationPath) : ISaveLocationPrompter, IDetailsPrompter
    {
        public ValueTask<DocumentDetails?> PromptDetailsAsync(DocumentDetails suggested, CancellationToken ct)
            => ValueTask.FromResult(detailsResponse);

        public ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
            => ValueTask.FromResult(destinationPath is null
                ? null
                : new SaveDestination(File.Create(destinationPath), destinationPath));
    }

    private sealed class RecordingProgressPresenter(bool cancelOnArchiving = false) : IProgressPresenter
    {
        public List<JobProgress> Events { get; } = [];
        public List<string> ClosedJobs { get; } = [];

        public void ShowOrUpdate(JobProgress progress, Action onCancelRequested)
        {
            Events.Add(progress);
            if (cancelOnArchiving && progress.Stage == ProgressStage.Archiving)
                onCancelRequested();
        }

        public void Close(string jobId) => ClosedJobs.Add(jobId);
        public Task CloseAllAsync() => Task.CompletedTask;
    }

    private static async Task<StagedPayload> StageSampleAsync(string pendingDir)
    {
        Directory.CreateDirectory(pendingDir);
        var path = Path.Combine(pendingDir, "job.pdf");
        await File.WriteAllBytesAsync(path, TestData.CreatePdf(2));
        return await PdfStager.SealPdfAsync(path, CancellationToken.None);
    }

    [Fact]
    public async Task CancelInDetails_DeletesPendingWithoutRunningArchiver()
    {
        using var dir = new TempDir();
        var pending = await StageSampleAsync(Path.Combine(dir.Path, "pending"));
        var archiver = new RecordingArchiver();
        var metadata = new RecordingMetadataWriter();
        var presenter = new RecordingProgressPresenter();

        var outcome = await SaveCoordinator.SaveAsync(
            new FakePrompter(detailsResponse: null, destinationPath: Path.Combine(dir.Path, "out.pdf")),
            "Doc",
            pending,
            CancellationToken.None,
            presenter,
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true)),
            archiver,
            metadata);

        Assert.False(outcome.Saved);
        Assert.Null(outcome.Error);
        Assert.Equal(0, archiver.CallCount);
        Assert.Equal(0, metadata.CallCount);
        Assert.False(File.Exists(pending.Path));
    }

    [Fact]
    public async Task CancelInSaveAs_DeletesPendingWithoutRunningArchiver()
    {
        using var dir = new TempDir();
        var pending = await StageSampleAsync(Path.Combine(dir.Path, "pending"));
        var archiver = new RecordingArchiver();
        var metadata = new RecordingMetadataWriter();

        var outcome = await SaveCoordinator.SaveAsync(
            new FakePrompter(new DocumentDetails("Title", "Subj", "Auth", "pt-PT"), destinationPath: null),
            "Doc",
            pending,
            CancellationToken.None,
            new RecordingProgressPresenter(),
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true)),
            archiver,
            metadata);

        Assert.False(outcome.Saved);
        Assert.Equal(0, archiver.CallCount);
        Assert.Equal(0, metadata.CallCount);
        Assert.False(File.Exists(pending.Path));
    }

    [Fact]
    public async Task ConfirmedSave_RunsPdfaAndMetadataAfterPromptsWithIndeterminateProgress()
    {
        using var dir = new TempDir();
        var pending = await StageSampleAsync(Path.Combine(dir.Path, "pending"));
        var outPath = Path.Combine(dir.Path, "final.pdf");
        var archiver = new RecordingArchiver();
        var metadata = new RecordingMetadataWriter();
        var presenter = new RecordingProgressPresenter();
        var settings = new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true, DocKeywords: "k1, k2"));

        var outcome = await SaveCoordinator.SaveAsync(
            new FakePrompter(new DocumentDetails("Final Title", "Subj", "Auth", "pt-PT", PdfA: true), outPath),
            "Orig",
            pending,
            CancellationToken.None,
            presenter,
            settings,
            archiver,
            metadata);

        Assert.True(outcome.Saved);
        Assert.Equal(outPath, outcome.Location);
        Assert.True(File.Exists(outPath));
        Assert.Equal(1, archiver.CallCount);
        Assert.Equal(1, metadata.CallCount);
        Assert.Equal("Final Title", metadata.LastMetadata?.Title);
        Assert.Equal("k1, k2", metadata.LastMetadata?.Keywords);
        Assert.Collection(presenter.Events,
            e => { Assert.Equal(ProgressStage.Archiving, e.Stage); Assert.Equal(1, e.StageIndex); Assert.Equal(2, e.StageCount); Assert.Null(e.Fraction); },
            e => { Assert.Equal(ProgressStage.Metadata, e.Stage); Assert.Equal(2, e.StageIndex); Assert.Equal(2, e.StageCount); Assert.Null(e.Fraction); });
        Assert.Single(presenter.ClosedJobs);
        Assert.False(File.Exists(pending.Path));
        Assert.False(File.Exists(pending.Path + ".pdfa"));
        Assert.False(File.Exists(pending.Path + ".meta"));
    }

    [Fact]
    public async Task CancelDuringProcessing_AbortsAndCleansUpTempFiles()
    {
        using var dir = new TempDir();
        var pending = await StageSampleAsync(Path.Combine(dir.Path, "pending"));
        var outPath = Path.Combine(dir.Path, "canceled.pdf");
        var archiver = new RecordingArchiver(delayMs: 5000);
        var metadata = new RecordingMetadataWriter();
        var presenter = new RecordingProgressPresenter(cancelOnArchiving: true);

        var outcome = await SaveCoordinator.SaveAsync(
            new FakePrompter(new DocumentDetails("Title", "", "", "", PdfA: true), outPath),
            "Doc",
            pending,
            CancellationToken.None,
            presenter,
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true)),
            archiver,
            metadata);

        Assert.False(outcome.Saved);
        Assert.Null(outcome.Error);
        Assert.Equal(0, metadata.CallCount);
        Assert.Single(presenter.ClosedJobs);
        Assert.False(File.Exists(pending.Path));
        Assert.False(File.Exists(pending.Path + ".pdfa"));
    }

    [Fact]
    public async Task SinglePassHybridDirectStream_WritesPdfAAndMetadataWithoutTempFiles()
    {
        using var dir = new TempDir();
        var pending = await StageSampleAsync(Path.Combine(dir.Path, "pending"));
        var outPath = Path.Combine(dir.Path, "direct.pdf");
        var iccPath = Path.Combine(AppContext.BaseDirectory, "gs", "iccprofiles", "srgb.icc");
        if (!File.Exists(iccPath))
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root is not null)
            {
                var cand = Path.Combine(root.FullName, "third_party", "ghostscript", "iccprofiles", "srgb.icc");
                if (File.Exists(cand)) { iccPath = cand; break; }
                root = root.Parent;
            }
        }
        if (!File.Exists(iccPath)) return;

        var hybrid = new Seelen.PrintSupport.Core.Pdfa.HybridPdfArchiver(
            new Seelen.PrintSupport.Core.Pdfa.ITextPdfaStamper(iccPath),
            ghostscript: null);
        var presenter = new RecordingProgressPresenter();

        var outcome = await SaveCoordinator.SaveAsync(
            new FakePrompter(new DocumentDetails("Single Pass", "Subj", "Auth", "pt-PT", PdfA: true), outPath),
            "Orig",
            pending,
            CancellationToken.None,
            presenter,
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true, DocKeywords: "fast")),
            hybrid,
            new Seelen.PrintSupport.Core.Pdfa.ITextMetadataWriter());

        Assert.True(outcome.Saved);
        Assert.True(new FileInfo(outPath).Length > 0);
        Assert.Single(presenter.Events); // Only Archiving reported because Metadata merged into the same iText pass
        Assert.Equal(ProgressStage.Archiving, presenter.Events[0].Stage);
        Assert.False(File.Exists(pending.Path));
        Assert.False(File.Exists(pending.Path + ".pdfa"));
        Assert.False(File.Exists(pending.Path + ".meta"));
    }
}
