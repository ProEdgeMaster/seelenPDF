using System.Security.Cryptography;
using System.Text;
using iText.Kernel.Pdf;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Profiles;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Applies AES-128 or AES-256 encryption and user permissions to a PDF.
/// Never run on PDF/A documents (ISO 19005 forbids encryption).
/// </summary>
public sealed class ITextSecurityWriter
{
    public Task<bool> ApplyAsync(string input, string output, PdfSecurityOptions sec, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!sec.Encrypt) return false;
            try
            {
                using var writer = new PdfWriter(output, BuildWriterProperties(sec));
                using var doc = new PdfDocument(new PdfReader(input), writer);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                FileLog.Write("security: encryption failed " + ex.GetType().Name + ": " + ex.Message);
                try { File.Delete(output); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                return false;
            }
        }, ct);

    public Task<bool> ApplyToStreamAsync(string input, Stream output, PdfSecurityOptions sec, CancellationToken ct) =>
        Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (!sec.Encrypt) return false;
            try
            {
                var writer = new PdfWriter(output, BuildWriterProperties(sec));
                writer.SetCloseStream(false);
                using var doc = new PdfDocument(new PdfReader(input), writer);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                FileLog.Write("security: stream encryption failed " + ex.GetType().Name + ": " + ex.Message);
                return false;
            }
        }, ct);

    internal static WriterProperties BuildWriterProperties(PdfSecurityOptions sec)
    {
        var userPwd = sec.RequireOpenPassword
            ? DpapiProtector.Unprotect(sec.ProtectedUserPassword)
            : null;
        var ownerPwd = DpapiProtector.Unprotect(sec.ProtectedOwnerPassword);

        byte[]? userBytes = string.IsNullOrEmpty(userPwd) ? null : Encoding.UTF8.GetBytes(userPwd);
        byte[] ownerBytes = string.IsNullOrEmpty(ownerPwd)
            ? RandomNumberGenerator.GetBytes(24)
            : Encoding.UTF8.GetBytes(ownerPwd);

        int perms = 0;
        if (sec.AllowPrint)
            perms |= sec.RestrictLowQualityPrint ? EncryptionConstants.ALLOW_PRINTING : (EncryptionConstants.ALLOW_PRINTING | EncryptionConstants.ALLOW_DEGRADED_PRINTING);
        if (sec.AllowCopy) perms |= EncryptionConstants.ALLOW_COPY;
        if (sec.AllowScreenReaders) perms |= EncryptionConstants.ALLOW_SCREENREADERS;
        if (sec.AllowEditDocument) perms |= EncryptionConstants.ALLOW_MODIFY_CONTENTS;
        if (sec.AllowComments) perms |= EncryptionConstants.ALLOW_MODIFY_ANNOTATIONS;
        if (sec.AllowForms) perms |= EncryptionConstants.ALLOW_FILL_IN;
        if (sec.AllowAssembly) perms |= EncryptionConstants.ALLOW_ASSEMBLY;

        int alg = sec.EncryptionLevel == PdfEncryptionLevel.Aes128
            ? EncryptionConstants.ENCRYPTION_AES_128
            : EncryptionConstants.ENCRYPTION_AES_256;

        return new WriterProperties()
            .SetFullCompressionMode(true)
            .SetStandardEncryption(userBytes, ownerBytes, perms, alg);
    }
}
