using Microsoft.Windows.ApplicationModel.Resources;

namespace Seelen.PrintSupport.App;

/// <summary>Localised strings (Strings\&lt;lang&gt;\Resources.resw). A missing key shows the key, never throws.</summary>
internal static class Res
{
    private static readonly Lazy<ResourceLoader?> Loader = new(() =>
    {
        try { return new ResourceLoader(); }
        catch (Exception) { return null; }
    });

    public static string Get(string key)
    {
        try
        {
            var s = Loader.Value?.GetString(key);
            return string.IsNullOrEmpty(s) ? key : s;
        }
        catch (Exception) { return key; }
    }

    public static string Get(string key, params object[] args) =>
        string.Format(System.Globalization.CultureInfo.CurrentCulture, Get(key), args);
}
