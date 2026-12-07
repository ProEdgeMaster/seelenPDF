using System.Globalization;
using Seelen.PrintSupport.Core.Diagnostics;
using Windows.Storage;

namespace Seelen.PrintSupport.Core.Workflow;

/// <summary>
/// AppContainer-safe fail-open progress bridge from the headless BackgroundTask
/// (<c>backgroundTaskHost.exe</c>) to the resident <c>TrayHost</c>.
/// Uses <c>LocalCache\progress</c>, which is natively shared across AppContainer and Medium-IL processes
/// of the same package (unlike raw Named Pipes).
/// </summary>
public static class JobProgressIpc
{
    public static string DefaultDir => Path.Combine(ApplicationData.Current.LocalCacheFolder.Path, "progress");

    public static IProgress<JobProgress> CreateReporter(string? progressDir = null)
        => new FileProgressReporter(progressDir ?? DefaultDir);

    public static async Task ListenAsync(Action<JobProgress> onProgress, CancellationToken ct, string? progressDir = null)
    {
        var dir = progressDir ?? DefaultDir;
        Directory.CreateDirectory(dir);
        PurgeStale(dir);

        var lastSeen = new Dictionary<string, string>(StringComparer.Ordinal);
        using var signal = new SemaphoreSlim(0, 1);
        using var watcher = new FileSystemWatcher(dir, "*.prog")
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
            EnableRaisingEvents = true,
        };
        void Wake() { if (signal.CurrentCount == 0) try { signal.Release(); } catch (SemaphoreFullException) { } }
        watcher.Created += (_, _) => Wake();
        watcher.Changed += (_, _) => Wake();
        watcher.Renamed += (_, _) => Wake();

        while (!ct.IsCancellationRequested)
        {
            ScanDirectory(dir, lastSeen, onProgress);
            try
            {
                // 0% CPU when idle (infinite wait); 300ms safety poll only while an active job is in flight.
                if (lastSeen.Count > 0)
                    await signal.WaitAsync(300, ct).ConfigureAwait(false);
                else
                    await signal.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
        }
    }

    private static void ScanDirectory(string dir, Dictionary<string, string> lastSeen, Action<JobProgress> onProgress)
    {
        string[] files;
        try { files = Directory.GetFiles(dir, "*.prog"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }

        var seenFiles = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        foreach (var known in lastSeen.Keys.Where(k => !seenFiles.Contains(k)).ToList())
            lastSeen.Remove(known);

        var staleCutoff = DateTime.UtcNow - TimeSpan.FromMinutes(15);
        foreach (var file in files)
        {
            try
            {
                if (File.GetLastWriteTimeUtc(file) < staleCutoff)
                {
                    lastSeen.Remove(file);
                    TryDelete(file);
                    continue;
                }
                var line = File.ReadAllText(file).Trim();
                if (lastSeen.TryGetValue(file, out var prev) && prev == line)
                    continue;
                if (!TryParse(line, out var p))
                    continue;

                lastSeen[file] = line;
                onProgress(p);
                if (p.Final)
                {
                    lastSeen.Remove(file);
                    TryDelete(file);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static void PurgeStale(string dir)
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(15);
            foreach (var f in Directory.GetFiles(dir, "*.prog"))
            {
                if (File.GetLastWriteTimeUtc(f) < cutoff) TryDelete(f);
            }
        }
        catch (Exception) { }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    internal static string Serialize(JobProgress p) => string.Create(
        CultureInfo.InvariantCulture,
        $"{p.JobId}|{(int)p.Stage}|{p.StageIndex}|{p.StageCount}|{(p.Fraction.HasValue ? p.Fraction.Value.ToString("G6", CultureInfo.InvariantCulture) : "")}|{(p.Final ? "1" : "0")}");

    internal static bool TryParse(string? line, out JobProgress progress)
    {
        progress = default!;
        if (string.IsNullOrWhiteSpace(line)) return false;
        var span = line.AsSpan();
        Span<Range> ranges = stackalloc Range[7];
        if (span.Split(ranges, '|') != 6) return false;

        var jobSpan = span[ranges[0]];
        if (jobSpan.IsEmpty || jobSpan.IsWhiteSpace()) return false;
        if (!int.TryParse(span[ranges[1]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var st)
            || !Enum.IsDefined(typeof(ProgressStage), st)) return false;
        if (!int.TryParse(span[ranges[2]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)) return false;
        if (!int.TryParse(span[ranges[3]], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cnt)) return false;

        double? frac = null;
        var fracSpan = span[ranges[4]];
        if (!fracSpan.IsEmpty)
        {
            if (!double.TryParse(fracSpan, NumberStyles.Float, CultureInfo.InvariantCulture, out var f)) return false;
            frac = f;
        }
        bool final = span[ranges[5]].SequenceEqual("1");
        progress = new JobProgress(jobSpan.ToString(), (ProgressStage)st, idx, cnt, frac, final);
        return true;
    }

    private sealed class FileProgressReporter(string dir) : IProgress<JobProgress>
    {
        private readonly Lock _gate = new();
        private long _lastSentTicks;
        private ProgressStage? _lastStage;

        public void Report(JobProgress value)
        {
            var now = Environment.TickCount64;
            lock (_gate)
            {
                bool stageChanged = _lastStage != value.Stage;
                if (!value.Final && !stageChanged && now - _lastSentTicks < 250)
                    return;
                _lastSentTicks = now;
                _lastStage = value.Stage;

                try
                {
                    Directory.CreateDirectory(dir);
                    var target = Path.Combine(dir, value.JobId + ".prog");
                    var tmp = $"{target}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
                    File.WriteAllText(tmp, Serialize(value));
                    File.Move(tmp, target, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    FileLog.Debug("progress-ipc: write failed: " + ex.Message);
                }
            }
        }
    }
}
