using iText.Kernel.Pdf;
using iText.Kernel.XMP;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Makes an already-suitable PDF declare PDF/A by adding XMP identification and an sRGB output intent.
/// Pages, fonts and images are copied untouched. Use <see cref="PdfPreflight"/> first: this does not repair anything.
/// </summary>
public sealed class ITextPdfaStamper(string iccProfilePath)
{
    public Task<PdfArchiveResult> StampAsync(string input, string output, PdfALevel level, CancellationToken ct) =>
        StampAsync(input, output, level, metadata: null, ct);

    public Task<PdfArchiveResult> StampAsync(string input, string output, PdfALevel level, PdfMetadata? metadata, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var writer = new PdfWriter(output, new WriterProperties().SetPdfVersion(PdfVersion.PDF_1_7).SetFullCompressionMode(true));
                StampCore(input, writer, level, metadata);
                return PdfArchiveResult.Done(PdfaEngine.IText);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                TryDelete(output);
                return PdfArchiveResult.NotApplied("the document could not be processed");
            }
        }, ct);

    public Task<PdfArchiveResult> StampToStreamAsync(string input, Stream output, PdfALevel level, PdfMetadata? metadata, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var writer = new PdfWriter(output, new WriterProperties().SetPdfVersion(PdfVersion.PDF_1_7).SetFullCompressionMode(true));
                writer.SetCloseStream(false);
                StampCore(input, writer, level, metadata);
                return PdfArchiveResult.Done(PdfaEngine.IText);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return PdfArchiveResult.NotApplied("the document could not be processed");
            }
        }, ct);

    private void StampCore(string input, PdfWriter writer, PdfALevel level, PdfMetadata? metadata)
    {
        using var icc = File.OpenRead(iccProfilePath);
        using var doc = new PdfDocument(new PdfReader(input), writer);
        var info = doc.GetDocumentInfo();
        var xmp = XMPMetaFactory.Create();
        xmp.SetProperty(XMPConst.NS_PDFA_ID, "part", PdfALevels.Part(level).ToString());
        xmp.SetProperty(XMPConst.NS_PDFA_ID, "conformance", PdfALevels.Conformance(level));
        xmp.SetProperty(XMPConst.NS_PDF, "Producer", info.GetProducer() ?? "Seelen Print");
        xmp.SetProperty(XMPConst.NS_XMP, "CreatorTool", "Seelen Print");
        if (info.GetTitle() is { Length: > 0 } title)
            xmp.SetLocalizedText(XMPConst.NS_DC, "title", "x-default", "x-default", title);

        doc.AddOutputIntent(new PdfOutputIntent("Custom", "", "http://www.color.org", "sRGB IEC61966-2.1", icc));
        doc.SetXmpMetadata(xmp);

        if (metadata is { IsEmpty: false })
            ITextMetadataWriter.ApplyToDocument(doc, metadata);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
