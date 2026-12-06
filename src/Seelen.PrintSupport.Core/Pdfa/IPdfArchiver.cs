using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>Which engine produced the PDF/A (or "none" when nothing was applied).</summary>
public enum PdfaEngine { None, IText, Ghostscript }

/// <param name="Applied">True when <c>output</c> now holds the PDF/A version. False leaves the input as the deliverable.</param>
/// <param name="Detail">Short, user-presentable reason when <paramref name="Applied"/> is false.</param>
public sealed record PdfArchiveResult(bool Applied, PdfaEngine Engine, string Detail)
{
    public static PdfArchiveResult Done(PdfaEngine engine) => new(true, engine, "");
    public static PdfArchiveResult NotApplied(string reason) => new(false, PdfaEngine.None, reason);
}

/// <summary>Turns a PDF into PDF/A at the requested level, or reports why it could not. Never throws for a document problem.</summary>
public interface IPdfArchiver
{
    /// <summary>Writes the PDF/A to <paramref name="output"/> only when it returns Applied. The input is never modified.</summary>
    Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, CancellationToken ct);

    /// <summary>Optional progress-aware overload; fraction is 0..1 when page count is known, or null when indeterminate.</summary>
    Task<PdfArchiveResult> ArchiveAsync(string input, string output, PdfALevel level, IProgress<double?>? progress, CancellationToken ct)
        => ArchiveAsync(input, output, level, ct);
}
