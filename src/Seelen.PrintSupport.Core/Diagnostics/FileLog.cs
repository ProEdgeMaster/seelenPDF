using Windows.Storage;

namespace Seelen.PrintSupport.Core.Diagnostics;

/// <summary>
/// Enterprise rolling file logger (LocalState\diagnostics.log) with log levels and bounded archive retention.
/// </summary>
public static class FileLog
{
    public const long DefaultMaxBytes = 2 * 1024 * 1024;
    public const int DefaultMaxArchives = 5;
    private static readonly Lock Gate = new();
    private static readonly Mutex CrossProcessMutex = new(false, @"Local\SeelenPrintSupport.FileLog");

    public static LogLevel MinimumLevel { get; set; } = LogLevel.Info;
    public static long MaxBytes { get; set; } = DefaultMaxBytes;
    public static int MaxArchives { get; set; } = DefaultMaxArchives;

    public static void Configure(Settings.SeelenSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        MinimumLevel = settings.LogLevel;
        MaxBytes = Math.Clamp(settings.LogMaxSizeMb, 1, 50) * 1024L * 1024L;
        MaxArchives = Math.Clamp(settings.LogMaxArchives, 1, 20);
    }

    public static void Debug(string message) => Write(LogLevel.Debug, message);
    public static void Info(string message) => Write(LogLevel.Info, message);
    public static void Warn(string message) => Write(LogLevel.Warn, message);
    public static void Error(string message) => Write(LogLevel.Error, message);
    public static void Audit(string message) => Write(LogLevel.Audit, message);

    public static void Write(string message) => Write(LogLevel.Info, message);

    public static void Write(LogLevel level, string message)
    {
        if (level < MinimumLevel && level != LogLevel.Audit) return;
        try
        {
            var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "diagnostics.log");
            WriteTo(path, level, message, MaxBytes, MaxArchives);
        }
        catch (Exception) { }
    }

    public static void WriteTo(string logPath, string message, long maxBytes = DefaultMaxBytes, int maxArchives = DefaultMaxArchives)
        => WriteTo(logPath, LogLevel.Info, message, maxBytes, maxArchives);

    public static void WriteTo(
        string logPath,
        LogLevel level,
        string message,
        long maxBytes = DefaultMaxBytes,
        int maxArchives = DefaultMaxArchives,
        LogLevel? minimumLevelOverride = null)
    {
        var min = minimumLevelOverride ?? MinimumLevel;
        if (level < min && level != LogLevel.Audit) return;

        try
        {
            lock (Gate)
            {
                bool acquired = false;
                try { acquired = CrossProcessMutex.WaitOne(50); }
                catch (AbandonedMutexException) { acquired = true; }
                try
                {
                    if (File.Exists(logPath) && new FileInfo(logPath).Length >= maxBytes)
                        RotateLocked(logPath, maxArchives);

                    var tag = level switch
                    {
                        LogLevel.Debug => "DEBUG",
                        LogLevel.Info => "INFO",
                        LogLevel.Warn => "WARN",
                        LogLevel.Error => "ERROR",
                        LogLevel.Audit => "AUDIT",
                        _ => "INFO",
                    };
                    File.AppendAllText(logPath, $"{DateTimeOffset.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} [{tag}] [pid {Environment.ProcessId}] {message}{Environment.NewLine}");
                }
                finally
                {
                    if (acquired) try { CrossProcessMutex.ReleaseMutex(); } catch (ApplicationException) { }
                }
            }
        }
        catch (Exception) { }
    }

    private static void RotateLocked(string logPath, int maxArchives)
    {
        if (maxArchives < 1) return;
        try
        {
            var oldest = $"{logPath}.{maxArchives}";
            if (File.Exists(oldest)) File.Delete(oldest);

            for (int i = maxArchives - 1; i >= 1; i--)
            {
                var src = $"{logPath}.{i}";
                var dst = $"{logPath}.{i + 1}";
                if (File.Exists(src)) File.Move(src, dst, overwrite: true);
            }
            File.Move(logPath, $"{logPath}.1", overwrite: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
