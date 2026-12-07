using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Kernel.Pdf.Canvas.Parser.Listener;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <param name="AllowRewrite">False when no engine may touch the document at all (e.g. it is protected).</param>
public sealed record PreflightResult(bool CanStamp, string? Reason, bool AllowRewrite = true)
{
    public static readonly PreflightResult Ok = new(true, null);
    public static PreflightResult Fail(string reason) => new(false, reason);
    public static PreflightResult Protected(string reason) => new(false, reason, AllowRewrite: false);
}

/// <summary>
/// Cheap structural check deciding whether a PDF can become PDF/A just by adding metadata and an output intent
/// (no page is rewritten). It is a heuristic, not a validator: it looks for the usual blockers only.
/// </summary>
public static class PdfPreflight
{
    private const string NoCmyk = "the document uses CMYK colour";

    public static PreflightResult Check(string path, int part, bool requireUnicode)
    {
        try
        {
            using var reader = new PdfReader(path);
            using var doc = new PdfDocument(reader);
            if (reader.IsEncrypted()) return PreflightResult.Protected("the document is encrypted");

            var catalog = doc.GetCatalog().GetPdfObject();
            if (CatalogProblem(catalog) is { } c) return PreflightResult.Fail(c);

            var seen = new HashSet<int>();
            var cmykDetector = new CmykDetector();
            var canvasProcessor = new PdfCanvasProcessor(NullListener.Instance);
            canvasProcessor.RegisterContentOperator("k", cmykDetector);
            canvasProcessor.RegisterContentOperator("K", cmykDetector);

            for (int i = 1; i <= doc.GetNumberOfPages(); i++)
            {
                var page = doc.GetPage(i);
                if (ResourceProblem(page.GetResources().GetPdfObject(), requireUnicode, seen) is { } r) return PreflightResult.Fail(r);
                if (AnnotationProblem(page) is { } a) return PreflightResult.Fail(a);
                cmykDetector.Reset();
                canvasProcessor.ProcessPageContent(page);
                if (cmykDetector.Seen) return PreflightResult.Fail(NoCmyk);
            }
            return PreflightResult.Ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Diagnostics.FileLog.Write($"pdfa: preflight error {ex.GetType().Name}: {ex.Message}");
            // Encrypted files that iText cannot open must never be handed to an engine that would strip the protection.
            return ex.Message.Contains("ncrypt", StringComparison.OrdinalIgnoreCase) || ex.Message.Contains("password", StringComparison.OrdinalIgnoreCase)
                ? PreflightResult.Protected("the document is encrypted")
                : PreflightResult.Fail("the document could not be analysed");
        }
    }

    private static string? CatalogProblem(PdfDictionary catalog)
    {
        if (catalog.ContainsKey(PdfName.AA)) return "the document has automatic actions";
        if (catalog.GetAsDictionary(PdfName.OpenAction) is { } oa && ActionForbidden(oa)) return "the document runs an action when opened";
        var names = catalog.GetAsDictionary(PdfName.Names);
        if (names is not null && names.ContainsKey(PdfName.JavaScript)) return "the document contains JavaScript";
        if (names is not null && names.ContainsKey(PdfName.EmbeddedFiles)) return "the document has embedded files";
        var form = catalog.GetAsDictionary(PdfName.AcroForm);
        if (form is not null && (form.ContainsKey(PdfName.XFA) || form.GetAsBool(PdfName.NeedAppearances) == true))
            return "the document has an unsupported form";
        return null;
    }

    private static bool ActionForbidden(PdfDictionary action)
    {
        var s = action.GetAsName(PdfName.S);
        return s is not null && (s.Equals(PdfName.JavaScript) || s.Equals(PdfName.Launch) || s.Equals(PdfName.Sound)
                                 || s.Equals(PdfName.Movie) || s.Equals(PdfName.ResetForm) || s.Equals(PdfName.ImportData));
    }

    private static string? AnnotationProblem(PdfPage page)
    {
        foreach (var annot in page.GetAnnotations())
        {
            var d = annot.GetPdfObject();
            var subtype = d.GetAsName(PdfName.Subtype);
            if (subtype is null) continue;
            if (subtype.Equals(PdfName.Movie) || subtype.Equals(PdfName.Sound) || subtype.Equals(PdfName.Screen))
                return "the document has multimedia";
            if (d.GetAsDictionary(PdfName.A) is { } a && ActionForbidden(a)) return "an annotation runs an action";
            if (!subtype.Equals(PdfName.Popup) && !subtype.Equals(PdfName.Link) && !d.ContainsKey(PdfName.AP))
                return "an annotation has no appearance";
        }
        return null;
    }

    private static string? ResourceProblem(PdfDictionary? res, bool requireUnicode, HashSet<int> seen)
    {
        if (res is null) return null;
        if (res.GetIndirectReference() is { } rr && !seen.Add(rr.GetObjNumber())) return null;

        if (res.GetAsDictionary(PdfName.Font) is { } fonts)
            foreach (var key in fonts.KeySet())
                if (fonts.GetAsDictionary(key) is { } f && FontProblem(f, requireUnicode) is { } fp) return fp;

        if (res.GetAsDictionary(PdfName.ColorSpace) is { } spaces)
            foreach (var key in spaces.KeySet())
                if (IsCmyk(spaces.Get(key))) return NoCmyk;

        if (res.GetAsDictionary(PdfName.Shading) is { } shadings)
            foreach (var key in shadings.KeySet())
                if (shadings.GetAsDictionary(key) is { } sh && IsCmyk(sh.Get(PdfName.ColorSpace))) return NoCmyk;

        if (res.GetAsDictionary(PdfName.Pattern) is { } patterns)
            foreach (var key in patterns.KeySet())
            {
                var p = patterns.GetAsDictionary(key);
                if (p is null) continue;
                if (p.GetAsDictionary(PdfName.Shading) is { } psh && IsCmyk(psh.Get(PdfName.ColorSpace))) return NoCmyk;
                if (ResourceProblem(p.GetAsDictionary(PdfName.Resources), requireUnicode, seen) is { } pr) return pr;
            }

        if (res.GetAsDictionary(PdfName.ExtGState) is { } states)
            foreach (var key in states.KeySet())
                if (states.GetAsDictionary(key) is { } gs && (gs.ContainsKey(PdfName.TR) || gs.ContainsKey(PdfName.HTP)))
                    return "the document uses transfer functions";

        if (res.GetAsDictionary(PdfName.XObject) is { } xobjects)
            foreach (var key in xobjects.KeySet())
            {
                var x = xobjects.GetAsStream(key);
                if (x is null) continue;
                var sub = x.GetAsName(PdfName.Subtype);
                if (PdfName.Image.Equals(sub))
                {
                    if (IsCmyk(x.Get(PdfName.ColorSpace))) return NoCmyk;
                    if (x.ContainsKey(PdfName.Alternates) || x.ContainsKey(PdfName.OPI)) return "an image has alternates";
                }
                else if (PdfName.Form.Equals(sub))
                {
                    if (ResourceProblem(x.GetAsDictionary(PdfName.Resources), requireUnicode, seen) is { } fr) return fr;
                }
            }
        return null;
    }

    private static string? FontProblem(PdfDictionary font, bool requireUnicode)
    {
        if (requireUnicode && !font.ContainsKey(PdfName.ToUnicode)) return "some text has no Unicode mapping";
        var subtype = font.GetAsName(PdfName.Subtype);
        if (PdfName.Type3.Equals(subtype)) return null;

        PdfDictionary? descriptor = PdfName.Type0.Equals(subtype)
            ? font.GetAsArray(PdfName.DescendantFonts)?.GetAsDictionary(0)?.GetAsDictionary(PdfName.FontDescriptor)
            : font.GetAsDictionary(PdfName.FontDescriptor);

        bool embedded = descriptor is not null &&
            (descriptor.ContainsKey(PdfName.FontFile) || descriptor.ContainsKey(PdfName.FontFile2) || descriptor.ContainsKey(PdfName.FontFile3));
        return embedded ? null : "the document uses fonts that are not embedded";
    }

    private static bool IsCmyk(PdfObject? cs)
    {
        if (cs is PdfName n) return n.Equals(PdfName.DeviceCMYK);
        if (cs is PdfArray a)
            for (int i = 1; i < Math.Min(a.Size(), 4); i++)
                if (a.Get(i) is PdfName m && m.Equals(PdfName.DeviceCMYK)) return true;
        return false;
    }

    private sealed class CmykDetector : IContentOperator
    {
        public bool Seen { get; private set; }
        public void Reset() => Seen = false;
        public void Invoke(PdfCanvasProcessor processor, PdfLiteral @operator, IList<PdfObject> operands) => Seen = true;
    }

    private sealed class NullListener : IEventListener
    {
        public static readonly NullListener Instance = new();
        private static readonly HashSet<EventType> EmptyEvents = [];
        public void EventOccurred(iText.Kernel.Pdf.Canvas.Parser.Data.IEventData data, EventType type) { }
        public ICollection<EventType> GetSupportedEvents() => EmptyEvents;
    }
}
