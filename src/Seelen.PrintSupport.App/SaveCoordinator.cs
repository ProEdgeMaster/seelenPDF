using System.Diagnostics;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Pdfa;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Confirms document details (with profile selection), pre-warms PDF/A preflight in parallel,
/// resolves filename/folder tokens or AutoSave, then runs OCR (if enabled on profile) -> PDF/A + Metadata
/// -> AES Security (only when not PDF/A, per ISO 19005) -> optional OAIS sidecar.
/// </summary>
internal static class SaveCoordinator
{
    // Bounds concurrent heavy PDF/OCR/Ghostscript jobs during print bursts to avoid CPU/disk thrashing.
    private static readonly SemaphoreSlim HeavyPipelineGate = new(Math.Clamp(Environment.ProcessorCount / 2, 2, 4));
    public static async Task<SaveOutcome> SaveAsync(
        ISaveLocationPrompter prompter,
        string? title,
        StagedPayload pdf,
        CancellationToken ct,
        IProgressPresenter? progressPresenter = null,
        ISettingsStore? settingsStore = null,
        IPdfArchiver? archiver = null,
        IPdfMetadataWriter? metadataWriter = null,
        IProfileStore? profileStore = null)
    {
        bool delete = true;
        string? convertedPath = null;
        string? a4Path = null;
        string? ocrPath = null;
        string? colorPath = null;
        string? pdfaPath = null;
        string? metaPath = null;
        string? secPath = null;
        string? activeJobId = null;
        var sw = Stopwatch.StartNew();
        SeelenSettings? loadedSettings = null;
        string activeProfileId = PrintProfile.DefaultId;
        CancellationTokenSource? preflightCts = null;
        Task<PreflightResult?>? preflightTask = null;

        try
        {
            var jobInfo = PendingSaveStore.TakeJobInfo(pdf.Path);
            var jobId = jobInfo?.JobId ?? Guid.NewGuid().ToString("N");
            activeJobId = jobId;
            var effective = (settingsStore ?? new LocalSettingsStore()).LoadEffective();
            var settings = effective.Values;
            loadedSettings = settings;
            FileLog.Configure(settings);
            var resolvedProfileStore = profileStore ?? new FileProfileStore();
            var profileSet = resolvedProfileStore.Load();
            var profile = resolvedProfileStore.ResolveActive(effective, printerName: jobInfo?.PrinterName);
            activeProfileId = profile.Id;

            var inputFormat = await SniffInputAsync(pdf.Path, ct).ConfigureAwait(false);
            bool needsInputConvert = inputFormat != PdfStager.Pdf;
            var rawTitle = DocumentMetadata.CleanTitle(title);

            var initialCtx = new TemplateContext(rawTitle, rawTitle, Environment.UserName);
            var resolvedTitle = TemplateEngine.ResolveText(profile.Document.TitleTemplate, initialCtx);
            var name = DocumentMetadata.CleanTitle(resolvedTitle.Length > 0 ? resolvedTitle : rawTitle);
            var author = TemplateEngine.ResolveText(profile.Document.AuthorTemplate, initialCtx);
            if (effective.IsLocked(SettingKeys.DocAuthor)) author = settings.DocAuthor;

            PdfMetadata? metadata = null;
            bool runPdfA = profile.Pdf.PdfA;
            var pdfALevel = profile.Pdf.PdfALevel;

            bool canChangeProfile = !effective.IsLocked(SettingKeys.DefaultProfileId)
                                    && !(effective.IsLocked(SettingKeys.LockProfileSelection) && settings.LockProfileSelection);
            bool mightNeedPreflight = !needsInputConvert && archiver is null &&
                ((runPdfA && !profile.EffectiveOcr.Enabled && profile.Pdf.ColorModel == PdfColorModel.Rgb)
                 || (prompter is IDetailsPrompter && profile.Document.ApplyMetadata && !profile.Save.SkipDetailsWindow && canChangeProfile));

            if (mightNeedPreflight)
            {
                preflightCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var preflightToken = preflightCts.Token;
                preflightTask = Task.Run(() => (PreflightResult?)PdfPreflight.Check(
                    pdf.Path,
                    PdfALevels.Part(pdfALevel),
                    PdfALevels.Conformance(pdfALevel) == "U"), preflightToken);
            }
            bool canEditLanguage = !effective.IsLocked(SettingKeys.DocLanguage);
            string? finalSubject = profile.Document.Subject;
            string? finalLanguage = profile.Document.Language;

            if (prompter is IDetailsPrompter details && profile.Document.ApplyMetadata && !profile.Save.SkipDetailsWindow)
            {
                var policyProfiles = profileSet.Profiles.Select(p => FileProfileStore.ApplyPolicies(p, effective)).ToList();
                var start = new DocumentDetails(
                    name,
                    profile.Document.Subject,
                    author,
                    profile.Document.Language,
                    runPdfA,
                    !effective.IsLocked(SettingKeys.PdfA),
                    profile.Id,
                    policyProfiles,
                    canChangeProfile,
                    rawTitle,
                    canEditLanguage);

                var chosen = await details.PromptDetailsAsync(start, ct).ConfigureAwait(false);
                if (chosen is null) return new SaveOutcome(false, null, null);

                if (!string.IsNullOrEmpty(chosen.ProfileId) && chosen.ProfileId != profile.Id)
                {
                    profile = resolvedProfileStore.ResolveActive(effective, chosen.ProfileId);
                    pdfALevel = profile.Pdf.PdfALevel;
                }

                if (chosen.Title.Length > 0) name = chosen.Title;
                author = chosen.Author;
                finalSubject = chosen.Subject;
                finalLanguage = effective.IsLocked(SettingKeys.DocLanguage) ? profile.Document.Language : chosen.Language;
                runPdfA = effective.IsLocked(SettingKeys.PdfA) ? profile.Pdf.PdfA : chosen.PdfA;

                metadata = BuildMetadata(
                    chosen.Title.Length > 0 ? chosen.Title : null,
                    chosen.Author,
                    chosen.Subject,
                    !string.IsNullOrWhiteSpace(profile.Document.Keywords) ? profile.Document.Keywords : settings.DocKeywords,
                    DocumentMetadata.ResolveLanguage(finalLanguage),
                    profile.EffectiveArchival);
            }
            else if (profile.Document.ApplyMetadata)
            {
                metadata = BuildMetadata(
                    name.Length > 0 ? name : null,
                    author,
                    profile.Document.Subject,
                    !string.IsNullOrWhiteSpace(profile.Document.Keywords) ? profile.Document.Keywords : settings.DocKeywords,
                    DocumentMetadata.ResolveLanguage(profile.Document.Language),
                    profile.EffectiveArchival);
            }

            var fileCtx = new TemplateContext(rawTitle, name, author);
            var suggestedFileName = TemplateEngine.ResolveFileName(profile.Save.FileNameTemplate, fileCtx);

            SaveDestination? dest;
            if (profile.AutoSave.Enabled)
            {
                var autoFolder = TemplateEngine.ResolveFolder(profile.AutoSave.TargetFolderTemplate, fileCtx)
                                 ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                Directory.CreateDirectory(autoFolder);
                var autoPath = TemplateEngine.ResolveUniqueFilePath(autoFolder, suggestedFileName, ".pdf", profile.AutoSave.UniqueFilenamesOnly);
                var autoStream = new FileStream(autoPath, new FileStreamOptions
                {
                    Mode = FileMode.Create,
                    Access = FileAccess.Write,
                    Share = FileShare.None,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan,
                    BufferSize = 65536,
                });
                dest = new SaveDestination(autoStream, autoPath);
            }
            else
            {
                dest = await prompter.PromptAsync(SaveAsSeelenDispatcher.SuggestName(suggestedFileName), ct).ConfigureAwait(false);
            }

            if (dest is null) return new SaveOutcome(false, null, null);
            await using var destStreamGuard = dest.Stream;

            bool runNormalizeA4 = profile.Pdf.NormalizeToA4;
            bool runOcr = profile.EffectiveOcr.Enabled;
            bool singlePassPsPdfA = inputFormat == PdfStager.PostScript
                && runPdfA && !runOcr && !runNormalizeA4
                && PdfALevels.Conformance(pdfALevel) == "B"
                && archiver is null;
            bool singlePassPsColor = inputFormat == PdfStager.PostScript && !runPdfA && !runOcr && !runNormalizeA4;
            bool runColorConvert = !runPdfA && !singlePassPsColor && profile.Pdf.ColorModel != PdfColorModel.Rgb;
            bool runMetadata = profile.Document.ApplyMetadata && metadata is not null && !metadata.IsEmpty;
            // ISO 19005: PDF/A forbids encryption.
            bool runSecurity = !runPdfA && profile.EffectiveSecurity.Encrypt;
            int stageCount = (needsInputConvert && !singlePassPsPdfA ? 1 : 0)
                           + (runNormalizeA4 ? 1 : 0)
                           + (runOcr ? 1 : 0)
                           + (runColorConvert ? 1 : 0)
                           + (runPdfA ? 1 : 0)
                           + (runMetadata ? 1 : 0);

            if (stageCount == 0 && !runSecurity && !needsInputConvert)
            {
                await SaveAsSeelenDispatcher.WriteAsync(pdf, dest, ct).ConfigureAwait(false);
                var sidecarFast = await TryEmitSidecarAsync(profile, dest.Location, jobId, pdfAApplied: false, ocrApplied: false, name, author, finalSubject, finalLanguage, ct).ConfigureAwait(false);
                TryOpenViewer(profile, dest.Location);
                var fastSha = await AuditEvent.ComputeFileSha256Async(dest.Location, ct).ConfigureAwait(false);
                var fastSize = !string.IsNullOrWhiteSpace(dest.Location) && File.Exists(dest.Location) ? new FileInfo(dest.Location).Length : (long?)null;
                await SyslogClient.EmitAuditAsync(
                    new AuditEvent(
                        "JOB_SUCCEEDED", jobId, profile.Id, "Succeeded", false, false, "None", fastSha, sw.ElapsedMilliseconds,
                        InputFormat: jobInfo?.InputFormat,
                        InputSha256: jobInfo?.InputSha256,
                        OutputSizeBytes: fastSize,
                        PageCount: AuditEvent.TryGetPageCount(dest.Location),
                        ArchiveEngine: "None",
                        ColorModel: profile.Pdf.ColorModel.ToString(),
                        DocLanguage: DocumentMetadata.ResolveLanguage(finalLanguage ?? ""),
                        OaisSidecarEmitted: sidecarFast,
                        UserAccount: AuditEvent.CurrentUserAccount),
                    settings.SyslogEnabled, settings.SyslogHost, settings.SyslogPort, settings.SyslogUseTls).ConfigureAwait(false);
                return new SaveOutcome(true, dest.Location, null);
            }

            using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var activePresenter = profile.Save.ShowProgress ? progressPresenter : null;

            void Report(ProgressStage stage, int index)
            {
                if (stageCount == 0) return;
                activePresenter?.ShowOrUpdate(
                    new JobProgress(jobId, stage, index, stageCount, Fraction: null, Final: false),
                    () =>
                    {
                        try { jobCts.Cancel(); }
                        catch (ObjectDisposedException) { }
                    });
            }

            await HeavyPipelineGate.WaitAsync(jobCts.Token).ConfigureAwait(false);
            try
            {
                int stageIndex = 0;
                var currentPath = pdf.Path;
                bool writtenToDest = false;
                bool metadataApplied = false;
                bool securityApplied = false;
                bool pdfAApplied = false;
                bool ocrApplied = false;
                string archiveEngine = "None";
                string? pdfaNotice = null;
                string? ocrNotice = null;
                using var hashingDest = new HashingWriteStream(dest.Stream);
                bool canDirectStream = hashingDest.CanSeek;
                var workDir = Path.GetDirectoryName(pdf.Path) ?? Path.GetTempPath();
                var gsRoot = Path.Combine(AppContext.BaseDirectory, "gs");

                if (singlePassPsPdfA)
                {
                    stageIndex++;
                    FileLog.Write($"save-pipeline: stage job={jobId} SinglePassPsPdfA ({stageIndex}/{stageCount})");
                    Report(ProgressStage.Archiving, stageIndex);

                    pdfaPath = pdf.Path + ".pdfa";
                    var gs = new GhostscriptPdfaConverter(gsRoot, workDir, requireSignedBinary: true);
                    var r = await gs.ConvertAsync(currentPath, pdfaPath, pdfALevel, profile.Pdf.ColorModel, jobCts.Token).ConfigureAwait(false);
                    FileLog.Write($"save-pipeline: single-pass ps->pdfa applied={r.Applied} {r.Detail}");
                    if (r.Applied)
                    {
                        pdfAApplied = true;
                        archiveEngine = "Ghostscript";
                        currentPath = pdfaPath;
                        runPdfA = false;
                        needsInputConvert = false;
                    }
                    else
                    {
                        PdfStager.TryDelete(pdfaPath);
                        pdfaPath = null;
                    }
                }

                if (needsInputConvert)
                {
                    if (!singlePassPsPdfA)
                    {
                        stageIndex++;
                        FileLog.Write($"save-pipeline: stage job={jobId} Converting ({stageIndex}/{stageCount})");
                        Report(ProgressStage.Converting, stageIndex);
                    }

                    convertedPath = pdf.Path + ".pdf";
                    bool ok;
                    if (inputFormat == PdfStager.PostScript)
                    {
                        var gs = new GhostscriptPdfaConverter(gsRoot, workDir, requireSignedBinary: true);
                        var targetColor = runOcr ? PdfColorModel.Rgb : profile.Pdf.ColorModel;
                        var cr = await gs.ConvertPostScriptToPdfAsync(currentPath, convertedPath, targetColor, jobCts.Token).ConfigureAwait(false);
                        ok = cr.Applied;
                    }
                    else
                    {
                        var gxps = new GhostxpsConverter(gsRoot, workDir, requireSignedBinary: true);
                        ok = await gxps.ConvertAsync(currentPath, convertedPath, jobCts.Token).ConfigureAwait(false);
                    }
                    if (!ok) throw new InvalidOperationException($"Could not convert the {inputFormat} print job to PDF.");
                    currentPath = convertedPath;
                }

                if (runNormalizeA4)
                {
                    stageIndex++;
                    FileLog.Write($"save-pipeline: stage job={jobId} NormalizeA4 ({stageIndex}/{stageCount})");
                    Report(ProgressStage.Converting, stageIndex);

                    var gs = PdfArchiverFactory.CreateGhostscriptDefault(Path.GetDirectoryName(pdf.Path)!);
                    if (gs is not null)
                    {
                        a4Path = pdf.Path + ".a4";
                        var nr = await gs.NormalizeToA4Async(currentPath, a4Path, jobCts.Token).ConfigureAwait(false);
                        if (nr.Applied)
                            currentPath = a4Path;
                        else
                        {
                            PdfStager.TryDelete(a4Path);
                            a4Path = null;
                        }
                    }
                }

                if (runOcr)
                {
                    stageIndex++;
                    FileLog.Write($"save-pipeline: stage job={jobId} Ocr ({stageIndex}/{stageCount})");
                    Report(ProgressStage.Ocr, stageIndex);

                    ocrPath = pdf.Path + ".ocr";
                    var ocrLang = !string.IsNullOrWhiteSpace(profile.EffectiveOcr.Language)
                        ? profile.EffectiveOcr.Language
                        : DocumentMetadata.ResolveLanguage(finalLanguage ?? "");
                    var ocrResult = await new WindowsPdfOcrService().ApplyOcrDetailedAsync(
                        currentPath,
                        ocrPath,
                        ocrLang,
                        profile.EffectiveOcr.SkipPagesWithText,
                        profile.EffectiveOcr.AccurateTextAlignment,
                        jobCts.Token).ConfigureAwait(false);
                    if (ocrResult.LanguageFallbackWarning is not null)
                    {
                        ocrNotice = FormatPdfaNotice(
                            "ToastOcrLanguageFallbackNotice",
                            "Idioma OCR '{0}' não instalado; usado '{1}'.",
                            ocrLang,
                            ocrResult.EffectiveLanguage ?? "");
                    }
                    if (ocrResult.Applied)
                    {
                        currentPath = ocrPath;
                        ocrApplied = true;
                    }
                    else
                    {
                        PdfStager.TryDelete(ocrPath);
                        ocrPath = null;
                    }
                }

                if (runColorConvert)
                {
                    stageIndex++;
                    FileLog.Write($"save-pipeline: stage job={jobId} Color ({stageIndex}/{stageCount})");
                    Report(ProgressStage.Converting, stageIndex);

                    var gs = PdfArchiverFactory.CreateGhostscriptDefault(Path.GetDirectoryName(pdf.Path)!);
                    if (gs is not null)
                    {
                        colorPath = pdf.Path + ".color";
                        var cr = await gs.ConvertColorAsync(currentPath, colorPath, profile.Pdf.ColorModel, jobCts.Token).ConfigureAwait(false);
                        if (cr.Applied)
                            currentPath = colorPath;
                        else
                        {
                            PdfStager.TryDelete(colorPath);
                            colorPath = null;
                        }
                    }
                }

                if (runPdfA)
                {
                    stageIndex++;
                    FileLog.Write($"save-pipeline: stage job={jobId} Archiving ({stageIndex}/{stageCount})");
                    Report(ProgressStage.Archiving, stageIndex);

                    var resolvedArchiver = archiver ?? PdfArchiverFactory.CreateDefault(workDir);
                    if (resolvedArchiver is HybridPdfArchiver hybrid)
                    {
                        var preflight = !ocrApplied && preflightTask is not null ? await preflightTask.ConfigureAwait(false) : null;
                        pdfaPath = pdf.Path + ".pdfa";
                        var (r, metaDone) = await hybrid.ArchiveWithMetadataAsync(
                            currentPath,
                            pdfaPath,
                            canDirectStream && !runSecurity ? hashingDest : null,
                            pdfALevel,
                            runMetadata ? metadata : null,
                            preflight,
                            jobCts.Token,
                            profile.Pdf.ColorModel).ConfigureAwait(false);

                        FileLog.Write($"save-pipeline: pdfa applied={r.Applied} mergedMeta={metaDone}");
                        if (!r.Applied && PdfALevels.Conformance(pdfALevel) == "U")
                        {
                            if (canDirectStream && hashingDest.Position > 0)
                            {
                                hashingDest.Position = 0;
                                hashingDest.SetLength(0);
                            }
                            PdfStager.TryDelete(pdfaPath);
                            var requestedLevel = pdfALevel;
                            var fallbackLevel = pdfALevel == PdfALevel.PdfA3u ? PdfALevel.PdfA3b : PdfALevel.PdfA2b;
                            FileLog.Write($"save-pipeline: {PdfALevels.Label(requestedLevel)} failed; falling back to {PdfALevels.Label(fallbackLevel)}");
                            (r, metaDone) = await hybrid.ArchiveWithMetadataAsync(
                                currentPath,
                                pdfaPath,
                                canDirectStream && !runSecurity ? hashingDest : null,
                                fallbackLevel,
                                runMetadata ? metadata : null,
                                preflight: null,
                                jobCts.Token,
                                profile.Pdf.ColorModel).ConfigureAwait(false);
                            FileLog.Write($"save-pipeline: pdfa fallback={PdfALevels.Label(fallbackLevel)} applied={r.Applied} mergedMeta={metaDone}");
                            if (r.Applied)
                            {
                                pdfALevel = fallbackLevel;
                                pdfaNotice = FormatPdfaNotice(
                                    "ToastPdfaFallbackNotice",
                                    "Saved as {1} ({0} requires Unicode mapping in all text).",
                                    PdfALevels.Label(requestedLevel),
                                    PdfALevels.Label(fallbackLevel));
                            }
                        }

                        if (r.Applied)
                        {
                            pdfAApplied = true;
                            archiveEngine = r.Engine.ToString();
                            metadataApplied = metaDone;
                            if (r.Engine == PdfaEngine.IText && canDirectStream && !runSecurity)
                            {
                                writtenToDest = true;
                                PdfStager.TryDelete(pdfaPath);
                                pdfaPath = null;
                            }
                            else
                            {
                                currentPath = pdfaPath;
                            }
                        }
                        else
                        {
                            if (canDirectStream && hashingDest.Position > 0)
                            {
                                hashingDest.Position = 0;
                                hashingDest.SetLength(0);
                            }
                            PdfStager.TryDelete(pdfaPath);
                            pdfaPath = null;
                            pdfaNotice ??= FormatPdfaNotice(
                                "ToastPdfaSkippedNotice",
                                "Saved as standard PDF (could not convert to {0}).",
                                PdfALevels.Label(pdfALevel));
                        }
                    }
                    else if (resolvedArchiver is not null)
                    {
                        pdfaPath = pdf.Path + ".pdfa";
                        var r = await resolvedArchiver.ArchiveAsync(currentPath, pdfaPath, pdfALevel, jobCts.Token).ConfigureAwait(false);
                        FileLog.Write($"save-pipeline: pdfa applied={r.Applied}");
                        if (!r.Applied && PdfALevels.Conformance(pdfALevel) == "U")
                        {
                            PdfStager.TryDelete(pdfaPath);
                            var requestedLevel = pdfALevel;
                            var fallbackLevel = pdfALevel == PdfALevel.PdfA3u ? PdfALevel.PdfA3b : PdfALevel.PdfA2b;
                            FileLog.Write($"save-pipeline: {PdfALevels.Label(requestedLevel)} failed; falling back to {PdfALevels.Label(fallbackLevel)}");
                            r = await resolvedArchiver.ArchiveAsync(currentPath, pdfaPath, fallbackLevel, jobCts.Token).ConfigureAwait(false);
                            FileLog.Write($"save-pipeline: pdfa fallback={PdfALevels.Label(fallbackLevel)} applied={r.Applied}");
                            if (r.Applied)
                            {
                                pdfALevel = fallbackLevel;
                                pdfaNotice = FormatPdfaNotice(
                                    "ToastPdfaFallbackNotice",
                                    "Saved as {1} ({0} requires Unicode mapping in all text).",
                                    PdfALevels.Label(requestedLevel),
                                    PdfALevels.Label(fallbackLevel));
                            }
                        }
                        if (r.Applied)
                        {
                            pdfAApplied = true;
                            archiveEngine = r.Engine.ToString();
                            currentPath = pdfaPath;
                        }
                        else
                        {
                            PdfStager.TryDelete(pdfaPath);
                            pdfaPath = null;
                            pdfaNotice ??= FormatPdfaNotice(
                                "ToastPdfaSkippedNotice",
                                "Saved as standard PDF (could not convert to {0}).",
                                PdfALevels.Label(pdfALevel));
                        }
                    }
                }

                if (runMetadata && !metadataApplied)
                {
                    stageIndex++;
                    FileLog.Write($"save-pipeline: stage job={jobId} Metadata ({stageIndex}/{stageCount})");
                    Report(ProgressStage.Metadata, stageIndex);

                    var resolvedMetadata = metadataWriter ?? new ITextMetadataWriter();
                    var fusedSecurity = runSecurity ? profile.EffectiveSecurity : null;
                    if (resolvedMetadata is ITextMetadataWriter itextMeta && canDirectStream && !writtenToDest)
                    {
                        if (await itextMeta.ApplyToStreamAsync(currentPath, hashingDest, metadata!, fusedSecurity, jobCts.Token).ConfigureAwait(false))
                        {
                            writtenToDest = true;
                            if (fusedSecurity is not null) securityApplied = true;
                        }
                        else
                        {
                            if (hashingDest.Position > 0)
                            {
                                hashingDest.Position = 0;
                                hashingDest.SetLength(0);
                            }
                            VirtualPrinterInstaller.Diag("Document details could not be applied; saving original PDF");
                        }
                    }
                    else
                    {
                        metaPath = pdf.Path + ".meta";
                        bool ok = resolvedMetadata is ITextMetadataWriter itextFileMeta
                            ? await itextFileMeta.ApplyAsync(currentPath, metaPath, metadata!, fusedSecurity, jobCts.Token).ConfigureAwait(false)
                            : await resolvedMetadata.ApplyAsync(currentPath, metaPath, metadata!, jobCts.Token).ConfigureAwait(false);
                        if (ok)
                        {
                            currentPath = metaPath;
                            if (resolvedMetadata is ITextMetadataWriter && fusedSecurity is not null) securityApplied = true;
                        }
                        else
                        {
                            PdfStager.TryDelete(metaPath);
                            metaPath = null;
                            VirtualPrinterInstaller.Diag("Document details could not be applied; saving original PDF");
                        }
                    }
                }

                if (runSecurity && !securityApplied && !writtenToDest)
                {
                    var secWriter = new ITextSecurityWriter();
                    if (canDirectStream)
                    {
                        if (await secWriter.ApplyToStreamAsync(currentPath, hashingDest, profile.EffectiveSecurity, jobCts.Token).ConfigureAwait(false))
                            writtenToDest = true;
                        else if (hashingDest.Position > 0)
                        {
                            hashingDest.Position = 0;
                            hashingDest.SetLength(0);
                        }
                    }
                    else
                    {
                        secPath = pdf.Path + ".sec";
                        if (await secWriter.ApplyAsync(currentPath, secPath, profile.EffectiveSecurity, jobCts.Token).ConfigureAwait(false))
                            currentPath = secPath;
                        else
                        {
                            PdfStager.TryDelete(secPath);
                            secPath = null;
                        }
                    }
                }

                if (!writtenToDest)
                {
                    await using var src = new FileStream(currentPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan);
                    await src.CopyToAsync(hashingDest, jobCts.Token).ConfigureAwait(false);
                }

                await hashingDest.FlushAsync(jobCts.Token).ConfigureAwait(false);
                var streamSha = hashingDest.CanTrustHash ? hashingDest.GetHashHex() : null;
                await hashingDest.DisposeAsync().ConfigureAwait(false);
                await dest.Stream.DisposeAsync().ConfigureAwait(false);

                var sidecarDone = await TryEmitSidecarAsync(profile, dest.Location, jobId, pdfAApplied, ocrApplied, name, author, finalSubject, finalLanguage, jobCts.Token).ConfigureAwait(false);
                TryOpenViewer(profile, dest.Location);
                var finalSha = streamSha ?? await AuditEvent.ComputeFileSha256Async(dest.Location, jobCts.Token).ConfigureAwait(false);
                var finalSize = !string.IsNullOrWhiteSpace(dest.Location) && File.Exists(dest.Location) ? new FileInfo(dest.Location).Length : (long?)null;
                var encLabel = runSecurity ? profile.EffectiveSecurity.EncryptionLevel.ToString() : "None";
                await SyslogClient.EmitAuditAsync(
                    new AuditEvent(
                        "JOB_SUCCEEDED", jobId, profile.Id, "Succeeded", pdfAApplied, ocrApplied, encLabel, finalSha, sw.ElapsedMilliseconds,
                        InputFormat: jobInfo?.InputFormat,
                        InputSha256: jobInfo?.InputSha256,
                        OutputSizeBytes: finalSize,
                        PageCount: AuditEvent.TryGetPageCount(dest.Location),
                        PdfALevel: pdfAApplied ? pdfALevel.ToString() : null,
                        ArchiveEngine: archiveEngine,
                        ColorModel: profile.Pdf.ColorModel.ToString(),
                        DocLanguage: DocumentMetadata.ResolveLanguage(finalLanguage ?? ""),
                        OaisSidecarEmitted: sidecarDone,
                        UserAccount: AuditEvent.CurrentUserAccount),
                    settings.SyslogEnabled, settings.SyslogHost, settings.SyslogPort, settings.SyslogUseTls).ConfigureAwait(false);
                var notice = (ocrNotice, pdfaNotice) switch
                {
                    (not null, not null) => $"{ocrNotice} {pdfaNotice}",
                    (not null, null) => ocrNotice,
                    (null, not null) => pdfaNotice,
                    _ => null,
                };
                return new SaveOutcome(true, dest.Location, null, notice);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                await SyslogClient.EmitAuditAsync(
                    new AuditEvent(
                        "JOB_CANCELED", jobId, profile.Id, "Canceled", false, false, "None", null, sw.ElapsedMilliseconds,
                        InputFormat: jobInfo?.InputFormat,
                        InputSha256: jobInfo?.InputSha256,
                        UserAccount: AuditEvent.CurrentUserAccount),
                    settings.SyslogEnabled, settings.SyslogHost, settings.SyslogPort, settings.SyslogUseTls).ConfigureAwait(false);
                return new SaveOutcome(false, null, null);
            }
            finally
            {
                HeavyPipelineGate.Release();
            }
        }
        catch (OperationCanceledException)
        {
            delete = false;
            throw;
        }
        catch (Exception ex)
        {
            VirtualPrinterInstaller.Diag("Save failed: " + ex);
            if (loadedSettings is not null)
            {
                await SyslogClient.EmitAuditAsync(
                    new AuditEvent("JOB_FAILED", activeJobId ?? "-", activeProfileId, "Failed", false, false, "None", null, sw.ElapsedMilliseconds, ex.GetType().Name),
                    loadedSettings.SyslogEnabled, loadedSettings.SyslogHost, loadedSettings.SyslogPort, loadedSettings.SyslogUseTls).ConfigureAwait(false);
            }
            return new SaveOutcome(false, null, ex.Message);
        }
        finally
        {
            if (preflightTask is not null)
            {
                if (preflightCts is not null)
                {
                    try { await preflightCts.CancelAsync().ConfigureAwait(false); } catch (ObjectDisposedException) { }
                }
                try { await preflightTask.ConfigureAwait(false); } catch (Exception) { }
            }
            preflightCts?.Dispose();
            if (activeJobId is not null) progressPresenter?.Close(activeJobId);
            if (convertedPath is not null) PdfStager.TryDelete(convertedPath);
            if (a4Path is not null) PdfStager.TryDelete(a4Path);
            if (ocrPath is not null) PdfStager.TryDelete(ocrPath);
            if (colorPath is not null) PdfStager.TryDelete(colorPath);
            if (pdfaPath is not null) PdfStager.TryDelete(pdfaPath);
            if (metaPath is not null) PdfStager.TryDelete(metaPath);
            if (secPath is not null) PdfStager.TryDelete(secPath);
            if (delete) PdfStager.TryDelete(pdf.Path);
        }
    }

    private static string FormatPdfaNotice(string key, string fallbackFmt, params object[] args)
    {
        var val = Res.Get(key, args);
        return val == key ? string.Format(System.Globalization.CultureInfo.InvariantCulture, fallbackFmt, args) : val;
    }

    private static async Task<string> SniffInputAsync(string path, CancellationToken ct)
    {
        var head = new byte[512];
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        int read = await fs.ReadAtLeastAsync(head, head.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return PdfStager.Sniff(head.AsSpan(0, read));
    }

    private static PdfMetadata BuildMetadata(
        string? title,
        string? author,
        string? subject,
        string? keywords,
        string? language,
        ArchivalProfileOptions archival) => new(
            title,
            string.IsNullOrWhiteSpace(author) ? null : author,
            string.IsNullOrWhiteSpace(subject) ? null : subject,
            string.IsNullOrWhiteSpace(keywords) ? null : keywords,
            language,
            string.IsNullOrWhiteSpace(archival.ClassificationCode) ? null : archival.ClassificationCode.Trim(),
            string.IsNullOrWhiteSpace(archival.OrganizationalUnit) ? null : archival.OrganizationalUnit.Trim(),
            string.IsNullOrWhiteSpace(archival.ProcessNumber) ? null : archival.ProcessNumber.Trim(),
            string.IsNullOrWhiteSpace(archival.DocumentType) ? null : archival.DocumentType.Trim());

    private static async Task<bool> TryEmitSidecarAsync(
        PrintProfile profile,
        string? location,
        string jobId,
        bool pdfAApplied,
        bool ocrApplied,
        string? title,
        string? author,
        string? subject,
        string? language,
        CancellationToken ct)
    {
        if (!profile.EffectiveArchival.EmitOaisSidecar || string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            return false;
        try
        {
            await OaisSidecar.WriteForPdfAsync(location, jobId, profile, pdfAApplied, ocrApplied, title, author, subject, language, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            VirtualPrinterInstaller.Diag("OAIS sidecar failed: " + ex.Message);
            return false;
        }
    }

    private static void TryOpenViewer(PrintProfile profile, string? location)
    {
        if (!profile.Save.OpenViewerAfterSave || string.IsNullOrWhiteSpace(location) || !File.Exists(location))
            return;
        try { Process.Start(new ProcessStartInfo(location) { UseShellExecute = true }); }
        catch (Exception ex) { VirtualPrinterInstaller.Diag("Open viewer failed: " + ex.Message); }
    }
}
