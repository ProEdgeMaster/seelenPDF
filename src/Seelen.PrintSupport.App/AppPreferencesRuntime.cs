using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Windows.Globalization;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Applies application-level preferences (theme, UI language, window AlwaysOnTop, log rotation)
/// across the running process and any open windows.
/// </summary>
internal static class AppPreferencesRuntime
{
    private static readonly object Gate = new();
    private static readonly List<(WeakReference<Window> Window, bool AlwaysOnTopEligible)> OpenWindows = [];

    public static void ApplyProcessPreferences(SeelenSettings? settings = null)
    {
        var s = settings ?? LoadSafe();
        FileLog.Configure(s);
        ApplyUiLanguage(s.UiLanguage);
    }

    public static void ApplyUiLanguage(string? uiLanguage)
    {
        try
        {
            ApplicationLanguages.PrimaryLanguageOverride = uiLanguage switch
            {
                "pt-PT" => "pt-PT",
                "en-US" => "en-US",
                _ => string.Empty,
            };
        }
        catch (Exception) { }
    }

    public static ElementTheme ParseTheme(string? appTheme) => appTheme switch
    {
        "Light" => ElementTheme.Light,
        "Dark" => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    public static void RegisterWindow(Window window, bool alwaysOnTopEligible, SeelenSettings? settings = null)
    {
        var s = settings ?? LoadSafe();
        ApplyToWindow(window, alwaysOnTopEligible, s);
        lock (Gate)
        {
            OpenWindows.RemoveAll(entry => !entry.Window.TryGetTarget(out var w) || ReferenceEquals(w, window));
            OpenWindows.Add((new WeakReference<Window>(window), alwaysOnTopEligible));
        }
    }

    public static void RefreshOpenWindows(SeelenSettings settings)
    {
        ApplyProcessPreferences(settings);
        List<(Window Window, bool Eligible)> snapshot = [];
        lock (Gate)
        {
            for (int i = OpenWindows.Count - 1; i >= 0; i--)
            {
                if (OpenWindows[i].Window.TryGetTarget(out var w))
                    snapshot.Add((w, OpenWindows[i].AlwaysOnTopEligible));
                else
                    OpenWindows.RemoveAt(i);
            }
        }
        foreach (var (w, eligible) in snapshot)
        {
            w.DispatcherQueue.TryEnqueue(() => ApplyToWindow(w, eligible, settings));
        }
    }

    private static void ApplyToWindow(Window window, bool alwaysOnTopEligible, SeelenSettings settings)
    {
        try
        {
            if (window.Content is FrameworkElement root)
                root.RequestedTheme = ParseTheme(settings.AppTheme);

            if (alwaysOnTopEligible && window.AppWindow.Presenter is OverlappedPresenter p)
                p.IsAlwaysOnTop = settings.AlwaysOnTop;
        }
        catch (Exception) { }
    }

    private static SeelenSettings LoadSafe()
    {
        try { return new LocalSettingsStore().Load(); }
        catch (Exception) { return new SeelenSettings(); }
    }
}
