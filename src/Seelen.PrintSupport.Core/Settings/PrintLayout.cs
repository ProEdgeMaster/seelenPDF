namespace Seelen.PrintSupport.Core.Settings;

/// <summary>Layout choices the virtual printer declares in its PDC: resolution and sides.</summary>
public sealed record PrintLayout(int? ResolutionDpi, string? Sides, bool? Grayscale = null);

public static class PrintLayoutOptions
{
    public const int DefaultResolutionDpi = 300;
    public const string DefaultSides = "one-sided";

    public static IReadOnlyList<int> ResolutionsDpi { get; } = [150, 300, 600];
    public static IReadOnlyList<string> SidesKeys { get; } = ["one-sided", "two-sided-long-edge", "two-sided-short-edge"];

    public static int NormalizeResolution(int dpi) => ResolutionsDpi.Contains(dpi) ? dpi : DefaultResolutionDpi;
    public static string NormalizeSides(string? key) => key is not null && SidesKeys.Contains(key) ? key : DefaultSides;
}
