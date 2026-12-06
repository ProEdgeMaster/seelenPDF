using System.Collections.ObjectModel;
using System.Globalization;
using Seelen.PrintSupport.Core.Settings;

namespace Seelen.PrintSupport.App;

/// <summary>The document-language choices shared by the preferences page and the document details window.</summary>
internal static class LanguageOptions
{
    /// <summary>Key of the entry that lets the user type any BCP 47 code.</summary>
    public const string Other = "other";

    public static ObservableCollection<Choice> Build()
    {
        var list = new ObservableCollection<Choice> { new("", Res.Get("LangAuto", DocumentMetadata.ResolveLanguage(null))) };
        foreach (var code in DocumentMetadata.CommonLanguages)
        {
            string name;
            try { name = CultureInfo.GetCultureInfo(code).NativeName; } catch (Exception) { name = code; }
            list.Add(new Choice(code, $"{name} · {code}"));
        }
        list.Add(new Choice(Other, Res.Get("LangOther")));
        return list;
    }

    /// <summary>Picks the entry for a saved value and returns the custom code to show, if any.</summary>
    public static (Choice Selected, string Custom) Select(IReadOnlyList<Choice> choices, string saved)
    {
        if (string.IsNullOrEmpty(saved)) return (choices[0], "");
        var known = choices.FirstOrDefault(c => c.Key == saved);
        return known is not null ? (known, "") : (choices.First(c => c.Key == Other), saved);
    }
}
