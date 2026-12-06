using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Policy: when the PDF is already suitable, iText only adds the PDF/A identification (pages untouched).
/// Levels B may fall back to Ghostscript, which rewrites the document. Levels U only ever use iText.
/// When neither can do it, nothing is applied and the caller keeps the original PDF. No validator runs here.
/// </summary>
public sealed class HybridPdfArchiver(ITextPdfaStamper stamper, GhostscriptPdfaConverter? ghostscript) : IPdfArchiver
{
    public async Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, CancellationToken ct)
    {
        var part = PdfALevels.Part(level);
        var unicode = PdfALevels.Conformance(level) == "U";

        var pre = await Task.Run(() => PdfPreflight.Check(input, part, unicode), ct).ConfigureAwait(false);
        if (pre.CanStamp)
        {
            var r = await stamper.StampAsync(input, output, level, ct).ConfigureAwait(false);
            FileLog.Write($"pdfa: {PdfALevels.Label(level)} itext applied={r.Applied} {r.Detail}");
            if (r.Applied) return r;
        }
        else
        {
            FileLog.Write($"pdfa: {PdfALevels.Label(level)} preflight: {pre.Reason}");
        }

        if (!pre.AllowRewrite) return PdfArchiveResult.NotApplied(pre.Reason ?? "the document is protected");
        if (unicode) return PdfArchiveResult.NotApplied(pre.Reason ?? "the document cannot be made " + PdfALevels.Label(level));
        if (ghostscript is null || !ghostscript.IsAvailable) return PdfArchiveResult.NotApplied(pre.Reason ?? "the PDF/A converter is not available");

        var g = await ghostscript.ConvertAsync(input, output, level, ct).ConfigureAwait(false);
        FileLog.Write($"pdfa: {PdfALevels.Label(level)} ghostscript applied={g.Applied} {g.Detail}");
        return g;
    }
}

public static class PdfArchiverFactory
{
    /// <summary>Resources ship in the package under <c>gs\</c>. Returns null if the sRGB profile is missing.</summary>
    public static IPdfArchiver? CreateDefault(string workDir)
    {
        var gsRoot = Path.Combine(InstallDir(), "gs");
        var icc = Path.Combine(gsRoot, "iccprofiles", "srgb.icc");
        if (!File.Exists(icc)) return null;
        return new HybridPdfArchiver(new ITextPdfaStamper(icc), new GhostscriptPdfaConverter(gsRoot, workDir));
    }

    private static string InstallDir()
    {
        try { return Windows.ApplicationModel.Package.Current.InstalledPath; }
        catch (InvalidOperationException) { return AppContext.BaseDirectory; }
    }
}
