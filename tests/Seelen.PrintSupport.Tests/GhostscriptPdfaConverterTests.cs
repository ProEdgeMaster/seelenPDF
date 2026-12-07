using System.Diagnostics;
using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Settings;
using Xunit;

namespace Seelen.PrintSupport.Tests;

[Collection("Ghostscript")]
public sealed class GhostscriptPdfaConverterTests
{
    private static string FindGsRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "third_party", "ghostscript");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "gs");
    }

    [Fact]
    public async Task ConvertAsync_ProducesValidPdfA2b()
    {
        var gsRoot = FindGsRoot();
        using var dir = new TempDir("SeelenGs_");
        var gs = new GhostscriptPdfaConverter(gsRoot, Path.Combine(dir.Path, "work"));
        if (!gs.IsAvailable) return; // skip gracefully on environments without optional third_party/ghostscript

        var input = Path.Combine(dir.Path, "in.pdf");
        var output = Path.Combine(dir.Path, "out.pdf");
        await File.WriteAllBytesAsync(input, TestData.CreatePdf(10));

        var res = await gs.ConvertAsync(input, output, PdfALevel.PdfA2b, CancellationToken.None);

        Assert.True(res.Applied);
        Assert.Equal(PdfaEngine.Ghostscript, res.Engine);
        Assert.True(new FileInfo(output).Length > 0);
    }

    [Fact]
    public async Task ConvertAsync_CanceledMidWay_KillsProcessTreeAndDeletesOutput()
    {
        var gsRoot = FindGsRoot();
        using var dir = new TempDir("SeelenGsCancel_");
        var gs = new GhostscriptPdfaConverter(gsRoot, Path.Combine(dir.Path, "work"));
        if (!gs.IsAvailable) return;

        var input = Path.Combine(dir.Path, "in200.pdf");
        var output = Path.Combine(dir.Path, "out200.pdf");
        await File.WriteAllBytesAsync(input, TestData.CreatePdf(200));

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => gs.ConvertAsync(input, output, PdfALevel.PdfA2b, cts.Token));

        await Task.Delay(200);
        Assert.False(File.Exists(output));
        Assert.Empty(Process.GetProcessesByName("gswin64c"));
    }

    [Fact]
    public async Task ConvertColorAsync_ConvertsToGrayscaleWithoutPdfA()
    {
        var gsRoot = FindGsRoot();
        using var dir = new TempDir("SeelenGsGray_");
        var gs = new GhostscriptPdfaConverter(gsRoot, Path.Combine(dir.Path, "work"));
        if (!gs.IsAvailable) return;

        var input = Path.Combine(dir.Path, "in.pdf");
        var output = Path.Combine(dir.Path, "gray.pdf");
        await File.WriteAllBytesAsync(input, TestData.CreatePdf(2));

        var res = await gs.ConvertColorAsync(input, output, Seelen.PrintSupport.Core.Profiles.PdfColorModel.Gray, CancellationToken.None);

        Assert.True(res.Applied);
        Assert.True(new FileInfo(output).Length > 0);
    }
}
