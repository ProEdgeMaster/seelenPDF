using System.Xml.Linq;

namespace Seelen.PrintSupport.Core.Schema;

public static class PrintSchemaNames
{
    public const string PskUri    = "http://schemas.microsoft.com/windows/2003/08/printing/printschemakeywords";
    public const string Psk12Uri  = "http://schemas.microsoft.com/windows/2013/12/printing/printschemakeywordsv12";
    public const string PsfUri    = "http://schemas.microsoft.com/windows/2003/08/printing/printschemaframework";
    public const string Psf2Uri   = "http://schemas.microsoft.com/windows/2013/12/printing/printschemaframework2";
    public const string XsiUri    = "http://www.w3.org/2001/XMLSchema-instance";
    public const string XsdUri    = "http://www.w3.org/2001/XMLSchema";
    public const string SeelenUri = "http://schemas.seelen.io/printing/2026/01/features";

    public static readonly XNamespace Psk    = PskUri;
    public static readonly XNamespace Psk12  = Psk12Uri;
    public static readonly XNamespace Psf    = PsfUri;
    public static readonly XNamespace Psf2   = Psf2Uri;
    public static readonly XNamespace Xsi    = XsiUri;
    public static readonly XNamespace Xsd    = XsdUri;
    public static readonly XNamespace Seelen = SeelenUri;

    public static class Features
    {
        public const string AutoRoute     = "AutoRoute";
        public const string PdfA          = "PdfA";
        public const string SilentExport  = "SilentExport";
        public const string Watermark     = "Watermark";
        public const string WatermarkText = "WatermarkText"; // parameter
        public static readonly string[] All = [AutoRoute, PdfA, SilentExport, Watermark];
    }

    public const string OptionOn               = "On";
    public const string OptionOff              = "Off";
    public const string WatermarkEmptySentinel = "None";
    public const int WatermarkMaxLength        = 64;
}
