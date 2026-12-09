using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using iText.Kernel.Pdf;
using iText.Kernel.Utils;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Rewrites a PDF as PDF/A-2b or -3b with Ghostscript, run as a separate process (never loaded in-process).
/// Layout under <paramref name="root"/>: bin\gswin64c.exe, lib\PDFA_def.ps, iccprofiles\srgb.icc (+ Resource).
/// Ghostscript always declares conformance B, so it cannot produce the U levels.
/// </summary>
public sealed partial class GhostscriptPdfaConverter(string root, string workDir, TimeSpan? timeout = null, bool requireSignedBinary = false)
{
    public const int ParallelChunkThresholdPages = 100;
    public const int ChunkSizePages = 50;

    private static readonly ConcurrentDictionary<string, string> TemplateCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime LastWriteUtc), bool> SignatureCache = new();
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromMinutes(2);
    private string Exe => Path.Combine(root, "bin", "gswin64c.exe");
    private string Dll => Path.Combine(root, "bin", "gsdll64.dll");
    private string Template => Path.Combine(root, "lib", "PDFA_def.ps");
    private string IccFor(Profiles.PdfColorModel colorModel) => Path.Combine(root, "iccprofiles", colorModel switch
    {
        Profiles.PdfColorModel.Cmyk => "default_cmyk.icc",
        Profiles.PdfColorModel.Gray => "sgray.icc",
        _ => "srgb.icc",
    });
    private string Icc => IccFor(Profiles.PdfColorModel.Rgb);

    public bool IsAvailable => Environment.Is64BitOperatingSystem && File.Exists(Exe) && File.Exists(Template) && File.Exists(Icc);

    public Task<PdfArchiveResult> ConvertAsync(string input, string output, PdfALevel level, CancellationToken ct)
        => ConvertAsync(input, output, level, Profiles.PdfColorModel.Rgb, ct);

    public async Task<PdfArchiveResult> ConvertAsync(string input, string output, PdfALevel level, Profiles.PdfColorModel colorModel, CancellationToken ct)
    {
        if (PdfALevels.Conformance(level) != "B") return PdfArchiveResult.NotApplied("Ghostscript cannot produce Unicode (u) levels");
        var guard = ValidatePreconditions();
        if (guard is not null) return guard;

        var job = Path.Combine(workDir, "gs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        try
        {
            var icc = File.Exists(IccFor(colorModel)) ? IccFor(colorModel) : Icc;
            var def = Path.Combine(job, "PDFA_def.ps");
            var templateText = TemplateCache.TryGetValue(Template, out var cached)
                ? cached
                : TemplateCache[Template] = await File.ReadAllTextAsync(Template, ct).ConfigureAwait(false);
            await File.WriteAllTextAsync(def, BuildDefinition(templateText, icc),
                Encoding.ASCII, ct).ConfigureAwait(false);

            var threads = Math.Clamp(Environment.ProcessorCount, 2, 8).ToString(CultureInfo.InvariantCulture);
            int pageCount = TryGetPageCount(input);
            if (pageCount >= ParallelChunkThresholdPages)
            {
                return await ConvertParallelChunksAsync(job, input, output, level, colorModel, def, icc, threads, pageCount, ct).ConfigureAwait(false);
            }

            var args = new[]
            {
                "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER",
                "-sDEVICE=pdfwrite", $"-dPDFA={PdfALevels.Part(level)}", "-dPDFACompatibilityPolicy=1",
                $"-dNumRenderingThreads={threads}", "-dBufferSpace=67108864",
                "-dDetectDuplicateImages=true", "-dCompressFonts=true",
                $"-sColorConversionStrategy={StrategyFor(colorModel)}", $"--permit-file-read={icc}",
                $"-sOutputFile={output}", def, input,
            };
            return await RunGhostscriptAsync(job, output, args, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(job, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static int TryGetPageCount(string input)
    {
        try
        {
            using var reader = new PdfReader(input);
            using var doc = new PdfDocument(reader);
            return doc.GetNumberOfPages();
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private async Task<PdfArchiveResult> ConvertParallelChunksAsync(
        string jobDir,
        string input,
        string output,
        PdfALevel level,
        Profiles.PdfColorModel colorModel,
        string defPath,
        string iccPath,
        string threadsPerChunk,
        int pageCount,
        CancellationToken ct)
    {
        var chunks = new List<(int Index, string InputPath, string OutputPath)>();
        using (var srcDoc = new PdfDocument(new PdfReader(input)))
        {
            int idx = 0;
            for (int start = 1; start <= pageCount; start += ChunkSizePages)
            {
                int end = Math.Min(start + ChunkSizePages - 1, pageCount);
                var chunkIn = Path.Combine(jobDir, $"chunk-{idx}.in.pdf");
                var chunkOut = Path.Combine(jobDir, $"chunk-{idx}.out.pdf");
                using (var chunkDoc = new PdfDocument(new PdfWriter(chunkIn)))
                {
                    srcDoc.CopyPagesTo(start, end, chunkDoc);
                }
                chunks.Add((idx, chunkIn, chunkOut));
                idx++;
            }
        }

        FileLog.Info($"pdfa: parallel split-merge {pageCount} pages into {chunks.Count} chunks");
        var parallelOpts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 4),
            CancellationToken = ct,
        };

        var failures = 0;
        await Parallel.ForEachAsync(chunks, parallelOpts, async (chunk, token) =>
        {
            var args = new[]
            {
                "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER",
                "-sDEVICE=pdfwrite", $"-dPDFA={PdfALevels.Part(level)}", "-dPDFACompatibilityPolicy=1",
                $"-dNumRenderingThreads={threadsPerChunk}", "-dBufferSpace=67108864",
                "-dDetectDuplicateImages=true", "-dCompressFonts=true",
                $"-sColorConversionStrategy={StrategyFor(colorModel)}", $"--permit-file-read={iccPath}",
                $"-sOutputFile={chunk.OutputPath}", defPath, chunk.InputPath,
            };
            var res = await RunGhostscriptAsync(jobDir, chunk.OutputPath, args, token).ConfigureAwait(false);
            if (!res.Applied) Interlocked.Increment(ref failures);
        }).ConfigureAwait(false);

        if (failures > 0)
        {
            TryDelete(output);
            return PdfArchiveResult.NotApplied("one or more parallel PDF/A chunks failed");
        }

        try
        {
            var ordered = chunks.OrderBy(c => c.Index).ToList();
            using (var merged = new PdfDocument(new PdfWriter(output, new WriterProperties()
                .SetPdfVersion(PdfVersion.PDF_1_7)
                .SetFullCompressionMode(true))))
            {
                var merger = new PdfMerger(merged);
                foreach (var c in ordered)
                {
                    using var chunkDoc = new PdfDocument(new PdfReader(c.OutputPath));
                    merger.Merge(chunkDoc, 1, chunkDoc.GetNumberOfPages());
                }

                // Preserve PDF/A OutputIntent and XMP identification from the first chunk.
                using var first = new PdfDocument(new PdfReader(ordered[0].OutputPath));
                var xmp = first.GetXmpMetadata();
                if (xmp is not null)
                    merged.SetXmpMetadata(xmp);
                var intents = first.GetCatalog().GetPdfObject().GetAsArray(PdfName.OutputIntents);
                if (intents is not null)
                    merged.GetCatalog().Put(PdfName.OutputIntents, intents.CopyTo(merged));
            }
            return PdfArchiveResult.Done(PdfaEngine.Ghostscript);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Warn("pdfa: parallel chunk merge failed: " + ex.Message);
            TryDelete(output);
            return PdfArchiveResult.NotApplied("the PDF/A merge failed");
        }
    }

    public Task<PdfArchiveResult> ConvertPostScriptToPdfAsync(string inputPs, string outputPdf, CancellationToken ct)
        => ConvertPostScriptToPdfAsync(inputPs, outputPdf, Profiles.PdfColorModel.Rgb, ct);

    public async Task<PdfArchiveResult> ConvertPostScriptToPdfAsync(
        string inputPs,
        string outputPdf,
        Profiles.PdfColorModel colorModel,
        CancellationToken ct)
    {
        var guard = ValidatePreconditions();
        if (guard is not null) return guard;

        var job = Path.Combine(workDir, "gs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        try
        {
            var threads = Math.Clamp(Environment.ProcessorCount, 2, 8).ToString(CultureInfo.InvariantCulture);
            var args = new[]
            {
                "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER",
                "-sDEVICE=pdfwrite",
                $"-sColorConversionStrategy={StrategyFor(colorModel)}",
                $"-dNumRenderingThreads={threads}", "-dBufferSpace=67108864",
                "-dDetectDuplicateImages=true", "-dCompressFonts=true",
                $"-sOutputFile={outputPdf}", inputPs,
            };
            return await RunGhostscriptAsync(job, outputPdf, args, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(job, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public async Task<PdfArchiveResult> ConvertColorAsync(string input, string output, Profiles.PdfColorModel colorModel, CancellationToken ct)
    {
        if (colorModel == Profiles.PdfColorModel.Rgb)
            return PdfArchiveResult.NotApplied("RGB needs no conversion");
        var guard = ValidatePreconditions();
        if (guard is not null) return guard;

        var job = Path.Combine(workDir, "gs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        try
        {
            var threads = Math.Clamp(Environment.ProcessorCount, 2, 8).ToString(CultureInfo.InvariantCulture);
            var args = new[]
            {
                "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER",
                "-sDEVICE=pdfwrite",
                $"-dNumRenderingThreads={threads}", "-dBufferSpace=67108864",
                "-dDetectDuplicateImages=true", "-dCompressFonts=true",
                $"-sColorConversionStrategy={StrategyFor(colorModel)}",
                $"-sOutputFile={output}", input,
            };
            return await RunGhostscriptAsync(job, output, args, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(job, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// Normalizes all pages to ISO A4 (210 x 297 mm, 595.28 x 841.89 pt) using -dPDFFitPage.
    /// Skips Ghostscript when every page is already within 2 pt of ISO A4 (portrait or landscape).
    /// </summary>
    public async Task<PdfArchiveResult> NormalizeToA4Async(string input, string output, CancellationToken ct)
    {
        if (IsAlreadyIsoA4(input))
            return PdfArchiveResult.NotApplied("Already ISO A4");

        var guard = ValidatePreconditions();
        if (guard is not null) return guard;

        var job = Path.Combine(workDir, "gs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(job);
        try
        {
            var threads = Math.Clamp(Environment.ProcessorCount, 2, 8).ToString(CultureInfo.InvariantCulture);
            var args = new[]
            {
                "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER",
                "-sDEVICE=pdfwrite",
                "-dCompatibilityLevel=1.7",
                "-sPAPERSIZE=a4",
                "-dFIXEDMEDIA",
                "-dPDFFitPage",
                $"-dNumRenderingThreads={threads}", "-dBufferSpace=67108864",
                "-dDetectDuplicateImages=true", "-dCompressFonts=true",
                $"-sOutputFile={output}", input,
            };
            return await RunGhostscriptAsync(job, output, args, ct).ConfigureAwait(false);
        }
        finally
        {
            try { Directory.Delete(job, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsAlreadyIsoA4(string pdfPath)
    {
        const float a4W = 595.28f;
        const float a4H = 841.89f;
        const float tolerancePt = 2.0f;

        try
        {
            using var reader = new iText.Kernel.Pdf.PdfReader(pdfPath);
            using var doc = new iText.Kernel.Pdf.PdfDocument(reader);
            int pages = doc.GetNumberOfPages();
            if (pages == 0) return true;

            for (int i = 1; i <= pages; i++)
            {
                var box = doc.GetPage(i).GetPageSizeWithRotation();
                float w = box.GetWidth();
                float h = box.GetHeight();
                bool portraitA4 = Math.Abs(w - a4W) <= tolerancePt && Math.Abs(h - a4H) <= tolerancePt;
                bool landscapeA4 = Math.Abs(w - a4H) <= tolerancePt && Math.Abs(h - a4W) <= tolerancePt;
                if (!portraitA4 && !landscapeA4)
                    return false;
            }
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private PdfArchiveResult? ValidatePreconditions()
    {
        if (!IsAvailable) return PdfArchiveResult.NotApplied("the PDF/A converter is not available");
        if (!IsTrustedBinaryLocation()) return PdfArchiveResult.NotApplied("the PDF/A converter path is untrusted");
        if (requireSignedBinary && (!VerifyAuthenticode(Exe) || (File.Exists(Dll) && !VerifyAuthenticode(Dll))))
            return PdfArchiveResult.NotApplied("the PDF/A converter signature is not trusted");
        return null;
    }

    private static string StrategyFor(Profiles.PdfColorModel colorModel) => colorModel switch
    {
        Profiles.PdfColorModel.Cmyk => "CMYK",
        Profiles.PdfColorModel.Gray => "Gray",
        _ => "RGB",
    };

    private async Task<PdfArchiveResult> RunGhostscriptAsync(string job, string output, string[] args, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo(Exe)
            {
                WorkingDirectory = job,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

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
    }

    /// <summary>The shipped template with its ICC path pointed at our profile (PostScript string, forward slashes).</summary>
    private static string BuildDefinition(string template, string iccPath)
    {
        var path = iccPath.Replace('\\', '/').Replace("(", "\\(").Replace(")", "\\)");
        return IccPath().Replace(template, "/ICCProfile (" + path.Replace("$", "$$") + ")", 1);
    }

    [GeneratedRegex(@"/ICCProfile\s*\([^)]*\)")]
    private static partial Regex IccPath();

    private static string Truncate(string s) => s.Length <= 400 ? s.Trim() : s[..400].Trim();

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>
    /// When running packaged (MSIX), ensures Ghostscript resides strictly inside the immutable package install folder.
    /// </summary>
    internal bool IsTrustedBinaryLocation()
    {
        try
        {
            var installed = Path.GetFullPath(Windows.ApplicationModel.Package.Current.InstalledPath)
                .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var exeFull = Path.GetFullPath(Exe);
            return exeFull.StartsWith(installed, StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException)
        {
            return true; // unpackaged test/CLI run
        }
    }

    public static bool VerifyAuthenticode(string filePath)
    {
        if (!File.Exists(filePath)) return false;
        var fi = new FileInfo(filePath);
        var key = (Path.GetFullPath(filePath), fi.Length, fi.LastWriteTimeUtc);
        if (SignatureCache.TryGetValue(key, out var cached)) return cached;

        var fileInfo = new WinTrustFileInfo(filePath);
        var data = new WinTrustData();
        var actionGuid = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
        var pData = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustData>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            data.pFile = pFile;
            Marshal.StructureToPtr(data, pData, false);
            int hr = WinVerifyTrust(nint.Zero, ref actionGuid, pData);
            var ok = hr == 0;
            SignatureCache[key] = ok;
            return ok;
        }
        finally
        {
            Marshal.FreeHGlobal(pData);
            Marshal.FreeHGlobal(pFile);
        }
    }

    [DllImport("wintrust.dll", ExactSpelling = true, SetLastError = false)]
    private static extern int WinVerifyTrust(nint hwnd, ref Guid pgActionID, nint pWVTData);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustFileInfo(string path)
    {
        public uint cbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>();
        [MarshalAs(UnmanagedType.LPWStr)]
        public string pcwszFilePath = path;
        public nint hFile = nint.Zero;
        public nint pgKnownSubject = nint.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WinTrustData()
    {
        public uint cbStruct = (uint)Marshal.SizeOf<WinTrustData>();
        public nint pPolicyCallbackData = nint.Zero;
        public nint pSIPClientData = nint.Zero;
        public uint dwUIChoice = 2; // WTD_UI_NONE
        public uint fdwRevocationChecks = 0; // WTD_REVOKE_NONE
        public uint dwUnionChoice = 1; // WTD_CHOICE_FILE
        public nint pFile = nint.Zero;
        public uint dwStateAction = 0; // WTD_STATEACTION_IGNORE
        public nint hWVTStateData = nint.Zero;
        public nint pwszURLReference = nint.Zero;
        public uint dwProvFlags = 0;
        public uint dwUIContext = 0;
        public nint pSignatureSettings = nint.Zero;
    }
}
