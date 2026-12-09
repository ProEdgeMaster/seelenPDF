using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using iText.IO.Font;
using iText.IO.Font.Constants;
using iText.Kernel.Font;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas;
using iText.Kernel.Pdf.Canvas.Parser;
using Seelen.PrintSupport.Core.Diagnostics;
using Windows.Data.Pdf;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using Windows.Storage.Streams;
using WinPdfDocument = Windows.Data.Pdf.PdfDocument;
using WinBuffer = Windows.Storage.Streams.Buffer;

namespace Seelen.PrintSupport.Core.Pdfa;

public sealed record OcrRunResult(
    bool Applied,
    int TotalPages,
    int SkippedTextPages,
    int BlankPagesSkipped,
    int OcrPagesProcessed,
    int WordsRecognized,
    string? EffectiveLanguage,
    string? LanguageFallbackWarning,
    long ElapsedMs);

/// <summary>
/// Adds an invisible searchable text layer to image-only PDF pages using Windows.Media.Ocr + Windows.Data.Pdf + iText.
/// Pages that already contain vector text or are blank are skipped. Runs page rendering &amp; OCR in parallel
/// bounded by a global semaphore to prevent memory oversubscription across concurrent print/hotfolder jobs.
/// </summary>
public sealed class WindowsPdfOcrService
{
    private static readonly SemaphoreSlim GlobalPageSemaphore = new(Math.Clamp(Environment.ProcessorCount, 2, 6));
    private const int BatchSize = 24;

    private sealed record PageWorkItem(
        int PageNumber,
        float VisWidth,
        float VisHeight,
        float CropLeft,
        float CropBottom,
        int Rotation);

    private sealed record OcrWordBox(
        string Text,
        float X,
        float Y,
        float BoxWidth,
        float FontSize,
        int Rotation);

    public async Task<bool> ApplyOcrAsync(
        string inputPath,
        string outputPath,
        string? preferredLanguage,
        bool skipPagesWithText,
        CancellationToken ct)
    {
        var res = await ApplyOcrDetailedAsync(
            inputPath, outputPath, preferredLanguage, skipPagesWithText, accurateTextAlignment: true, ct).ConfigureAwait(false);
        return res.Applied;
    }

    public async Task<bool> ApplyOcrAsync(
        string inputPath,
        string outputPath,
        string? preferredLanguage,
        bool skipPagesWithText,
        bool accurateTextAlignment,
        CancellationToken ct)
    {
        var res = await ApplyOcrDetailedAsync(
            inputPath, outputPath, preferredLanguage, skipPagesWithText, accurateTextAlignment, ct).ConfigureAwait(false);
        return res.Applied;
    }

    public async Task<OcrRunResult> ApplyOcrDetailedAsync(
        string inputPath,
        string outputPath,
        string? preferredLanguage,
        bool skipPagesWithText,
        bool accurateTextAlignment,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (engine, fallbackWarning) = CreateEngine(preferredLanguage);
        if (engine is null)
        {
            FileLog.Write("ocr: no Windows.Media.Ocr recognizer language available");
            return new OcrRunResult(false, 0, 0, 0, 0, 0, null, fallbackWarning, sw.ElapsedMilliseconds);
        }

        string effectiveLang = engine.RecognizerLanguage?.LanguageTag ?? preferredLanguage ?? "user-default";
        if (fallbackWarning is not null)
            FileLog.Write($"ocr: {fallbackWarning} (using '{effectiveLang}')");

        int totalPages = 0;
        int skippedTextPages = 0;
        int blankPagesSkipped = 0;
        int totalWords = 0;

        try
        {
            await using var inStream = new FileStream(
                inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            var winPdf = await WinPdfDocument.LoadFromStreamAsync(inStream.AsRandomAccessStream()).AsTask(ct).ConfigureAwait(false);

            // 1. Identify pages needing OCR (skipping pages that already have vector text before rendering any bitmap).
            var workItems = new List<PageWorkItem>();
            using (var probeDoc = new iText.Kernel.Pdf.PdfDocument(new PdfReader(inputPath)))
            {
                totalPages = Math.Min(probeDoc.GetNumberOfPages(), (int)winPdf.PageCount);
                for (int i = 1; i <= totalPages; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = probeDoc.GetPage(i);
                    if (skipPagesWithText && !string.IsNullOrWhiteSpace(PdfTextExtractor.GetTextFromPage(page)))
                    {
                        skippedTextPages++;
                        continue;
                    }

                    if (accurateTextAlignment)
                    {
                        var visSize = page.GetPageSizeWithRotation();
                        var crop = page.GetCropBox();
                        workItems.Add(new PageWorkItem(
                            i,
                            visSize.GetWidth(),
                            visSize.GetHeight(),
                            crop.GetLeft(),
                            crop.GetBottom(),
                            ((page.GetRotation() % 360) + 360) % 360));
                    }
                    else
                    {
                        var size = page.GetPageSize();
                        workItems.Add(new PageWorkItem(i, size.GetWidth(), size.GetHeight(), 0f, 0f, 0));
                    }
                }
            }

            if (workItems.Count == 0)
            {
                sw.Stop();
                FileLog.Write($"ocr: skipped all {totalPages} pages (already contain text) in {sw.ElapsedMilliseconds}ms");
                return new OcrRunResult(false, totalPages, skippedTextPages, 0, 0, 0, effectiveLang, fallbackWarning, sw.ElapsedMilliseconds);
            }

            // 2. Render (uncompressed BMP to avoid PNG round-trip) & recognize pages in bounded batches.
            // Windows.Media.Ocr.OcrEngine rejects concurrent RecognizeAsync calls on the same instance
            // ("Another RecognizeAsync operation is already running!"), so rendering/blank-check run in parallel
            // while RecognizeAsync is serialized per engine.
            using var recognizeGate = new SemaphoreSlim(1, 1);
            var results = new ConcurrentDictionary<int, List<OcrWordBox>>();
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 3),
                CancellationToken = ct,
            };

            for (int offset = 0; offset < workItems.Count; offset += BatchSize)
            {
                var batch = workItems.Skip(offset).Take(BatchSize);
                await Parallel.ForEachAsync(batch, options, async (item, token) =>
                {
                    await GlobalPageSemaphore.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        using var winPage = winPdf.GetPage((uint)(item.PageNumber - 1));
                        uint maxDim = OcrEngine.MaxImageDimension;

                        uint destW;
                        uint destH;
                        if (accurateTextAlignment)
                        {
                            // Adaptive DPI: 300 DPI for standard pages (<= 14in), 200 DPI for large format, proportional scale.
                            double targetScale = Math.Max(item.VisWidth, item.VisHeight) <= 14.0 * 72.0
                                ? 300.0 / 72.0
                                : 200.0 / 72.0;
                            double scale = Math.Min(targetScale, Math.Min((double)maxDim / item.VisWidth, (double)maxDim / item.VisHeight));
                            destW = Math.Max(1u, (uint)Math.Round(item.VisWidth * scale));
                            destH = Math.Max(1u, (uint)Math.Round(item.VisHeight * scale));
                        }
                        else
                        {
                            double targetScale = 200.0 / 72.0;
                            destW = (uint)Math.Clamp(item.VisWidth * targetScale, 1, maxDim);
                            destH = (uint)Math.Clamp(item.VisHeight * targetScale, 1, maxDim);
                        }

                        SoftwareBitmap bitmap;
                        using (var imgStream = new InMemoryRandomAccessStream())
                        {
                            await winPage.RenderToStreamAsync(imgStream, new PdfPageRenderOptions
                            {
                                DestinationWidth = destW,
                                DestinationHeight = destH,
                                BitmapEncoderId = BitmapEncoder.BmpEncoderId,
                            }).AsTask(token).ConfigureAwait(false);
                            imgStream.Seek(0);

                            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.BmpDecoderId, imgStream).AsTask(token).ConfigureAwait(false);
                            bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                                .AsTask(token).ConfigureAwait(false);
                        }

                        using (bitmap)
                        {
                            if (IsMostlyBlank(bitmap))
                            {
                                Interlocked.Increment(ref blankPagesSkipped);
                                return;
                            }

                            OcrResult ocr;
                            await recognizeGate.WaitAsync(token).ConfigureAwait(false);
                            try
                            {
                                ocr = await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
                            }
                            finally
                            {
                                recognizeGate.Release();
                            }
                            if (ocr.Lines.Count == 0) return;

                            double scaleX = item.VisWidth / bitmap.PixelWidth;
                            double scaleY = item.VisHeight / bitmap.PixelHeight;
                            var boxes = new List<OcrWordBox>();

                            foreach (var line in ocr.Lines)
                            {
                                foreach (var word in line.Words)
                                {
                                    if (string.IsNullOrWhiteSpace(word.Text)) continue;
                                    var r = word.BoundingRect;
                                    float vx = (float)(r.X * scaleX);
                                    float vy = (float)(item.VisHeight - (r.Y + r.Height) * scaleY);
                                    float boxWidth = (float)(r.Width * scaleX);
                                    float fontSize = Math.Max(4f, (float)(r.Height * scaleY * 0.85));

                                    var (ux, uy) = MapVisualToUserSpace(vx, vy, item);
                                    boxes.Add(new OcrWordBox(word.Text, ux, uy, boxWidth, fontSize, item.Rotation));
                                }
                            }

                            if (boxes.Count > 0)
                            {
                                Interlocked.Add(ref totalWords, boxes.Count);
                                results[item.PageNumber] = boxes;
                            }
                        }
                    }
                    finally
                    {
                        GlobalPageSemaphore.Release();
                    }
                }).ConfigureAwait(false);
            }

            if (results.IsEmpty)
            {
                sw.Stop();
                FileLog.Write($"ocr: completed pages={totalPages} skippedText={skippedTextPages} blank={blankPagesSkipped} words=0 lang={effectiveLang} ms={sw.ElapsedMilliseconds}");
                return new OcrRunResult(false, totalPages, skippedTextPages, blankPagesSkipped, 0, 0, effectiveLang, fallbackWarning, sw.ElapsedMilliseconds);
            }

            // 3. Stamp invisible text layer in page order using an embedded Unicode font and exact word width scaling.
            using (var doc = new iText.Kernel.Pdf.PdfDocument(
                new PdfReader(inputPath),
                new PdfWriter(outputPath, new WriterProperties().SetFullCompressionMode(true))))
            {
                var font = CreateUnicodeOcrFont();
                foreach (var item in workItems)
                {
                    if (!results.TryGetValue(item.PageNumber, out var boxes)) continue;
                    var canvas = new PdfCanvas(doc.GetPage(item.PageNumber));
                    canvas.BeginText();
                    canvas.SetTextRenderingMode(PdfCanvasConstants.TextRenderingMode.INVISIBLE);

                    foreach (var box in boxes)
                    {
                        canvas.SetFontAndSize(font, box.FontSize);
                        if (accurateTextAlignment && box.BoxWidth > 0.5f)
                        {
                            float naturalWidth = font.GetWidth(box.Text, box.FontSize);
                            float hScale = naturalWidth > 0.5f
                                ? Math.Clamp((box.BoxWidth / naturalWidth) * 100f, 30f, 300f)
                                : 100f;
                            canvas.SetHorizontalScaling(hScale);
                        }

                        switch (box.Rotation)
                        {
                            case 90:
                                canvas.SetTextMatrix(0, 1, -1, 0, box.X, box.Y);
                                break;
                            case 180:
                                canvas.SetTextMatrix(-1, 0, 0, -1, box.X, box.Y);
                                break;
                            case 270:
                                canvas.SetTextMatrix(0, -1, 1, 0, box.X, box.Y);
                                break;
                            default:
                                canvas.SetTextMatrix(1, 0, 0, 1, box.X, box.Y);
                                break;
                        }

                        canvas.ShowText(box.Text);
                    }

                    canvas.SetHorizontalScaling(100f);
                    canvas.EndText();
                }
            }

            sw.Stop();
            FileLog.Write($"ocr: completed pages={totalPages} ocrPages={results.Count} skippedText={skippedTextPages} blank={blankPagesSkipped} words={totalWords} lang={effectiveLang} accurate={accurateTextAlignment} ms={sw.ElapsedMilliseconds}");
            return new OcrRunResult(true, totalPages, skippedTextPages, blankPagesSkipped, results.Count, totalWords, effectiveLang, fallbackWarning, sw.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();
            FileLog.Write("ocr: failed " + ex.GetType().Name + ": " + ex.Message);
            try { File.Delete(outputPath); } catch (IOException) { }
            return new OcrRunResult(false, totalPages, skippedTextPages, blankPagesSkipped, 0, 0, effectiveLang, fallbackWarning, sw.ElapsedMilliseconds);
        }
    }

    private static (float Ux, float Uy) MapVisualToUserSpace(float vx, float vy, PageWorkItem item) => item.Rotation switch
    {
        90 => (item.CropLeft + (item.VisHeight - vy), item.CropBottom + vx),
        180 => (item.CropLeft + (item.VisWidth - vx), item.CropBottom + (item.VisHeight - vy)),
        270 => (item.CropLeft + vy, item.CropBottom + (item.VisWidth - vx)),
        _ => (item.CropLeft + vx, item.CropBottom + vy),
    };

    private static bool IsMostlyBlank(SoftwareBitmap bitmap)
    {
        int byteLen = bitmap.PixelWidth * bitmap.PixelHeight * 4;
        if (byteLen <= 0) return true;

        var winBuf = new WinBuffer((uint)byteLen);
        bitmap.CopyToBuffer(winBuf);

        var rented = ArrayPool<byte>.Shared.Rent(byteLen);
        try
        {
            using var s = winBuf.AsStream();
            int read = 0;
            while (read < byteLen)
            {
                int n = s.Read(rented, read, byteLen - read);
                if (n == 0) break;
                read += n;
            }

            int nonWhiteSamples = 0;
            // Sample every 48th pixel (192 bytes) to detect blank/uniform pages in <1ms.
            const int stepBytes = 192;
            for (int i = 0; i + 2 < read; i += stepBytes)
            {
                if (rented[i] < 240 || rented[i + 1] < 240 || rented[i + 2] < 240)
                {
                    if (++nonWhiteSamples >= 12)
                        return false;
                }
            }
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static PdfFont CreateUnicodeOcrFont()
    {
        try
        {
            var fontsDir = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrEmpty(fontsDir))
            {
                foreach (var candidate in new[] { "arial.ttf", "segoeui.ttf", "calibri.ttf" })
                {
                    var path = Path.Combine(fontsDir, candidate);
                    if (File.Exists(path))
                        return PdfFontFactory.CreateFont(path, PdfEncodings.IDENTITY_H, PdfFontFactory.EmbeddingStrategy.PREFER_EMBEDDED);
                }
            }
        }
        catch (Exception ex)
        {
            FileLog.Write("ocr: unicode font fallback to Helvetica (" + ex.Message + ")");
        }

        return PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
    }

    private static (OcrEngine? Engine, string? Warning) CreateEngine(string? preferredLanguage)
    {
        string? warning = null;
        if (!string.IsNullOrWhiteSpace(preferredLanguage))
        {
            var trimmed = preferredLanguage.Trim();
            try
            {
                var lang = new Language(trimmed);
                if (OcrEngine.IsLanguageSupported(lang))
                    return (OcrEngine.TryCreateFromLanguage(lang), null);
                warning = $"OCR language '{trimmed}' is not installed on Windows";
            }
            catch (Exception)
            {
                warning = $"OCR language '{trimmed}' is invalid";
            }
        }

        return (OcrEngine.TryCreateFromUserProfileLanguages(), warning);
    }
}
