using Windows.Storage;

namespace Seelen.PrintSupport.Core.Diagnostics;

/// <summary>Appends to LocalState\diagnostics.log (shared by the app and the background task).</summary>
public static class FileLog
{
    private static readonly object Gate = new();

    public static void Write(string message)
    {
        try
        {
            var path = Path.Combine(ApplicationData.Current.LocalFolder.Path, "diagnostics.log");
            lock (Gate) File.AppendAllText(path, $"{DateTimeOffset.Now:O} [pid {Environment.ProcessId}] {message}{Environment.NewLine}");
        }
        catch (Exception) { }
    }
}
