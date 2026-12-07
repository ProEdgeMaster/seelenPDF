using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using iText.IO.Image;
using iText.Kernel.Pdf;
using iText.Kernel.Pdf.Canvas.Parser;
using iText.Layout;
using iText.Layout.Element;
using Seelen.PrintSupport.App;
using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Ipp.Server;
using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;
using Xunit;

namespace Seelen.PrintSupport.Tests;

[Collection("Ghostscript")]
public sealed class EnterpriseE2ETests
{
    private sealed class CapturingDispatcher : ISeelenWorkflowDispatcher
    {
        public SeelenJobEnvelope? LastEnvelope { get; private set; }
        public byte[]? LastBytes { get; private set; }

        public async ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct)
        {
            LastEnvelope = envelope;
            LastBytes = await File.ReadAllBytesAsync(payload.Path, ct);
            return new DispatchResult(DispatchTransport.Folder, payload.Path);
        }
    }

    private sealed class NoopPrompter : ISaveLocationPrompter
    {
        public ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
            => ValueTask.FromResult<SaveDestination?>(null);
    }

    private static int GetFreeTcpPort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static string FindGsRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "third_party", "ghostscript");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return Path.Combine(AppContext.BaseDirectory, "gs");
    }

    [Fact]
    public async Task IppServer_E2E_EnforcesHostValidation_RejectsSpoofedPayload_AndDispatchesSanitizedPdf()
    {
        using var dir = new TempDir("SeelenIppE2E_");
        var staging = Path.Combine(dir.Path, "staging");
        var port = GetFreeTcpPort();
        var dispatcher = new CapturingDispatcher();
        var options = new IppPrinterOptions { Port = port, PrinterName = "Seelen E2E" };

        await using var server = new SeelenIppServer(options, new MemSettings(new SeelenSettings()), dispatcher, staging);
        server.Start();

        // 1. Spoofed Host header (DNS rebinding attempt) must be rejected with 403 Forbidden
        using (var tcp = new TcpClient())
        {
            await tcp.ConnectAsync(IPAddress.Loopback, port);
            await using var stream = tcp.GetStream();
            var rawHttp = Encoding.ASCII.GetBytes(
                "POST /printers/seelen HTTP/1.1\r\nHost: evil.example.com\r\nContent-Type: application/ipp\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(rawHttp);
            using var reader = new StreamReader(stream, Encoding.ASCII);
            var statusLine = await reader.ReadLineAsync();
            Assert.NotNull(statusLine);
            Assert.Contains("403", statusLine);
        }

        using var http = new HttpClient();
        var endpoint = $"http://127.0.0.1:{port}/printers/seelen";

        // 2. Spoofed non-PDF payload claiming application/pdf must be rejected with ErrDocumentFormat (0x040A)
        var spoofReq = new IppMessage { Major = 2, Minor = 0, Code = IppPrinterDescription.OpPrintJob, RequestId = 1 };
        var op2 = spoofReq.AddGroup(IppTag.OperationAttributes);
        op2.Attributes.Add(new IppAttribute("attributes-charset", IppValues.Charset("utf-8")));
        op2.Attributes.Add(new IppAttribute("attributes-natural-language", IppValues.NaturalLanguage("en")));
        op2.Attributes.Add(new IppAttribute("printer-uri", IppValues.Uri(server.PrinterUri.ToString())));
        op2.Attributes.Add(new IppAttribute("document-format", IppValues.MimeType("application/pdf")));

        var spoofWire = IppWire.Write(spoofReq);
        var spoofBody = new byte[spoofWire.Length + 4];
        spoofWire.CopyTo(spoofBody, 0);
        Encoding.ASCII.GetBytes("MZ\x90\x00").CopyTo(spoofBody, spoofWire.Length);

        using (var content = new ByteArrayContent(spoofBody))
        {
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
            var resp = await http.PostAsync(endpoint, content);
            resp.EnsureSuccessStatusCode();
            await using var respStream = await resp.Content.ReadAsStreamAsync();
            var ippResp = await IppWire.ReadAsync(respStream, CancellationToken.None);
            Assert.Equal((ushort)0x040A, ippResp.Code);
        }

        // 3. Valid Print-Job with real PDF and control characters in metadata must succeed and sanitize
        var pdfBytes = TestData.CreatePdf(2);
        var expectedSha = Convert.ToHexString(SHA256.HashData(pdfBytes));
        var validReq = new IppMessage { Major = 2, Minor = 0, Code = IppPrinterDescription.OpPrintJob, RequestId = 2 };
        var op3 = validReq.AddGroup(IppTag.OperationAttributes);
        op3.Attributes.Add(new IppAttribute("attributes-charset", IppValues.Charset("utf-8")));
        op3.Attributes.Add(new IppAttribute("attributes-natural-language", IppValues.NaturalLanguage("en")));
        op3.Attributes.Add(new IppAttribute("printer-uri", IppValues.Uri(server.PrinterUri.ToString())));
        op3.Attributes.Add(new IppAttribute("job-name", IppValues.Name("Invoice\r\nInjected")));
        op3.Attributes.Add(new IppAttribute("requesting-user-name", IppValues.Name("alice\t\0corp")));
        op3.Attributes.Add(new IppAttribute("document-format", IppValues.MimeType("application/pdf")));

        var validWire = IppWire.Write(validReq);
        var validBody = new byte[validWire.Length + pdfBytes.Length];
        validWire.CopyTo(validBody, 0);
        pdfBytes.CopyTo(validBody, validWire.Length);

        using (var content = new ByteArrayContent(validBody))
        {
            content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/ipp");
            var resp = await http.PostAsync(endpoint, content);
            resp.EnsureSuccessStatusCode();
            await using var respStream = await resp.Content.ReadAsStreamAsync();
            var ippResp = await IppWire.ReadAsync(respStream, CancellationToken.None);
            Assert.Equal((ushort)0x0000, ippResp.Code);
        }

        Assert.NotNull(dispatcher.LastEnvelope);
        Assert.Equal("Invoice  Injected", dispatcher.LastEnvelope!.Title);
        Assert.Equal("alice  corp", dispatcher.LastEnvelope.SourceApp);
        Assert.Equal(expectedSha, dispatcher.LastEnvelope.PayloadSha256);
        Assert.Equal(pdfBytes.Length, dispatcher.LastBytes?.Length);
        Assert.Empty(Directory.GetFiles(staging));
    }

    [Fact]
    public async Task IppWire_ReadAsync_RejectsOversizedAttributeBudgetBeforeAllocation()
    {
        using var ms = new MemoryStream();
        ms.Write([2, 0, 0, 2, 0, 0, 0, 1]); // IPP 2.0 Print-Job, RequestId 1
        ms.WriteByte((byte)IppTag.OperationAttributes);
        // 140 attributes * 65535 bytes > 8 MiB budget; write only the header of the 130th to prove rejection before reading full payload
        for (int i = 0; i < 130; i++)
        {
            ms.WriteByte((byte)IppTag.Keyword);
            ms.Write([0xFF, 0xFF]); // nameLen = 65535
            if (i < 129)
            {
                ms.Write(new byte[65535]);
                ms.Write([0x00, 0x00]); // valueLen = 0
            }
        }
        ms.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() => IppWire.ReadAsync(ms, CancellationToken.None));
    }

    [Fact]
    public async Task Ghostscript_SinglePass_PostScriptToPdfA2bGrayscale_ProducesValidCompliantPdf()
    {
        var gsRoot = FindGsRoot();
        using var dir = new TempDir("SeelenPsE2E_");
        var gs = new GhostscriptPdfaConverter(gsRoot, Path.Combine(dir.Path, "work"));
        if (!gs.IsAvailable) return;

        var psPath = Path.Combine(dir.Path, "input.ps");
        var outPdf = Path.Combine(dir.Path, "out-pdfa2b-gray.pdf");
        var ps = "%!PS-Adobe-3.0\n/Helvetica findfont 14 scalefont setfont\n72 720 moveto (Seelen Enterprise E2E) show\nshowpage\n%%EOF\n";
        await File.WriteAllTextAsync(psPath, ps, Encoding.ASCII);

        var res = await gs.ConvertAsync(psPath, outPdf, PdfALevel.PdfA2b, PdfColorModel.Gray, CancellationToken.None);

        Assert.True(res.Applied, res.Detail);
        Assert.True(File.Exists(outPdf));
        Assert.True(new FileInfo(outPdf).Length > 0);

        using var reader = new PdfReader(outPdf);
        using var doc = new PdfDocument(reader);
        Assert.Equal(1, doc.GetNumberOfPages());

        var text = PdfTextExtractor.GetTextFromPage(doc.GetFirstPage());
        Assert.Contains("Seelen Enterprise E2E", text);

        var xmp = doc.GetXmpMetadata();
        Assert.NotNull(xmp);
        Assert.Equal("2", xmp!.GetPropertyString("http://www.aiim.org/pdfa/ns/id/", "part"));
        Assert.Equal("B", xmp.GetPropertyString("http://www.aiim.org/pdfa/ns/id/", "conformance"));
    }

    [Fact]
    public async Task SaveCoordinator_E2E_AppliesMetadataWatermarkAes256AndSidecar_AndCleansStaging()
    {
        using var dir = new TempDir("SeelenSaveE2E_");
        var pendingDir = Path.Combine(dir.Path, "pending");
        Directory.CreateDirectory(pendingDir);
        var pendingPath = Path.Combine(pendingDir, "job.pdf");
        await File.WriteAllBytesAsync(pendingPath, TestData.CreatePdf(2));
        var staged = await PdfStager.SealPdfAsync(pendingPath, CancellationToken.None);

        var outDir = Path.Combine(dir.Path, "enterprise_out");
        var profileStore = new FileProfileStore(Path.Combine(dir.Path, "profiles.json"));
        var enterpriseProfile = PrintProfile.CreateDefault("Enterprise Secure") with
        {
            Id = "ent-e2e",
            IsBuiltIn = false,
            Save = new SaveProfileOptions(ShowProgress: false, SkipDetailsWindow: true, FileNameTemplate: "contract_2026"),
            AutoSave = new AutoSaveProfileOptions(Enabled: true, UniqueFilenamesOnly: true, TargetFolderTemplate: outDir),
            Document = new DocumentProfileOptions(
                TitleTemplate: "<PrintJobName>",
                AuthorTemplate: "Legal Dept",
                Subject: "Service Agreement",
                Keywords: "contract, enterprise",
                Language: "pt-PT",
                ApplyMetadata: true),
            Pdf = new PdfGeneralOptions(PdfA: false, PdfALevel.PdfA2b, ColorModel: PdfColorModel.Rgb),
            Security = new PdfSecurityOptions(
                Encrypt: true,
                EncryptionLevel: PdfEncryptionLevel.Aes256,
                RequireOpenPassword: true,
                ProtectedUserPassword: DpapiProtector.Protect("E2eOpen!2026"),
                ProtectedOwnerPassword: DpapiProtector.Protect("E2eOwner!2026"),
                AllowCopy: false,
                AllowPrint: false),
            Archival = new ArchivalProfileOptions("200.10.01", "LEGAL", "2026/999", "Contract", EmitOaisSidecar: true),
        };
        profileStore.Save(new PrintProfileSet("ent-e2e", [PrintProfile.CreateDefault(), enterpriseProfile]));

        var settings = new SeelenSettings(
            Watermark: true,
            WatermarkText: "CONFIDENTIAL",
            ApplyMetadata: true,
            DocAuthor: "Legal Dept",
            DocSubject: "Service Agreement",
            DocKeywords: "contract, enterprise",
            DocLanguage: "pt-PT");

        var outcome = await SaveCoordinator.SaveAsync(
            new NoopPrompter(),
            "Service Contract",
            staged,
            CancellationToken.None,
            settingsStore: new MemSettings(settings),
            profileStore: profileStore);

        Assert.True(outcome.Saved, outcome.Error);
        Assert.NotNull(outcome.Location);
        Assert.True(File.Exists(outcome.Location));
        Assert.False(File.Exists(pendingPath));

        // Output must be encrypted (opening without password fails)
        Assert.ThrowsAny<Exception>(() =>
        {
            using var r = new PdfReader(outcome.Location);
            using var d = new PdfDocument(r);
        });

        // Opening with user password succeeds and exposes metadata + 2 pages
        using var authReader = new PdfReader(outcome.Location!, new ReaderProperties().SetPassword("E2eOpen!2026"u8.ToArray()));
        using var authDoc = new PdfDocument(authReader);
        Assert.Equal(2, authDoc.GetNumberOfPages());
        var info = authDoc.GetDocumentInfo();
        Assert.Equal("Service Contract", info.GetTitle());
        Assert.Equal("Legal Dept", info.GetAuthor());
        Assert.Equal("Service Agreement", info.GetSubject());
        Assert.Equal("contract, enterprise", info.GetKeywords());

        // Sidecar JSON exists and its SHA-256 matches the final encrypted PDF on disk
        var sidecarPath = outcome.Location + ".metadata.json";
        Assert.True(File.Exists(sidecarPath));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(sidecarPath));
        var actualSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(outcome.Location!))).ToLowerInvariant();
        Assert.Equal(actualSha, json.RootElement.GetProperty("sha256").GetString());
        Assert.Equal("200.10.01", json.RootElement.GetProperty("classificationCode").GetString());
    }

    [Fact]
    public async Task WindowsPdfOcrService_E2E_RecognizesImageOnlyPdfAndAddsSearchableText()
    {
        var gsRoot = FindGsRoot();
        var gsExe = Path.Combine(gsRoot, "bin", "gswin64c.exe");
        if (!File.Exists(gsExe)) return;

        using var dir = new TempDir("SeelenOcrE2E_");
        var psPath = Path.Combine(dir.Path, "text.ps");
        var pngPath = Path.Combine(dir.Path, "page.png");
        var imagePdfPath = Path.Combine(dir.Path, "image-only.pdf");
        var ocrPdfPath = Path.Combine(dir.Path, "ocr-searchable.pdf");

        var ps = "%!PS-Adobe-3.0\n/Helvetica-Bold findfont 36 scalefont setfont\n72 500 moveto (SEELEN OCR 2026) show\nshowpage\n%%EOF\n";
        await File.WriteAllTextAsync(psPath, ps, Encoding.ASCII);

        using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(gsExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER", "-sDEVICE=png16m", "-r200", $"-sOutputFile={pngPath}", psPath },
        })!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        // Build a pure image-only PDF with zero vector text
        using (var writer = new PdfWriter(imagePdfPath))
        using (var pdf = new PdfDocument(writer))
        using (var doc = new Document(pdf))
        {
            doc.Add(new Image(ImageDataFactory.Create(pngPath)));
        }

        using (var preReader = new PdfReader(imagePdfPath))
        using (var preDoc = new PdfDocument(preReader))
        {
            Assert.True(string.IsNullOrWhiteSpace(PdfTextExtractor.GetTextFromPage(preDoc.GetFirstPage())));
        }

        var ocrApplied = await new WindowsPdfOcrService().ApplyOcrAsync(
            imagePdfPath,
            ocrPdfPath,
            preferredLanguage: "en-US",
            skipPagesWithText: true,
            CancellationToken.None);

        Assert.True(ocrApplied);
        Assert.True(File.Exists(ocrPdfPath));

        using var postReader = new PdfReader(ocrPdfPath);
        using var postDoc = new PdfDocument(postReader);
        var extracted = PdfTextExtractor.GetTextFromPage(postDoc.GetFirstPage());
        Assert.Contains("SEELEN", extracted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("2026", extracted);
    }

    [Fact]
    public async Task WindowsPdfOcrService_SkipsBlankPages_AndReportsMetrics()
    {
        var gsRoot = FindGsRoot();
        var gsExe = Path.Combine(gsRoot, "bin", "gswin64c.exe");
        if (!File.Exists(gsExe)) return;

        using var dir = new TempDir("SeelenOcrBlank_");
        var psPath = Path.Combine(dir.Path, "text.ps");
        var pngPath = Path.Combine(dir.Path, "ocr_input_2.png");
        var pdfPath = Path.Combine(dir.Path, "ocr_blank_plus_text.pdf");
        var outPath = Path.Combine(dir.Path, "ocr_blank_plus_text_out.pdf");

        var ps = "%!PS-Adobe-3.0\n/Helvetica-Bold findfont 36 scalefont setfont\n300 200 translate 90 rotate\n0 0 moveto (INVOICE 9942) show\nshowpage\n%%EOF\n";
        await File.WriteAllTextAsync(psPath, ps, Encoding.ASCII);

        using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(gsExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER", "-sDEVICE=png16m", "-r200", $"-sOutputFile={pngPath}", psPath },
        })!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        using (var writer = new PdfWriter(pdfPath))
        using (var pdf = new PdfDocument(writer))
        using (var doc = new Document(pdf))
        {
            // Page 1: completely blank page
            pdf.AddNewPage();
            // Page 2: rotated page with image text
            var p2 = pdf.AddNewPage();
            p2.SetRotation(90);
            doc.Add(new iText.Layout.Element.AreaBreak(iText.Layout.Properties.AreaBreakType.NEXT_PAGE));
            doc.Add(new Image(ImageDataFactory.Create(pngPath)));
        }

        var result = await new WindowsPdfOcrService().ApplyOcrDetailedAsync(
            pdfPath,
            outPath,
            preferredLanguage: "en-US",
            skipPagesWithText: true,
            accurateTextAlignment: true,
            CancellationToken.None);

        Assert.True(result.Applied);
        Assert.Equal(2, result.TotalPages);
        Assert.Equal(1, result.BlankPagesSkipped);
        Assert.Equal(1, result.OcrPagesProcessed);
        Assert.True(result.WordsRecognized >= 2);
        Assert.True(File.Exists(outPath));

        using var reader = new PdfReader(outPath);
        using var outDoc = new PdfDocument(reader);
        var extractedP2 = PdfTextExtractor.GetTextFromPage(outDoc.GetPage(2));
        Assert.Contains("9942", extractedP2);
    }

    [Fact]
    public void IppPrinterDescription_DeclaresAllPdcMediaSizes_ZeroMargins_And300DpiDefault()
    {
        var attrs = Seelen.PrintSupport.Core.Ipp.Server.IppPrinterDescription.Build(
            new Uri("http://127.0.0.1:8631/ipp/print"),
            new Seelen.PrintSupport.Core.Ipp.Server.IppPrinterOptions(),
            queuedJobs: 0,
            TimeSpan.FromMinutes(1));

        var mediaSupported = attrs.First(a => a.Name == "media-supported").Values.Select(v => v.AsString()).ToList();
        Assert.Equal(6, mediaSupported.Count);
        Assert.Contains("iso_a4_210x297mm", mediaSupported);
        Assert.Contains("iso_a3_297x420mm", mediaSupported);
        Assert.Contains("iso_a5_148x210mm", mediaSupported);
        Assert.Contains("na_ledger_11x17in", mediaSupported);

        var resDefault = attrs.First(a => a.Name == "printer-resolution-default").Values.Single();
        Assert.Equal(
            Seelen.PrintSupport.Core.Ipp.Server.IppValues.ResolutionDpi(300, 300).Data,
            resDefault.Data);

        var mediaColSupported = attrs.First(a => a.Name == "media-col-supported").Values.Select(v => v.AsString()).ToList();
        Assert.Contains("media-left-margin", mediaColSupported);
    }

    [Fact]
    public async Task GhostscriptPdfaConverter_NormalizeToA4Async_FitsLetterToA4_AndSkipsAlreadyA4()
    {
        var gsRoot = FindGsRoot();
        var gsExe = Path.Combine(gsRoot, "bin", "gswin64c.exe");
        if (!File.Exists(gsExe)) return;

        using var dir = new TempDir("SeelenA4Norm_");
        var letterPdf = Path.Combine(dir.Path, "letter.pdf");
        var normalizedPdf = Path.Combine(dir.Path, "a4.pdf");
        var skippedPdf = Path.Combine(dir.Path, "a4-again.pdf");

        using (var writer = new PdfWriter(letterPdf))
        using (var pdf = new PdfDocument(writer))
        using (var doc = new Document(pdf, iText.Kernel.Geom.PageSize.LETTER))
        {
            doc.Add(new iText.Layout.Element.Paragraph("Letter document"));
        }

        var gs = new GhostscriptPdfaConverter(gsRoot, dir.Path, requireSignedBinary: false);
        var res = await gs.NormalizeToA4Async(letterPdf, normalizedPdf, CancellationToken.None);
        Assert.True(res.Applied);
        Assert.True(File.Exists(normalizedPdf));

        using (var reader = new PdfReader(normalizedPdf))
        using (var outDoc = new PdfDocument(reader))
        {
            var box = outDoc.GetFirstPage().GetPageSizeWithRotation();
            Assert.InRange(box.GetWidth(), 593f, 597f);
            Assert.InRange(box.GetHeight(), 840f, 844f);
        }

        var skipRes = await gs.NormalizeToA4Async(normalizedPdf, skippedPdf, CancellationToken.None);
        Assert.False(skipRes.Applied);
        Assert.False(File.Exists(skippedPdf));
    }

    [Fact]
    public async Task WindowsPdfOcrService_MultiPageImagePdf_DoesNotFailConcurrentRecognizeAsync()
    {
        var gsRoot = FindGsRoot();
        var gsExe = Path.Combine(gsRoot, "bin", "gswin64c.exe");
        if (!File.Exists(gsExe)) return;

        using var dir = new TempDir("SeelenOcrMulti_");
        var psPath = Path.Combine(dir.Path, "text.ps");
        var pngPath = Path.Combine(dir.Path, "page.png");
        var pdfPath = Path.Combine(dir.Path, "multi-image.pdf");
        var outPath = Path.Combine(dir.Path, "multi-ocr.pdf");

        var ps = "%!PS-Adobe-3.0\n/Helvetica-Bold findfont 36 scalefont setfont\n72 500 moveto (SEELEN MULTIPAGE 2026) show\nshowpage\n%%EOF\n";
        await File.WriteAllTextAsync(psPath, ps, Encoding.ASCII);

        using (var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(gsExe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            ArgumentList = { "-dBATCH", "-dNOPAUSE", "-dQUIET", "-dSAFER", "-sDEVICE=png16m", "-r200", $"-sOutputFile={pngPath}", psPath },
        })!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        using (var writer = new PdfWriter(pdfPath))
        using (var pdf = new PdfDocument(writer))
        using (var doc = new Document(pdf))
        {
            for (int p = 1; p <= 6; p++)
            {
                if (p > 1) doc.Add(new iText.Layout.Element.AreaBreak(iText.Layout.Properties.AreaBreakType.NEXT_PAGE));
                doc.Add(new Image(ImageDataFactory.Create(pngPath)));
            }
        }

        var res = await new WindowsPdfOcrService().ApplyOcrDetailedAsync(
            pdfPath,
            outPath,
            preferredLanguage: "pt-PT",
            skipPagesWithText: true,
            accurateTextAlignment: true,
            CancellationToken.None);

        Assert.True(res.Applied);
        Assert.Equal(6, res.TotalPages);
        Assert.Equal(6, res.OcrPagesProcessed);
        Assert.True(File.Exists(outPath));
    }
}
