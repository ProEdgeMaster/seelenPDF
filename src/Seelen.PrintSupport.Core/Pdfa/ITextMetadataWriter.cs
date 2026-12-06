using iText.Kernel.Pdf;
using iText.Kernel.XMP;
using iText.Kernel.XMP.Options;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>Adds descriptive metadata and the document language to a finished PDF.</summary>
public interface IPdfMetadataWriter
{
    /// <summary>Writes <paramref name="output"/> only when it returns true; the input is never modified.</summary>
    Task<bool> ApplyAsync(string input, string output, PdfMetadata metadata, CancellationToken ct);
}

/// <summary>
/// Sets Title, Author, Subject, Keywords, the catalog /Lang and DisplayDocTitle, and keeps the XMP in step with them.
/// An existing XMP packet (for example the PDF/A identification) is merged into, never replaced. This does not make
/// a PDF tagged: it only provides what PDF/UA needs besides structure.
/// </summary>
public sealed class ITextMetadataWriter : IPdfMetadataWriter
{
    public Task<bool> ApplyAsync(string input, string output, PdfMetadata md, CancellationToken ct) =>
        ApplyAsync(input, output, md, security: null, ct);

    public Task<bool> ApplyAsync(string input, string output, PdfMetadata md, PdfSecurityOptions? security, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (md.IsEmpty) return false;
            try
            {
                var props = security is { Encrypt: true }
                    ? ITextSecurityWriter.BuildWriterProperties(security)
                    : new WriterProperties().SetFullCompressionMode(true);
                using var doc = new PdfDocument(new PdfReader(input), new PdfWriter(output, props));
                ApplyToDocument(doc, md);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                FileLog.Write("pdfa: metadata failed: " + ex.GetType().Name + ": " + ex.Message);
                try { File.Delete(output); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return false;
            }
        }, ct);

    public Task<bool> ApplyToStreamAsync(string input, Stream output, PdfMetadata md, CancellationToken ct) =>
        ApplyToStreamAsync(input, output, md, security: null, ct);

    public Task<bool> ApplyToStreamAsync(string input, Stream output, PdfMetadata md, PdfSecurityOptions? security, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (md.IsEmpty) return false;
            try
            {
                var props = security is { Encrypt: true }
                    ? ITextSecurityWriter.BuildWriterProperties(security)
                    : new WriterProperties().SetFullCompressionMode(true);
                var writer = new PdfWriter(output, props);
                writer.SetCloseStream(false);
                using var doc = new PdfDocument(new PdfReader(input), writer);
                ApplyToDocument(doc, md);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                FileLog.Write("pdfa: metadata stream failed: " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }, ct);

    internal static void ApplyToDocument(PdfDocument doc, PdfMetadata md)
    {
        var info = doc.GetDocumentInfo();
        // null = leave as it is; empty = remove; text = set.
        SetOrRemove(info, "Title", md.Title);
        SetOrRemove(info, "Author", md.Author);
        SetOrRemove(info, "Subject", md.Subject);
        SetOrRemove(info, "Keywords", md.Keywords);
        SetOrRemove(info, "ClassificationCode", md.ClassificationCode);
        SetOrRemove(info, "OrganizationalUnit", md.OrganizationalUnit);
        SetOrRemove(info, "ProcessNumber", md.ProcessNumber);
        SetOrRemove(info, "DocumentType", md.DocumentType);

        var catalog = doc.GetCatalog();
        if (Has(md.Language)) catalog.SetLang(new PdfString(md.Language));
        // Show the title, not the file name, in the viewer's title bar. Only meaningful when there is a title.
        if (!string.IsNullOrWhiteSpace(info.GetTitle()))
            catalog.SetViewerPreferences((catalog.GetViewerPreferences() ?? new PdfViewerPreferences()).SetDisplayDocTitle(true));

        MergeXmp(doc, md);
    }

    private static void SetOrRemove(PdfDocumentInfo info, string key, string? value)
    {
        if (value is null) return;
        info.SetMoreInfo(key, Has(value) ? value : null); // null removes the entry
    }

    private static void MergeXmp(PdfDocument doc, PdfMetadata md)
    {
        XMPMeta xmp;
        try { xmp = doc.GetXmpMetadata() ?? XMPMetaFactory.Create(); }
        catch (XMPException) { return; } // unreadable XMP: leave it exactly as it is rather than drop its content

        if (md.Title is not null) xmp.DeleteProperty(XMPConst.NS_DC, "title");
        if (Has(md.Title)) xmp.SetLocalizedText(XMPConst.NS_DC, "title", "x-default", "x-default", md.Title);
        if (md.Author is not null) xmp.DeleteProperty(XMPConst.NS_DC, "creator");
        if (Has(md.Author))
        {
            xmp.AppendArrayItem(XMPConst.NS_DC, "creator", new PropertyOptions(PropertyOptions.ARRAY_ORDERED), md.Author, null);
        }
        if (md.Subject is not null) xmp.DeleteProperty(XMPConst.NS_DC, "description");
        if (Has(md.Subject)) xmp.SetLocalizedText(XMPConst.NS_DC, "description", "x-default", "x-default", md.Subject);
        if (md.Keywords is not null) { xmp.DeleteProperty(XMPConst.NS_PDF, "Keywords"); xmp.DeleteProperty(XMPConst.NS_DC, "subject"); }
        if (md.Keywords is { } keywords && Has(keywords))
        {
            xmp.SetProperty(XMPConst.NS_PDF, "Keywords", keywords);
            foreach (var k in keywords.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                xmp.AppendArrayItem(XMPConst.NS_DC, "subject", new PropertyOptions(PropertyOptions.ARRAY), k, null);
        }
        if (Has(md.Language))
        {
            xmp.DeleteProperty(XMPConst.NS_DC, "language");
            xmp.AppendArrayItem(XMPConst.NS_DC, "language", new PropertyOptions(PropertyOptions.ARRAY), md.Language, null);
        }

        const string ArchivalNs = "http://seelen.printsupport/ns/archival/1.0/";
        XMPMetaFactory.GetSchemaRegistry().RegisterNamespace(ArchivalNs, "archival");
        if (Has(md.ClassificationCode)) xmp.SetProperty(ArchivalNs, "ClassificationCode", md.ClassificationCode);
        if (Has(md.OrganizationalUnit)) xmp.SetProperty(ArchivalNs, "OrganizationalUnit", md.OrganizationalUnit);
        if (Has(md.ProcessNumber)) xmp.SetProperty(ArchivalNs, "ProcessNumber", md.ProcessNumber);
        if (Has(md.DocumentType))
        {
            xmp.SetProperty(ArchivalNs, "DocumentType", md.DocumentType);
            xmp.DeleteProperty(XMPConst.NS_DC, "type");
            xmp.AppendArrayItem(XMPConst.NS_DC, "type", new PropertyOptions(PropertyOptions.ARRAY), md.DocumentType, null);
        }
        doc.SetXmpMetadata(xmp);
    }

    private static bool Has(string? s) => !string.IsNullOrWhiteSpace(s);
}
