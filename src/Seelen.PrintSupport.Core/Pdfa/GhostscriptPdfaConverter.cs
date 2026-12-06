using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Rewrites a PDF as PDF/A-2b or -3b with Ghostscript, run as a separate process (never loaded in-process).
/// Layout under <paramref name="root"/>: bin\gswin64c.exe, lib\PDFA_def.ps, iccprofiles\srgb.icc (+ Resource).
/// Ghostscript always declares conformance B, so it cannot produce the U levels.
/// </summary>
public sealed partial class GhostscriptPdfaConverter(string root, string workDir, TimeSpan? timeout = null)
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(2);
    private string Exe => Path.Combine(root, "bin", "gswin64c.exe");
    private string Template => Path.Combine(root, "lib", "PDFA_def.ps");
    private string Icc => Path.Combine(root, "iccprofiles", "srgb.icc");

    public bool IsAvailable => Environment.Is64BitOperatingSystem && File.Exists(Exe) && File.Exists(Template) && File.Exists(Icc);

    public async Task<PdfArchiveResult> ConvertAsync(string input, string output, PdfALevel level, CancellationToken ct)
    {
        if (PdfALevels.Conformance(level) != "B") return PdfArchiveResult.NotApplied("Ghostscript cannot produce Unicode (u) levels");
        if (!IsAvailable) return PdfArchiveResult.NotApplied("the PDF/A converter is not available");

        var job = Path.Combine(workDir, "gs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        try
        {
            var def = Path.Combine(job, "PDFA_def.ps");
            await File.WriteAllTextAsync(def, BuildDefinition(await File.ReadAllTextAsync(Template, ct).ConfigureAwait(false)),
                Encoding.ASCII, ct).ConfigureAwait(false);

            var psi = new ProcessStartInfo(Exe)
            {
                WorkingDirectory = job,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in new[]
            {
                "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER",
                "-sDEVICE=pdfwrite", $"-dPDFA={PdfALevels.Part(level)}", "-dPDFACompatibilityPolicy=1",
                "-sColorConversionStrategy=RGB", $"--permit-file-read={Icc}",
                $"-sOutputFile={output}", def, input,
            }) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Ghostscript did not start");
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            _ = proc.StandardOutput.ReadToEndAsync(ct);

            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(_timeout);
            try { await proc.WaitForExitAsync(limit.Token).ConfigureAwait(false); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                TryDelete(output);
                ct.ThrowIfCancellationRequested();
                return PdfArchiveResult.NotApplied("the PDF/A conversion took too long");
            }

            if (proc.ExitCode != 0 || !File.Exists(output) || new FileInfo(output).Length == 0)
            {
                FileLog.Write($"pdfa: ghostscript exit {proc.ExitCode}: {Truncate(await stderr.ConfigureAwait(false))}");
                TryDelete(output);
                return PdfArchiveResult.NotApplied("the PDF/A conversion failed");
            }
            return PdfArchiveResult.Done(PdfaEngine.Ghostscript);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Write("pdfa: ghostscript error " + ex.GetType().Name + ": " + ex.Message);
            TryDelete(output);
            return PdfArchiveResult.NotApplied("the PDF/A conversion failed");
        }
        finally
        {
            try { Directory.Delete(job, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The shipped template with its ICC path pointed at our profile (PostScript string, forward slashes).</summary>
    private string BuildDefinition(string template)
    {
        var path = Icc.Replace('\\', '/').Replace("(", "\\(").Replace(")", "\\)");
        return IccPath().Replace(template, "/ICCProfile (" + path.Replace("$", "$$") + ")", 1);
    }

    [GeneratedRegex(@"/ICCProfile\s*\([^)]*\)")]
    private static partial Regex IccPath();

    private static string Truncate(string s) => s.Length <= 400 ? s.Trim() : s[..400].Trim();

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
