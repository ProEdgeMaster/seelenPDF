using iText.Kernel.Pdf;
using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Schema;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.Tests;

internal static class TestData
{
    public static byte[] CreatePdf(int pageCount = 1)
    {
        using var ms = new MemoryStream();
        using (var writer = new PdfWriter(ms))
        using (var pdf = new PdfDocument(writer))
        {
            for (int i = 0; i < pageCount; i++)
                pdf.AddNewPage();
        }
        return ms.ToArray();
    }

    public static byte[] SampleOxps => [(byte)'P', (byte)'K', 3, 4, 0x14, 0x00, 0x00, 0x00];
}

internal sealed class TempDir : IDisposable
{
    public string Path { get; }

    public TempDir(string prefix = "SeelenTest_")
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { }
    }
}

internal sealed class MemSettings(SeelenSettings value) : ISettingsStore
{
    public SeelenSettings Load() => value;
    public void Save(SeelenSettings settings) { }
}

internal sealed class NullDispatcher : ISeelenWorkflowDispatcher
{
    public int DispatchCount { get; private set; }

    public ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct)
    {
        DispatchCount++;
        return ValueTask.FromResult(new DispatchResult(DispatchTransport.Folder, "mem"));
    }
}

internal sealed class RecordingArchiver(bool applied = true, int delayMs = 0) : IPdfArchiver
{
    public int CallCount { get; private set; }

    public Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, CancellationToken ct)
        => ArchiveAsync(input, output, level, null, ct);

    public async Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, IProgress<double?>? progress, CancellationToken ct)
    {
        CallCount++;
        if (delayMs > 0) await Task.Delay(delayMs, ct);
        if (applied)
        {
            File.Copy(input, output, overwrite: true);
            return PdfArchiveResult.Done(PdfaEngine.IText);
        }
        return PdfArchiveResult.NotApplied("stub");
    }
}

internal sealed class RecordingMetadataWriter(bool applied = true) : IPdfMetadataWriter
{
    public int CallCount { get; private set; }
    public PdfMetadata? LastMetadata { get; private set; }

    public Task<bool> ApplyAsync(string input, string output, PdfMetadata metadata, CancellationToken ct)
    {
        CallCount++;
        LastMetadata = metadata;
        if (!applied) return Task.FromResult(false);
        File.Copy(input, output, overwrite: true);
        return Task.FromResult(true);
    }
}

internal sealed class SyncProgress<T>(Action<T> onReport) : IProgress<T>
{
    public void Report(T value) => onReport(value);
}

internal sealed class FakeJob(
    string jobId,
    string contentType,
    byte[] payload,
    byte[]? convertedPdf = null,
    bool uiLaunchEnabled = false) : IWorkflowJobContext
{
    public string JobId => jobId;
    public string? Title => "Test Document";
    public string? SourceApp => "TestApp";
    public string? PrinterName => "Seelen Print";
    public string ContentType => contentType;
    public bool IsUiLaunchEnabled => uiLaunchEnabled;
    public SeelenTicketSelection? Ticket => null;
    public JobOutcome Outcome { get; private set; }
    public bool UiLaunched { get; private set; }

    public ValueTask<Stream> OpenPayloadAsync(CancellationToken ct)
        => ValueTask.FromResult<Stream>(new MemoryStream(payload, writable: false));

    public async ValueTask ConvertXpsToPdfAsync(Stream xpsInput, Stream pdfOutput, CancellationToken ct)
        => await pdfOutput.WriteAsync(convertedPdf ?? TestData.CreatePdf(), ct);

    public ValueTask<bool> LaunchUiAndCompleteAsync(CancellationToken ct)
    {
        UiLaunched = true;
        return ValueTask.FromResult(uiLaunchEnabled);
    }

    public void Complete(JobOutcome outcome) => Outcome = outcome;
}
