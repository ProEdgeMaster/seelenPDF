using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Profiles;

public enum PdfEncryptionLevel
{
    Aes128 = 0,
    Aes256 = 1,
}

public enum PdfColorModel
{
    Rgb = 0,
    Cmyk = 1,
    Gray = 2,
}

public sealed record DocumentProfileOptions(
    string TitleTemplate = "<PrintJobName>",
    string AuthorTemplate = "<PrintJobAuthor>",
    string Subject = "",
    string Keywords = "",
    string Language = "",
    bool ApplyMetadata = true);

public sealed record ArchivalProfileOptions(
    string ClassificationCode = "",
    string OrganizationalUnit = "",
    string ProcessNumber = "",
    string DocumentType = "",
    bool EmitOaisSidecar = false);

public sealed record SaveProfileOptions(
    string OutputFormat = "PDF",
    bool ShowProgress = true,
    bool OpenViewerAfterSave = false,
    bool SkipDetailsWindow = false,
    string FileNameTemplate = "<Title>",
    bool UseDefaultFolder = false,
    string DefaultFolderTemplate = "");

public sealed record AutoSaveProfileOptions(
    bool Enabled = false,
    bool UniqueFilenamesOnly = true,
    string TargetFolderTemplate = "",
    bool HotFolderEnabled = false,
    string HotFolderPath = "");

public sealed record PdfGeneralOptions(
    bool PdfA = false,
    PdfALevel PdfALevel = PdfALevel.PdfA2b,
    PdfColorModel ColorModel = PdfColorModel.Rgb,
    bool NormalizeToA4 = false);

public sealed record PdfSecurityOptions(
    bool Encrypt = false,
    PdfEncryptionLevel EncryptionLevel = PdfEncryptionLevel.Aes256,
    bool RequireOpenPassword = false,
    string? ProtectedUserPassword = null,
    string? ProtectedOwnerPassword = null,
    bool AllowCopy = true,
    bool AllowPrint = true,
    bool RestrictLowQualityPrint = false,
    bool AllowScreenReaders = true,
    bool AllowEditDocument = false,
    bool AllowComments = false,
    bool AllowForms = true,
    bool AllowAssembly = false);

public sealed record OcrProfileOptions(
    bool Enabled = false,
    string Language = "",
    bool SkipPagesWithText = true,
    bool AccurateTextAlignment = true);

public sealed record PrintProfile(
    string Id,
    string Name,
    bool IsBuiltIn,
    DocumentProfileOptions Document,
    SaveProfileOptions Save,
    AutoSaveProfileOptions AutoSave,
    PdfGeneralOptions Pdf,
    PdfSecurityOptions? Security = null,
    OcrProfileOptions? Ocr = null,
    ArchivalProfileOptions? Archival = null)
{
    public const string DefaultId = "default";
    public const string PdfA2bId = "pdfa-2b";

    public PdfSecurityOptions EffectiveSecurity => Security ?? new PdfSecurityOptions();
    public OcrProfileOptions EffectiveOcr => Ocr ?? new OcrProfileOptions();
    public ArchivalProfileOptions EffectiveArchival => Archival ?? new ArchivalProfileOptions();

    public static PrintProfile CreateDefault(string displayName = "<Perfil Predefinido>") => new(
        DefaultId,
        displayName,
        IsBuiltIn: true,
        new DocumentProfileOptions(),
        new SaveProfileOptions(),
        new AutoSaveProfileOptions(),
        new PdfGeneralOptions(PdfA: false, PdfALevel: PdfALevel.PdfA2b),
        new PdfSecurityOptions(),
        new OcrProfileOptions(),
        new ArchivalProfileOptions());

    public static PrintProfile CreatePdfA2b(string displayName = "PDF/A-2b") => new(
        PdfA2bId,
        displayName,
        IsBuiltIn: true,
        new DocumentProfileOptions(),
        new SaveProfileOptions(),
        new AutoSaveProfileOptions(),
        new PdfGeneralOptions(PdfA: true, PdfALevel: PdfALevel.PdfA2b),
        new PdfSecurityOptions(),
        new OcrProfileOptions(),
        new ArchivalProfileOptions());
}

public sealed record PrintProfileSet(
    string ActiveProfileId,
    List<PrintProfile> Profiles,
    Dictionary<string, string>? PrinterProfiles = null);
