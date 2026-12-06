using System.Globalization;
using System.Text.RegularExpressions;

namespace Seelen.PrintSupport.Core.Settings;

/// <summary>Descriptive &amp; archival metadata written into the PDF. A null field is left as it is; an empty one removes it.</summary>
public sealed record PdfMetadata(
    string? Title,
    string? Author,
    string? Subject,
    string? Keywords,
    string? Language,
    string? ClassificationCode = null,
    string? OrganizationalUnit = null,
    string? ProcessNumber = null,
    string? DocumentType = null)
{
    public bool IsEmpty =>
        Title is null && Author is null && Subject is null && Keywords is null && Language is null
        && ClassificationCode is null && OrganizationalUnit is null && ProcessNumber is null && DocumentType is null;
}

public static partial class DocumentMetadata
{
    public const int MaxTitle = 256, MaxAuthor = 128, MaxSubject = 256, MaxKeywords = 256;

    /// <summary>Languages offered by default. Empty string = follow Windows. Anything else is entered as a BCP 47 code.</summary>
    public static IReadOnlyList<string> CommonLanguages { get; } =
        ["pt-PT", "pt-BR", "en-GB", "en-US", "es-ES", "fr-FR", "de-DE", "it-IT", "nl-NL"];

    /// <summary>Single line, no control characters, trimmed and capped.</summary>
    public static string Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var chars = value.Select(c => char.IsControl(c) ? ' ' : c).ToArray();
        var s = new string(chars).Trim();
        return s.Length <= max ? s : s[..max].TrimEnd();
    }

    /// <summary>Application names that apps append to the window title ("page - Pesquisa Google"), not part of the document title.</summary>
    [GeneratedRegex(@"\s+[-–—|]\s+(Pesquisa Google|Google Search|Google Chrome|Microsoft Edge|Mozilla Firefox|Microsoft Word|Microsoft Excel|Microsoft PowerPoint|Word|Excel|PowerPoint|Bloco de Notas|Notepad|Adobe Acrobat( Reader)?|Visual Studio Code)$", RegexOptions.IgnoreCase)]
    private static partial Regex AppSuffix();

    [GeneratedRegex(@"\.(docx?|xlsx?|pptx?|txt|rtf|odt|pdf|html?)$", RegexOptions.IgnoreCase)]
    private static partial Regex FileExt();

    /// <summary>A document title from the printing app job title: no unsaved marker, application suffix or file extension.</summary>
    public static string CleanTitle(string? jobTitle)
    {
        var t = Clean(jobTitle?.TrimStart('*', ' '), MaxTitle);
        t = AppSuffix().Replace(t, "");
        t = FileExt().Replace(t, "");
        return t.Trim();
    }

    public static bool IsValidLanguage(string? tag) => !string.IsNullOrEmpty(tag) && Bcp47().IsMatch(tag);

    /// <summary>"" (follow Windows) or a valid code; anything else becomes "".</summary>
    public static string NormalizeLanguage(string? tag) => IsValidLanguage(tag?.Trim()) ? tag!.Trim() : "";

    /// <summary>The language to stamp: the chosen code, or the Windows display language when automatic.</summary>
    public static string ResolveLanguage(string? setting)
    {
        if (IsValidLanguage(setting)) return setting!;
        try
        {
            var langs = Windows.System.UserProfile.GlobalizationPreferences.Languages;
            if (langs.Count > 0 && IsValidLanguage(langs[0])) return langs[0];
        }
        catch (Exception) { }
        var ui = CultureInfo.CurrentUICulture.Name;
        return IsValidLanguage(ui) ? ui : "en";
    }

    [GeneratedRegex(@"^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8}){0,3}$")]
    private static partial Regex Bcp47();
}
