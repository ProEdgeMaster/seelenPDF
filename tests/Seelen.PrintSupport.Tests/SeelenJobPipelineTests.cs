using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class SeelenJobPipelineTests
{
    [Fact]
    public async Task InteractiveJob_DefersPdfaAndMetadataToUi()
    {
        using var dir = new TempDir();
        var staging = Path.Combine(dir.Path, "staging");
        var pending = Path.Combine(dir.Path, "pending");
        var events = new List<JobProgress>();
        var archiver = new RecordingArchiver();
        var metadata = new RecordingMetadataWriter();
        var dispatcher = new NullDispatcher();

        var pipeline = new SeelenJobPipeline(
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true, SilentExport: false)),
            dispatcher,
            staging,
            pendingDir: pending,
            archiver: archiver,
            metadataWriter: metadata,
            progress: new SyncProgress<JobProgress>(events.Add));

        var job = new FakeJob(Guid.NewGuid().ToString("N"), PdfStager.Pdf, TestData.CreatePdf(), uiLaunchEnabled: true);
        await pipeline.RunAsync(job, CancellationToken.None);

        Assert.Equal(JobOutcome.Succeeded, job.Outcome);
        Assert.True(job.UiLaunched);
        Assert.Equal(0, archiver.CallCount);
        Assert.Equal(0, metadata.CallCount);
        Assert.Equal(0, dispatcher.DispatchCount);
        Assert.Single(Directory.GetFiles(pending, "*.pdf"));
        Assert.Contains(events, e => e.Stage == ProgressStage.Receiving && e.Final);
        Assert.DoesNotContain(events, e => e.Stage is ProgressStage.Archiving or ProgressStage.Metadata);
    }

    [Fact]
    public async Task SilentXpsJob_RunsAllFourStagesInOrder()
    {
        using var dir = new TempDir();
        var staging = Path.Combine(dir.Path, "staging");
        var events = new List<JobProgress>();
        var archiver = new RecordingArchiver();
        var metadata = new RecordingMetadataWriter();
        var dispatcher = new NullDispatcher();

        var pipeline = new SeelenJobPipeline(
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true, SilentExport: true)),
            dispatcher,
            staging,
            archiver: archiver,
            metadataWriter: metadata,
            progress: new SyncProgress<JobProgress>(events.Add));

        var pdf = TestData.CreatePdf();
        var job = new FakeJob(Guid.NewGuid().ToString("N"), PdfStager.Oxps, TestData.SampleOxps, convertedPdf: pdf);
        await pipeline.RunAsync(job, CancellationToken.None);

        Assert.Equal(JobOutcome.Succeeded, job.Outcome);
        Assert.Equal(1, archiver.CallCount);
        Assert.Equal(1, metadata.CallCount);
        Assert.Equal(1, dispatcher.DispatchCount);
        Assert.Contains(events, e => e.Stage == ProgressStage.Converting && e.StageIndex == 2 && e.StageCount == 4);
        Assert.Contains(events, e => e.Stage == ProgressStage.Archiving && e.StageIndex == 3 && e.StageCount == 4);
        Assert.Contains(events, e => e.Stage == ProgressStage.Metadata && e.StageIndex == 4 && e.StageCount == 4 && e.Final);
    }

    [Fact]
    public async Task CanceledJob_CleansUpStagingAndReportsCanceled()
    {
        using var dir = new TempDir();
        var staging = Path.Combine(dir.Path, "staging");
        using var cts = new CancellationTokenSource();
        var archiver = new RecordingArchiver(delayMs: 5000);

        var pipeline = new SeelenJobPipeline(
            new MemSettings(new SeelenSettings(PdfA: true, ApplyMetadata: true, SilentExport: true)),
            new NullDispatcher(),
            staging,
            archiver: archiver,
            progress: new SyncProgress<JobProgress>(e =>
            {
                if (e.Stage == ProgressStage.Archiving) cts.Cancel();
            }));

        var job = new FakeJob(Guid.NewGuid().ToString("N"), PdfStager.Pdf, TestData.CreatePdf());
        await pipeline.RunAsync(job, cts.Token);

        Assert.Equal(JobOutcome.Canceled, job.Outcome);
        Assert.Empty(Directory.GetFileSystemEntries(staging));
    }

    [Fact]
    public async Task DeferOxpsToUi_EnqueuesOxpsWithoutRunningXpsToPdfInBackgroundTask()
    {
        using var dir = new TempDir();
        var staging = Path.Combine(dir.Path, "staging");
        var pending = Path.Combine(dir.Path, "pending");
        var oxpsBytes = "PK\u0003\u0004dummy-oxps-payload"u8.ToArray();
        var job = new FakeJob(Guid.NewGuid().ToString("N"), PdfStager.Oxps, oxpsBytes, uiLaunchEnabled: true);

        var stages = new List<ProgressStage>();
        var pipeline = new SeelenJobPipeline(
            new MemSettings(new SeelenSettings()),
            new NullDispatcher(),
            staging,
            pendingDir: pending,
            progress: new SyncProgress<JobProgress>(p => stages.Add(p.Stage)),
            deferOxpsToUi: true);

        await pipeline.RunAsync(job, CancellationToken.None);

        Assert.Equal(JobOutcome.Succeeded, job.Outcome);
        Assert.DoesNotContain(ProgressStage.Converting, stages);
        var enqueued = Directory.GetFiles(pending, "*.oxps");
        Assert.Single(enqueued);
    }

    [Fact]
    public async Task DeferPostScriptToUi_EnqueuesPsFileForGhostscript()
    {
        using var dir = new TempDir();
        var staging = Path.Combine(dir.Path, "staging");
        var pending = Path.Combine(dir.Path, "pending");
        var psBytes = "%!PS-Adobe-3.0\n%%EOF\n"u8.ToArray();
        var job = new FakeJob(Guid.NewGuid().ToString("N"), PdfStager.PostScript, psBytes, uiLaunchEnabled: true);

        var pipeline = new SeelenJobPipeline(
            new MemSettings(new SeelenSettings()),
            new NullDispatcher(),
            staging,
            pendingDir: pending,
            deferOxpsToUi: true);

        await pipeline.RunAsync(job, CancellationToken.None);

        Assert.Equal(JobOutcome.Succeeded, job.Outcome);
        var enqueued = Directory.GetFiles(pending, "*.ps");
        Assert.Single(enqueued);
        Assert.NotNull(PendingSaveStore.TryClaim(pending));
    }

    [Fact]
    public async Task StageAsync_AcceptsPjlWrappedPostScript()
    {
        using var dir = new TempDir();
        var pjlPs = "\u001b%-12345X@PJL JOB\n@PJL ENTER LANGUAGE=POSTSCRIPT\n%!PS-Adobe-3.0\n%%EOF\n"u8.ToArray();
        await using var ms = new MemoryStream(pjlPs);

        var staged = await PdfStager.StageAsync(ms, dir.Path, maxBytes: 1024 * 1024, CancellationToken.None);

        Assert.True(staged.IsPostScript);
        Assert.EndsWith(".ps", staged.Path);
    }
}
