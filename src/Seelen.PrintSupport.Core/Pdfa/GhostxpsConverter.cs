using System.Diagnostics;
using System.Globalization;
using Seelen.PrintSupport.Core.Diagnostics;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Converts OXPS/XPS documents to PDF outside <c>backgroundTaskHost.exe</c> using GhostXPS (<c>bin\gxpswin64.exe</c>).
/// Keeps the AppContainer background task lightweight and gives the desktop UI fast native conversion + cancel support.
/// </summary>
public sealed class GhostxpsConverter(string root, string workDir, TimeSpan? timeout = null, bool requireSignedBinary = false)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(3);
    private string Exe => Path.Combine(root, "bin", "gxpswin64.exe");
    private string Dll => Path.Combine(root, "bin", "gxpsdll64.dll");

    public bool IsAvailable => Environment.Is64BitOperatingSystem && File.Exists(Exe);

    public async Task<bool> ConvertAsync(string inputOxps, string outputPdf, CancellationToken ct)
    {
        if (!IsAvailable) return false;
        if (!IsTrustedBinaryLocation())
        {
            FileLog.Warn("gxps: untrusted binary location");
            return false;
        }
        if (requireSignedBinary && (!GhostscriptPdfaConverter.VerifyAuthenticode(Exe)
            || (File.Exists(Dll) && !GhostscriptPdfaConverter.VerifyAuthenticode(Dll))))
        {
            FileLog.Warn("gxps: binary signature is not trusted");
            return false;
        }

        Directory.CreateDirectory(workDir);
        var threads = Math.Clamp(Environment.ProcessorCount, 2, 8).ToString(CultureInfo.InvariantCulture);
        try
        {
            var psi = new ProcessStartInfo(Exe)
            {
                WorkingDirectory = workDir,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            psi.ArgumentList.Add("-dBATCH");
            psi.ArgumentList.Add("-dNOPAUSE");
            psi.ArgumentList.Add("-dQUIET");
            psi.ArgumentList.Add("-dSAFER");
            psi.ArgumentList.Add("-sDEVICE=pdfwrite");
            psi.ArgumentList.Add("-dPDFA=2");
            psi.ArgumentList.Add("-dPDFACompatibilityPolicy=1");
            psi.ArgumentList.Add("-sColorConversionStrategy=RGB");
            psi.ArgumentList.Add($"-dNumRenderingThreads={threads}");
            psi.ArgumentList.Add("-dBufferSpace=67108864");
            psi.ArgumentList.Add("-dDetectDuplicateImages=true");
            psi.ArgumentList.Add("-dCompressFonts=true");
            psi.ArgumentList.Add($"-sOutputFile={outputPdf}");
            psi.ArgumentList.Add(inputOxps);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("GhostXPS did not start");
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            _ = proc.StandardOutput.ReadToEndAsync(ct);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_timeout);
            try { await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                TryDelete(outputPdf);
                ct.ThrowIfCancellationRequested();
                FileLog.Warn("gxps: conversion timed out");
                return false;
            }

            if (proc.ExitCode != 0 || !File.Exists(outputPdf) || new FileInfo(outputPdf).Length == 0)
            {
                FileLog.Warn($"gxps: exit {proc.ExitCode}: {Truncate(await stderr.ConfigureAwait(false))}");
                TryDelete(outputPdf);
                return false;
            }

            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            FileLog.Warn("gxps: failed " + ex.GetType().Name + ": " + ex.Message);
            TryDelete(outputPdf);
            return false;
        }
    }

    private bool IsTrustedBinaryLocation()
    {
        try
        {
            var installed = Path.GetFullPath(Windows.ApplicationModel.Package.Current.InstalledPath)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return Path.GetFullPath(Exe).StartsWith(installed, StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static string Truncate(string s) => s.Length <= 400 ? s.Trim() : s[..400].Trim();

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
