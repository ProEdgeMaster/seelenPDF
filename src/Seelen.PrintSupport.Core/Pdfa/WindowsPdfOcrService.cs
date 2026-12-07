using System.Collections.Concurrent;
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

namespace Seelen.PrintSupport.Core.Pdfa;

/// <summary>
/// Adds an invisible searchable text layer to image-only PDF pages using Windows.Media.Ocr + Windows.Data.Pdf + iText.
/// Pages that already contain vector text are left untouched. Runs page rendering &amp; OCR in parallel.
/// </summary>
public sealed class WindowsPdfOcrService
{
    private sealed record PageWorkItem(int PageNumber, float Width, float Height);
    private sealed record OcrWordBox(string Text, float X, float Y, float FontSize);

    public async Task<bool> ApplyOcrAsync(
        string inputPath,
        string outputPath,
        string? preferredLanguage,
        bool skipPagesWithText,
        CancellationToken ct)
    {
        var engine = CreateEngine(preferredLanguage);
        if (engine is null)
        {
            FileLog.Write("ocr: no Windows.Media.Ocr recognizer language available");
            return false;
        }

        try
        {
            await using var inStream = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous);
            var winPdf = await WinPdfDocument.LoadFromStreamAsync(inStream.AsRandomAccessStream()).AsTask(ct).ConfigureAwait(false);

            // 1. Identify pages needing OCR (skipping pages that already have text before rendering any bitmap).
            var workItems = new List<PageWorkItem>();
            using (var probeDoc = new iText.Kernel.Pdf.PdfDocument(new PdfReader(inputPath)))
            {
                int count = Math.Min(probeDoc.GetNumberOfPages(), (int)winPdf.PageCount);
                for (int i = 1; i <= count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var page = probeDoc.GetPage(i);
                    if (skipPagesWithText && !string.IsNullOrWhiteSpace(PdfTextExtractor.GetTextFromPage(page)))
                        continue;
                    var size = page.GetPageSize();
                    workItems.Add(new PageWorkItem(i, size.GetWidth(), size.GetHeight()));
                }
            }

            if (workItems.Count == 0)
                return false;

            // 2. Render & recognize pages in parallel (bounded to 2..3 workers to keep native bitmap memory low).
            var results = new ConcurrentDictionary<int, List<OcrWordBox>>();
            var options = new ParallelOptions
            {
                MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 2, 3),
                CancellationToken = ct,
            };

            await Parallel.ForEachAsync(workItems, options, async (item, token) =>
            {
                using var winPage = winPdf.GetPage((uint)(item.PageNumber - 1));
                uint maxDim = OcrEngine.MaxImageDimension;
                double targetScale = 200.0 / 72.0;
                uint destW = (uint)Math.Clamp(item.Width * targetScale, 1, maxDim);
                uint destH = (uint)Math.Clamp(item.Height * targetScale, 1, maxDim);

                SoftwareBitmap bitmap;
                using (var imgStream = new InMemoryRandomAccessStream())
                {
                    await winPage.RenderToStreamAsync(imgStream, new PdfPageRenderOptions
                    {
                        DestinationWidth = destW,
                        DestinationHeight = destH,
                    }).AsTask(token).ConfigureAwait(false);
                    imgStream.Seek(0);

                    var decoder = await BitmapDecoder.CreateAsync(imgStream).AsTask(token).ConfigureAwait(false);
                    bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied)
                        .AsTask(token).ConfigureAwait(false);
                }

                using (bitmap)
                {
                    var ocr = await engine.RecognizeAsync(bitmap).AsTask(token).ConfigureAwait(false);
                    if (ocr.Lines.Count == 0) return;

                    double scaleX = item.Width / bitmap.PixelWidth;
                    double scaleY = item.Height / bitmap.PixelHeight;
                    var boxes = new List<OcrWordBox>();

                    foreach (var line in ocr.Lines)
                    {
                        foreach (var word in line.Words)
                        {
                            if (string.IsNullOrWhiteSpace(word.Text)) continue;
                            var r = word.BoundingRect;
                            float pdfX = (float)(r.X * scaleX);
                            float pdfY = (float)(item.Height - (r.Y + r.Height) * scaleY);
                            float fontSize = Math.Max(4f, (float)(r.Height * scaleY * 0.85));
                            boxes.Add(new OcrWordBox(word.Text, pdfX, pdfY, fontSize));
                        }
                    }

                    if (boxes.Count > 0)
                        results[item.PageNumber] = boxes;
                }
            }).ConfigureAwait(false);

            if (results.IsEmpty)
                return false;

            // 3. Stamp invisible text layer in page order in one compressed pass.
            using (var doc = new iText.Kernel.Pdf.PdfDocument(
                new PdfReader(inputPath),
                new PdfWriter(outputPath, new WriterProperties().SetFullCompressionMode(true))))
            {
                var font = PdfFontFactory.CreateFont(StandardFonts.HELVETICA);
                foreach (var item in workItems)
                {
                    if (!results.TryGetValue(item.PageNumber, out var boxes)) continue;
                    var canvas = new PdfCanvas(doc.GetPage(item.PageNumber));
                    canvas.BeginText();
                    canvas.SetTextRenderingMode(PdfCanvasConstants.TextRenderingMode.INVISIBLE);
                    foreach (var box in boxes)
                    {
                        canvas.SetFontAndSize(font, box.FontSize);
                        canvas.SetTextMatrix(1, 0, 0, 1, box.X, box.Y);
                        canvas.ShowText(box.Text);
                    }
                    canvas.EndText();
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Write("ocr: failed " + ex.GetType().Name + ": " + ex.Message);
            try { File.Delete(outputPath); } catch (IOException) { }
            return false;
        }
    }

    private static OcrEngine? CreateEngine(string? preferredLanguage)
    {
        if (!string.IsNullOrWhiteSpace(preferredLanguage))
        {
            try
            {
                var lang = new Language(preferredLanguage.Trim());
                if (OcrEngine.IsLanguageSupported(lang))
                    return OcrEngine.TryCreateFromLanguage(lang);
            }
            catch (Exception) { }
        }
        return OcrEngine.TryCreateFromUserProfileLanguages();
    }
}
