using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Settings;
using Xunit;

namespace Seelen.PrintSupport.Tests;

public sealed class GhostscriptSecurityTests
{
    [Fact]
    public async Task RequireSignedBinary_RejectsUnsignedExecutable()
    {
        using var dir = new TempDir("SeelenGsSec_");
        var gsRoot = Path.Combine(dir.Path, "gs");
        Directory.CreateDirectory(Path.Combine(gsRoot, "bin"));
        Directory.CreateDirectory(Path.Combine(gsRoot, "lib"));
        Directory.CreateDirectory(Path.Combine(gsRoot, "iccprofiles"));

        // Copy an unsigned dummy file as gswin64c.exe
        await File.WriteAllBytesAsync(Path.Combine(gsRoot, "bin", "gswin64c.exe"), [0x4D, 0x5A, 0x90, 0x00]);
        await File.WriteAllTextAsync(Path.Combine(gsRoot, "lib", "PDFA_def.ps"), "/ICCProfile (srgb.icc)");
        await File.WriteAllBytesAsync(Path.Combine(gsRoot, "iccprofiles", "srgb.icc"), [0x01, 0x02]);

        var gs = new GhostscriptPdfaConverter(gsRoot, Path.Combine(dir.Path, "work"), requireSignedBinary: true);
        var res = await gs.ConvertAsync(Path.Combine(dir.Path, "in.pdf"), Path.Combine(dir.Path, "out.pdf"), PdfALevel.PdfA2b, CancellationToken.None);

        Assert.False(res.Applied);
        Assert.Contains("signature", res.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void VerifyAuthenticode_ReturnsTrueForSignedWindowsBinary()
    {
        var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
        if (!File.Exists(explorer)) return;

        Assert.True(GhostscriptPdfaConverter.VerifyAuthenticode(explorer));
    }

    [Fact]
    public void FileLog_RotatesWhenMaxBytesExceeded()
    {
        using var dir = new TempDir("SeelenLogRot_");
        var logPath = Path.Combine(dir.Path, "diagnostics.log");

        Seelen.PrintSupport.Core.Diagnostics.FileLog.WriteTo(logPath, new string('A', 200), maxBytes: 150);
        Seelen.PrintSupport.Core.Diagnostics.FileLog.WriteTo(logPath, "second-entry", maxBytes: 150);

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(logPath + ".1"));
        Assert.Contains("second-entry", File.ReadAllText(logPath));
        Assert.Contains("AAAA", File.ReadAllText(logPath + ".1"));
    }
}
