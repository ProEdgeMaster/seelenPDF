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
    public Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, CancellationToken ct)
        => ArchiveAsync(input, output, level, progress: null, ct);

    public async Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, IProgress<double?>? progress, CancellationToken ct)
    {
        progress?.Report(null);
        var (r, _) = await ArchiveWithMetadataAsync(input, output, directOutputStream: null, level, metadata: null, preflight: null, ct).ConfigureAwait(false);
        return r;
    }

    public async Task<(PdfArchiveResult Result, bool MetadataApplied)> ArchiveWithMetadataAsync(
        string input,
        string output,
        Stream? directOutputStream,
        PdfALevel level,
        PdfMetadata? metadata,
        PreflightResult? preflight,
        CancellationToken ct,
        Profiles.PdfColorModel colorModel = Profiles.PdfColorModel.Rgb)
    {
        var part = PdfALevels.Part(level);
        var unicode = PdfALevels.Conformance(level) == "U";

        var pre = preflight ?? await Task.Run(() => PdfPreflight.Check(input, part, unicode), ct).ConfigureAwait(false);
        if (pre.CanStamp && colorModel == Profiles.PdfColorModel.Rgb)
        {
            var r = directOutputStream is not null
                ? await stamper.StampToStreamAsync(input, directOutputStream, level, metadata, ct).ConfigureAwait(false)
                : await stamper.StampAsync(input, output, level, metadata, ct).ConfigureAwait(false);
            FileLog.Write($"pdfa: {PdfALevels.Label(level)} itext applied={r.Applied} {r.Detail}");
            if (r.Applied) return (r, metadata is { IsEmpty: false });
        }
        else if (!pre.CanStamp)
        {
            FileLog.Write($"pdfa: {PdfALevels.Label(level)} preflight: {pre.Reason}");
        }

        if (!pre.AllowRewrite) return (PdfArchiveResult.NotApplied(pre.Reason ?? "the document is protected"), false);
        if (unicode) return (PdfArchiveResult.NotApplied(pre.Reason ?? "the document cannot be made " + PdfALevels.Label(level)), false);
        if (ghostscript is null || !ghostscript.IsAvailable) return (PdfArchiveResult.NotApplied(pre.Reason ?? "the PDF/A converter is not available"), false);

        var g = await ghostscript.ConvertAsync(input, output, level, colorModel, ct).ConfigureAwait(false);
        FileLog.Write($"pdfa: {PdfALevels.Label(level)} ghostscript applied={g.Applied} {g.Detail}");
        return (g, false);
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

    public static GhostscriptPdfaConverter? CreateGhostscriptDefault(string workDir)
    {
        var gs = new GhostscriptPdfaConverter(Path.Combine(InstallDir(), "gs"), workDir);
        return gs.IsAvailable ? gs : null;
    }

    private static string InstallDir()
    {
        try { return Windows.ApplicationModel.Package.Current.InstalledPath; }
        catch (InvalidOperationException) { return AppContext.BaseDirectory; }
    }
}
