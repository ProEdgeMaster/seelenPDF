namespace Seelen.PrintSupport.Core.Ipp.Server;

public sealed record IppPrinterOptions
{
    public int Port { get; init; } = 8631;
    public string Path { get; init; } = "/ipp/print";
    public string PrinterName { get; init; } = "Seelen Print";
    public string PrinterInfo { get; init; } = "Seelen virtual PDF printer";
    public string MakeAndModel { get; init; } = "Seelen Print Support PDF";

    /// <summary>Stable identity so Windows recognises the same printer across restarts.</summary>
    public Guid Uuid { get; init; } = new("3b6c1c1e-6f43-4a0b-9d0c-5c0c2a5d7e11");
}

/// <summary>The printer-attributes returned by Get-Printer-Attributes (IPP Everywhere subset, PDF only).</summary>
public static class IppPrinterDescription
{
    public const ushort OpPrintJob = 0x0002;
    public const ushort OpValidateJob = 0x0004;
    public const ushort OpCancelJob = 0x0008;
    public const ushort OpGetJobAttributes = 0x0009;
    public const ushort OpGetJobs = 0x000A;
    public const ushort OpGetPrinterAttributes = 0x000B;

    private static readonly int[] SupportedOperations =
        [OpPrintJob, OpValidateJob, OpCancelJob, OpGetJobAttributes, OpGetJobs, OpGetPrinterAttributes];

    public static List<IppAttribute> Build(Uri printerUri, IppPrinterOptions o, int queuedJobs, TimeSpan uptime)
    {
        ArgumentNullException.ThrowIfNull(printerUri);
        ArgumentNullException.ThrowIfNull(o);
        var uri = printerUri.ToString();

        static IppAttribute A(string name, params IppValue[] v) => new(name, v);
        static IppValue[] Kw(params string[] v) => [.. v.Select(IppValues.Keyword)];
        static IppValue[] En(params int[] v) => [.. v.Select(IppValues.Enum)];

        // media sizes are in hundredths of a millimetre; virtual PDF printer has zero physical margins
        static IppValue Media(int x, int y) => IppValues.Collection(
            A("media-size", IppValues.Collection(
                A("x-dimension", IppValues.Integer(x)),
                A("y-dimension", IppValues.Integer(y)))),
            A("media-bottom-margin", IppValues.Integer(0)),
            A("media-left-margin", IppValues.Integer(0)),
            A("media-right-margin", IppValues.Integer(0)),
            A("media-top-margin", IppValues.Integer(0)));

        return
        [
            A("printer-uri-supported", IppValues.Uri(uri)),
            A("uri-security-supported", IppValues.Keyword("none")),
            A("uri-authentication-supported", IppValues.Keyword("none")),
            A("printer-name", IppValues.Name(o.PrinterName)),
            A("printer-info", IppValues.Text(o.PrinterInfo)),
            A("printer-location", IppValues.Text("")),
            A("printer-make-and-model", IppValues.Text(o.MakeAndModel)),
            A("printer-device-id", IppValues.Text("MFG:Seelen;MDL:Print;CMD:PDF;")),
            A("printer-uuid", IppValues.Uri("urn:uuid:" + o.Uuid)),
            A("printer-state", IppValues.Enum(3)),
            A("printer-state-reasons", IppValues.Keyword("none")),
            A("printer-state-message", IppValues.Text("")),
            A("printer-is-accepting-jobs", IppValues.Boolean(true)),
            A("queued-job-count", IppValues.Integer(queuedJobs)),
            A("printer-up-time", IppValues.Integer((int)uptime.TotalSeconds + 1)),
            A("ipp-versions-supported", Kw("1.1", "2.0")),
            A("operations-supported", En(SupportedOperations)),
            A("charset-configured", IppValues.Charset("utf-8")),
            A("charset-supported", IppValues.Charset("utf-8")),
            A("natural-language-configured", IppValues.NaturalLanguage("en")),
            A("generated-natural-language-supported", IppValues.NaturalLanguage("en")),
            A("document-format-default", IppValues.MimeType("application/pdf")),
            A("document-format-supported", IppValues.MimeType("application/pdf"), IppValues.MimeType("application/octet-stream")),
            A("document-format-preferred", IppValues.MimeType("application/pdf")),
            A("pdf-versions-supported", Kw("adobe-1.4", "adobe-1.5", "adobe-1.6", "adobe-1.7")),
            A("pdl-override-supported", IppValues.Keyword("not-attempted")),
            A("compression-supported", IppValues.Keyword("none")),
            A("multiple-document-jobs-supported", IppValues.Boolean(false)),
            A("which-jobs-supported", Kw("completed", "not-completed")),
            A("job-creation-attributes-supported", Kw("copies", "sides", "media", "media-col", "print-quality", "orientation-requested", "print-color-mode", "finishings")),
            A("color-supported", IppValues.Boolean(true)),
            A("print-color-mode-supported", Kw("color", "monochrome")),
            A("print-color-mode-default", IppValues.Keyword("color")),
            A("sides-supported", Kw("one-sided", "two-sided-long-edge", "two-sided-short-edge")),
            A("sides-default", IppValues.Keyword("one-sided")),
            A("print-quality-supported", En(3, 4, 5)),
            A("print-quality-default", IppValues.Enum(4)),
            A("copies-supported", IppValues.Range(1, 999)),
            A("copies-default", IppValues.Integer(1)),
            A("orientation-requested-supported", En(3, 4, 5, 6)),
            A("orientation-requested-default", IppValues.Enum(3)),
            A("finishings-supported", En(3)),
            A("finishings-default", IppValues.Enum(3)),
            A("number-up-supported", IppValues.Integer(1)),
            A("number-up-default", IppValues.Integer(1)),
            A("printer-resolution-supported",
                IppValues.ResolutionDpi(150, 150),
                IppValues.ResolutionDpi(300, 300),
                IppValues.ResolutionDpi(600, 600)),
            A("printer-resolution-default", IppValues.ResolutionDpi(300, 300)),
            A("media-supported", Kw(
                "iso_a4_210x297mm", "iso_a3_297x420mm", "iso_a5_148x210mm",
                "na_letter_8.5x11in", "na_legal_8.5x14in", "na_ledger_11x17in")),
            A("media-default", IppValues.Keyword("iso_a4_210x297mm")),
            A("media-ready", Kw(
                "iso_a4_210x297mm", "iso_a3_297x420mm", "iso_a5_148x210mm",
                "na_letter_8.5x11in", "na_legal_8.5x14in", "na_ledger_11x17in")),
            A("media-col-default", Media(21000, 29700)),
            A("media-col-ready",
                Media(21000, 29700), Media(29700, 42000), Media(14800, 21000),
                Media(21590, 27940), Media(21590, 35560), Media(27940, 43180)),
            A("media-col-database",
                Media(21000, 29700), Media(29700, 42000), Media(14800, 21000),
                Media(21590, 27940), Media(21590, 35560), Media(27940, 43180)),
            A("media-col-supported", Kw(
                "media-size", "media-bottom-margin", "media-left-margin", "media-right-margin", "media-top-margin")),
            A("pages-per-minute", IppValues.Integer(60)),
            A("pages-per-minute-color", IppValues.Integer(60)),
        ];
    }
}
