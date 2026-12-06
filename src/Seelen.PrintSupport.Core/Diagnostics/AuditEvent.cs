using System.Security.Cryptography;
using iText.Kernel.Pdf;

namespace Seelen.PrintSupport.Core.Diagnostics;

/// <summary>
/// PII-free document-management audit event (ISO 15489 / OAIS / ISO 27001:2022)
/// for SIEM (ManageEngine Log360 / Syslog RFC 5424) and local audit log.
/// </summary>
public sealed record AuditEvent(
    string EventId,
    string JobId,
    string ProfileId,
    string Outcome,
    bool PdfA,
    bool OcrApplied,
    string Encryption,
    string? OutputSha256,
    long DurationMs,
    string? Detail = null,
    string? InputFormat = null,
    string? InputSha256 = null,
    long? OutputSizeBytes = null,
    int? PageCount = null,
    string? PdfALevel = null,
    string? ArchiveEngine = null,
    string? ColorModel = null,
    string? DocLanguage = null,
    bool OaisSidecarEmitted = false,
    string? UserAccount = null)
{
    public static string CurrentUserAccount =>
        string.IsNullOrWhiteSpace(Environment.UserDomainName)
            ? Environment.UserName
            : $"{Environment.UserDomainName}\\{Environment.UserName}";

    public static async Task<string?> ComputeFileSha256Async(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static int? TryGetPageCount(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return null;
        try
        {
            using var reader = new PdfReader(path);
            using var doc = new PdfDocument(reader);
            return doc.GetNumberOfPages();
        }
        catch (Exception)
        {
            return null;
        }
    }
}
