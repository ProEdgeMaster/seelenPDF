using System.Security.Cryptography;
using System.Text.Json;
using Seelen.PrintSupport.Core.Contracts;

namespace Seelen.PrintSupport.Core.Profiles;

public sealed record OaisSidecar(
    string JobId,
    string FileName,
    string Sha256,
    long SizeBytes,
    DateTimeOffset CreatedUtc,
    string ProfileId,
    string ProfileName,
    bool PdfA,
    string? PdfALevel,
    bool OcrApplied,
    string? Title,
    string? Author,
    string? Subject,
    string? Language,
    string? ClassificationCode,
    string? OrganizationalUnit,
    string? ProcessNumber,
    string? DocumentType)
{
    public static async Task<string> WriteForPdfAsync(
        string pdfPath,
        string jobId,
        PrintProfile profile,
        bool pdfAApplied,
        bool ocrApplied,
        string? title,
        string? author,
        string? subject,
        string? language,
        CancellationToken ct)
    {
        var info = new FileInfo(pdfPath);
        string sha256;
        await using (var fs = new FileStream(pdfPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
            sha256 = Convert.ToHexString(hash).ToLowerInvariant();
        }

        var archival = profile.EffectiveArchival;
        var sidecar = new OaisSidecar(
            JobId: jobId,
            FileName: info.Name,
            Sha256: sha256,
            SizeBytes: info.Length,
            CreatedUtc: DateTimeOffset.UtcNow,
            ProfileId: profile.Id,
            ProfileName: profile.Name,
            PdfA: pdfAApplied,
            PdfALevel: pdfAApplied ? profile.Pdf.PdfALevel.ToString() : null,
            OcrApplied: ocrApplied,
            Title: NonEmpty(title),
            Author: NonEmpty(author),
            Subject: NonEmpty(subject),
            Language: NonEmpty(language),
            ClassificationCode: NonEmpty(archival.ClassificationCode),
            OrganizationalUnit: NonEmpty(archival.OrganizationalUnit),
            ProcessNumber: NonEmpty(archival.ProcessNumber),
            DocumentType: NonEmpty(archival.DocumentType));

        var sidecarPath = pdfPath + ".metadata.json";
        var json = JsonSerializer.Serialize(sidecar, SeelenJson.Default.OaisSidecar);
        await File.WriteAllTextAsync(sidecarPath, json, ct).ConfigureAwait(false);
        return sidecarPath;
    }

    private static string? NonEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
