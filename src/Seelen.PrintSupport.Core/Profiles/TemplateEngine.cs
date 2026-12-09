using System.Buffers;
using System.Globalization;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Profiles;

public sealed record TemplateContext(
    string? PrintJobName,
    string? Title = null,
    string? PrintJobAuthor = null,
    DateTimeOffset? Timestamp = null,
    int Counter = 1)
{
    public string SafeJobName => string.IsNullOrWhiteSpace(PrintJobName) ? "Document" : PrintJobName.Trim();
    public string SafeTitle => string.IsNullOrWhiteSpace(Title) ? SafeJobName : Title.Trim();
    public string SafeAuthor => string.IsNullOrWhiteSpace(PrintJobAuthor) ? Environment.UserName : PrintJobAuthor.Trim();
}

/// <summary>
/// Safe token substitution for Document (Title/Author), Save filename, and AutoSave folder templates.
/// Sanitizes filenames and blocks path traversal segments.
/// </summary>
public static class TemplateEngine
{
    private static readonly SearchValues<char> InvalidFileChars =
        SearchValues.Create(Path.GetInvalidFileNameChars().Where(c => !char.IsControl(c)).ToArray());

    public static IReadOnlyList<string> AvailableTokens { get; } =
    [
        "<PrintJobName>",
        "<Title>",
        "<PrintJobAuthor>",
        "<UserName>",
        "<Date>",
        "<Time>",
        "<Counter>",
    ];

    public static string ResolveText(string? template, TemplateContext ctx)
    {
        if (string.IsNullOrWhiteSpace(template)) return "";
        var now = ctx.Timestamp ?? DateTimeOffset.Now;
        return template
            .Replace("<PrintJobName>", ctx.SafeJobName, StringComparison.OrdinalIgnoreCase)
            .Replace("<Title>", ctx.SafeTitle, StringComparison.OrdinalIgnoreCase)
            .Replace("<PrintJobAuthor>", ctx.SafeAuthor, StringComparison.OrdinalIgnoreCase)
            .Replace("<UserName>", Environment.UserName, StringComparison.OrdinalIgnoreCase)
            .Replace("<Date>", now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("<Time>", now.ToString("HH-mm-ss", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Replace("<Counter>", ctx.Counter.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase)
            .Trim();
    }

    public static string ResolveFileName(string? template, TemplateContext ctx)
    {
        var raw = ResolveText(string.IsNullOrWhiteSpace(template) ? "<Title>" : template, ctx);
        var cleaned = string.Create(raw.Length, raw, static (span, src) =>
        {
            for (int i = 0; i < src.Length; i++)
            {
                var c = src[i];
                span[i] = InvalidFileChars.Contains(c) || char.IsControl(c) ? '_' : c;
            }
        }).Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "document" : cleaned;
    }

    public static string? ResolveFolder(string? template, TemplateContext ctx)
    {
        if (string.IsNullOrWhiteSpace(template)) return null;
        var safeCtx = ctx with
        {
            PrintJobName = SanitizeFolderToken(ctx.SafeJobName),
            Title = SanitizeFolderToken(ctx.SafeTitle),
            PrintJobAuthor = SanitizeFolderToken(ctx.SafeAuthor),
        };
        var expanded = SeelenPolicyStore.ExpandSafeUserVars(ResolveText(template, safeCtx));
        if (expanded.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return null;

        var segments = expanded.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s == "..")) return null; // block path traversal

        try { return Path.GetFullPath(expanded); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// True if <paramref name="hotFolderPath"/> is identical to or nested inside <paramref name="outputFolderPath"/>
    /// (or vice versa), which would cause an infinite conversion loop.
    /// </summary>
    public static bool IsHotFolderOutputConflict(string? hotFolderPath, string? outputFolderPath)
    {
        var hot = ResolveFolder(hotFolderPath, new TemplateContext("Sample"));
        var outDir = ResolveFolder(outputFolderPath, new TemplateContext("Sample"));
        if (hot is null || outDir is null) return false;

        var hNorm = hot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var oNorm = outDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return hNorm.StartsWith(oNorm, StringComparison.OrdinalIgnoreCase)
            || oNorm.StartsWith(hNorm, StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeFolderToken(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || c is '\\' or '/' or ':' || char.IsControl(c) ? '_' : c).ToArray())
            .Replace("..", "_", StringComparison.Ordinal)
            .Trim(' ', '.');
        return string.IsNullOrWhiteSpace(cleaned) ? "document" : cleaned;
    }

    public static string ResolveUniqueFilePath(string folder, string fileNameWithoutExt, string extension, bool uniqueOnly)
    {
        var ext = extension.StartsWith('.') ? extension : "." + extension;
        var baseName = fileNameWithoutExt.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
            ? fileNameWithoutExt[..^ext.Length]
            : fileNameWithoutExt;
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "document";

        var candidate = Path.Combine(folder, baseName + ext);
        if (!uniqueOnly || !File.Exists(candidate)) return candidate;

        var existing = new HashSet<string>(
            Directory.EnumerateFiles(folder, $"{baseName}*{ext}"),
            StringComparer.OrdinalIgnoreCase);

        for (int i = 2; i < 10_000; i++)
        {
            var next = Path.Combine(folder, $"{baseName} ({i}){ext}");
            if (!existing.Contains(next)) return next;
        }
        return Path.Combine(folder, $"{baseName}_{Guid.NewGuid():N}{ext}");
    }
}
