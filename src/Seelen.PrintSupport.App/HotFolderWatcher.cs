using System.Collections.Concurrent;
using System.Threading.Channels;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Settings;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Enterprise per-profile Hot Folder monitor.
/// Watches configured root folders for .pdf, .ps, and .xps files, waits for exclusive write completion,
/// verifies real payload headers, processes through SaveCoordinator, and moves originals to Processados or Falhados.
/// </summary>
internal sealed class HotFolderWatcher(
    string stagingDir,
    Action<string, string?> onSaved,
    ISettingsStore? settingsStore = null,
    IProfileStore? profileStore = null) : IAsyncDisposable
{
    private sealed record WatchEntry(string ProfileId, string HotFolderPath, string? OutputFolder);
    private sealed record WorkItem(string FilePath, string ProfileId, string HotFolderPath);

    private static readonly TimeSpan SafetySweepInterval = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ReadinessBudget = TimeSpan.FromSeconds(15);

    private readonly Lock _gate = new();
    private readonly Channel<WorkItem> _queue = Channel.CreateBounded<WorkItem>(new BoundedChannelOptions(128)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true,
    });
    private readonly ConcurrentDictionary<string, byte> _inFlight = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(FileSystemWatcher Watcher, WatchEntry Entry)> _watchers = [];
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private Task? _sweepTask;

    public void StartOrReload()
    {
        lock (_gate)
        {
            ClearWatchersLocked();
            if (_cts is null)
            {
                _cts = new CancellationTokenSource();
                var ct = _cts.Token;
                _workerTask = Task.Run(() => WorkerLoopAsync(ct), ct);
                _sweepTask = Task.Run(() => SweepLoopAsync(ct), ct);
            }

            var resolvedStore = profileStore ?? new FileProfileStore();
            var effective = (settingsStore ?? new LocalSettingsStore()).LoadEffective();
            var set = resolvedStore.Load();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var rawProfile in set.Profiles)
            {
                var p = FileProfileStore.ApplyPolicies(rawProfile, effective);
                if (!p.AutoSave.HotFolderEnabled || string.IsNullOrWhiteSpace(p.AutoSave.HotFolderPath))
                    continue;

                var hotPath = TemplateEngine.ResolveFolder(p.AutoSave.HotFolderPath, new TemplateContext("HotFolder"));
                if (hotPath is null || !seenPaths.Add(hotPath))
                    continue;

                var outDir = TemplateEngine.ResolveFolder(p.AutoSave.TargetFolderTemplate, new TemplateContext("HotFolder"))
                    ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
                if (TemplateEngine.IsHotFolderOutputConflict(hotPath, outDir))
                {
                    FileLog.Warn($"hotfolder: skipped '{hotPath}' for profile '{p.Id}' due to output folder loop conflict");
                    continue;
                }

                try
                {
                    Directory.CreateDirectory(hotPath);
                    var entry = new WatchEntry(p.Id, hotPath, outDir);
                    var fsw = new FileSystemWatcher(hotPath)
                    {
                        IncludeSubdirectories = false,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
                        EnableRaisingEvents = true,
                    };
                    fsw.Created += (_, e) => TryEnqueue(e.FullPath, entry);
                    fsw.Renamed += (_, e) => TryEnqueue(e.FullPath, entry);
                    _watchers.Add((fsw, entry));
                    FileLog.Info($"hotfolder: watching '{hotPath}' -> profile '{p.Id}'");
                    ScanDirectory(entry);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                {
                    FileLog.Warn($"hotfolder: could not watch '{hotPath}': {ex.Message}");
                }
            }
        }
    }

    private void ClearWatchersLocked()
    {
        foreach (var (w, _) in _watchers)
        {
            try { w.EnableRaisingEvents = false; w.Dispose(); }
            catch (Exception) { }
        }
        _watchers.Clear();
    }

    private void ScanDirectory(WatchEntry entry)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(entry.HotFolderPath))
                TryEnqueue(file, entry);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void TryEnqueue(string filePath, WatchEntry entry)
    {
        if (!IsSupportedExtension(filePath)) return;
        string full;
        try { full = Path.GetFullPath(filePath); }
        catch (Exception) { return; }

        if (!_inFlight.TryAdd(full, 0)) return;
        if (!_queue.Writer.TryWrite(new WorkItem(full, entry.ProfileId, entry.HotFolderPath)))
        {
            _inFlight.TryRemove(full, out _);
        }
    }

    private static bool IsSupportedExtension(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".ps", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".xps", StringComparison.OrdinalIgnoreCase);
    }

    private async Task SweepLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(SafetySweepInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                List<WatchEntry> snapshot;
                lock (_gate) { snapshot = _watchers.Select(w => w.Entry).ToList(); }
                foreach (var entry in snapshot)
                    ScanDirectory(entry);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task WorkerLoopAsync(CancellationToken ct)
    {
        await foreach (var item in _queue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            try
            {
                await ProcessFileAsync(item.FilePath, item.ProfileId, item.HotFolderPath, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                FileLog.Error($"hotfolder: unexpected error processing '{Path.GetFileName(item.FilePath)}': {ex.Message}");
            }
            finally
            {
                _inFlight.TryRemove(item.FilePath, out _);
            }
        }
    }

    internal async Task<SaveOutcome> ProcessFileAsync(string sourcePath, string profileId, string hotFolderPath, CancellationToken ct)
    {
        if (!File.Exists(sourcePath))
            return new SaveOutcome(false, null, "File no longer exists");

        if (!await WaitForFileReadyAsync(sourcePath, ReadinessBudget, ct).ConfigureAwait(false))
        {
            FileLog.Warn($"hotfolder: timed out waiting for exclusive access to '{Path.GetFileName(sourcePath)}'");
            MoveToSubfolder(sourcePath, hotFolderPath, "Falhados");
            return new SaveOutcome(false, null, "File remained locked");
        }

        StagedInput? raw = null;
        try
        {
            await using (var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 131072, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                raw = await PdfStager.StageAsync(src, stagingDir, 1024L * 1024 * 1024, ct).ConfigureAwait(false);
            }

            if (!raw.IsPdf)
            {
                FileLog.Warn($"hotfolder: rejected non-PDF payload '{Path.GetFileName(sourcePath)}' ({raw.ContentType})");
                PdfStager.TryDelete(raw.Path);
                MoveToSubfolder(sourcePath, hotFolderPath, "Falhados");
                return new SaveOutcome(false, null, "Unsupported file payload");
            }

            var staged = await PdfStager.SealPdfAsync(raw.Path, raw.Sha256Hex, ct).ConfigureAwait(false);

            var baseStore = profileStore ?? new FileProfileStore();
            var singleProfileStore = new HotFolderProfileStore(baseStore, profileId);
            var title = Path.GetFileNameWithoutExtension(sourcePath);

            var outcome = await SaveCoordinator.SaveAsync(
                new UnattendedPrompter(),
                title,
                staged,
                ct,
                settingsStore: settingsStore,
                profileStore: singleProfileStore).ConfigureAwait(false);

            if (outcome.Saved && outcome.Location is not null)
            {
                MoveToSubfolder(sourcePath, hotFolderPath, "Processados");
                onSaved(outcome.Location, outcome.Notice);
            }
            else
            {
                FileLog.Warn($"hotfolder: conversion failed for '{Path.GetFileName(sourcePath)}': {outcome.Error ?? "unknown"}");
                MoveToSubfolder(sourcePath, hotFolderPath, "Falhados");
            }
            return outcome;
        }
        catch (UnsupportedPayloadException ex)
        {
            FileLog.Warn($"hotfolder: rejected unrecognized payload '{Path.GetFileName(sourcePath)}' ({ex.Detected})");
            MoveToSubfolder(sourcePath, hotFolderPath, "Falhados");
            return new SaveOutcome(false, null, "Unsupported file payload");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            FileLog.Error($"hotfolder: failed '{Path.GetFileName(sourcePath)}': {ex.Message}");
            if (raw is not null) PdfStager.TryDelete(raw.Path);
            MoveToSubfolder(sourcePath, hotFolderPath, "Falhados");
            return new SaveOutcome(false, null, ex.Message);
        }
    }

    private static async Task<bool> WaitForFileReadyAsync(string path, TimeSpan budget, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)budget.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                if (fs.Length > 0) return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { return false; }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }
        return false;
    }

    private static void MoveToSubfolder(string sourcePath, string hotFolderPath, string subfolderName)
    {
        try
        {
            if (!File.Exists(sourcePath)) return;
            var targetDir = Path.Combine(hotFolderPath, subfolderName);
            Directory.CreateDirectory(targetDir);
            var name = Path.GetFileNameWithoutExtension(sourcePath);
            var ext = Path.GetExtension(sourcePath);
            var dest = TemplateEngine.ResolveUniqueFilePath(targetDir, name, ext, uniqueOnly: true);
            File.Move(sourcePath, dest, overwrite: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileLog.Warn($"hotfolder: could not move '{Path.GetFileName(sourcePath)}' to {subfolderName}: {ex.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        lock (_gate) { ClearWatchersLocked(); }
        _queue.Writer.TryComplete();
        if (_cts is not null) await _cts.CancelAsync().ConfigureAwait(false);
        if (_sweepTask is not null) try { await _sweepTask.ConfigureAwait(false); } catch (Exception) { }
        if (_workerTask is not null) try { await _workerTask.ConfigureAwait(false); } catch (Exception) { }
        _cts?.Dispose();
    }

    private sealed class UnattendedPrompter : ISaveLocationPrompter
    {
        public ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
            => ValueTask.FromResult<SaveDestination?>(null);
    }

    private sealed class HotFolderProfileStore(IProfileStore inner, string profileId) : IProfileStore
    {
        public PrintProfileSet Load()
        {
            var set = inner.Load();
            var updated = set.Profiles.Select(p =>
                string.Equals(p.Id, profileId, StringComparison.Ordinal)
                    ? p with
                    {
                        Save = p.Save with { SkipDetailsWindow = true },
                        AutoSave = p.AutoSave with { Enabled = true },
                    }
                    : p).ToList();
            return set with { Profiles = updated };
        }

        public PrintProfile ResolveActive(EffectiveSettings effective, string? requestedProfileId = null, string? printerName = null)
        {
            var set = Load();
            var chosen = set.Profiles.FirstOrDefault(p => string.Equals(p.Id, profileId, StringComparison.Ordinal))
                ?? inner.ResolveActive(effective, requestedProfileId, printerName);
            return FileProfileStore.ApplyPolicies(chosen, effective);
        }

        public void Save(PrintProfileSet set) => inner.Save(set);
    }
}
