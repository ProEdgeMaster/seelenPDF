using System.Diagnostics;
using System.Runtime.InteropServices.WindowsRuntime;
using Seelen.PrintSupport.Core.Diagnostics;
using Windows.Devices.Printers;

namespace Seelen.PrintSupport.Core.Ipp;

public sealed record MediaSizeInfo(int XHundredthsMm, int YHundredthsMm, string? Type, string? Source);

public sealed record SupplyInfo(string Description, string Type, int? LevelPercent, string Colorant);

public enum PrinterStateKind { Unknown = 0, Idle = 3, Processing = 4, Stopped = 5 }

public sealed record IppSnapshot(
    IReadOnlyList<string> SidesSupported,
    string? SidesDefault,
    IReadOnlyList<int> FinishingsSupported,
    IReadOnlyList<int> PrintQualitySupported,
    int? PrintQualityDefault,
    string? DocumentFormatDefault,
    IReadOnlyList<string> DocumentFormatsSupported,
    IReadOnlyList<MediaSizeInfo> MediaDatabase,
    IReadOnlyList<MediaSizeInfo> MediaReady,
    PrinterStateKind State,
    IReadOnlyList<string> StateReasons,
    IReadOnlyList<SupplyInfo> Supplies)
{
    public static IppSnapshot Empty { get; } = new([], null, [], [], null, null, [], [], [],
        PrinterStateKind.Unknown, [], []);
}

public sealed record IppDefaults(
    string? Sides = null,
    int? PrintQuality = null,
    IReadOnlyList<int>? Finishings = null,
    string? DocumentFormat = null,
    MediaSizeInfo? Media = null);

public sealed record IppWriteOutcome(bool Succeeded, IReadOnlyList<string> Errors);

public interface IIppAttributeService
{
    Task<IppSnapshot> ReadSnapshotAsync(IppPrintDevice device, CancellationToken ct);
    Task<IppWriteOutcome> WriteDefaultsAsync(IppPrintDevice device, IppDefaults defaults, CancellationToken ct);
}

public sealed class IppAttributeService(TimeSpan? timeout = null) : IIppAttributeService
{
    private readonly TimeSpan _timeout = timeout ?? TimeSpan.FromSeconds(15);

    private static readonly string[] SnapshotKeys =
    [
        "sides-supported", "sides-default",
        "finishings-supported",
        "print-quality-supported", "print-quality-default",
        "document-format-default", "document-format-supported",
        "media-col-database", "media-col-ready",
        "printer-state", "printer-state-reasons",
        "printer-supply", "printer-supply-description",
    ];

    public async Task<IppSnapshot> ReadSnapshotAsync(IppPrintDevice device, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        var sw = Stopwatch.StartNew();
        // GetPrinterAttributes is a blocking network call; keep it off the caller's thread and bound it.
        var raw = await Task.Run(() => device.GetPrinterAttributes(SnapshotKeys), ct)
                            .WaitAsync(_timeout, ct).ConfigureAwait(false);
        SeelenPsaEventSource.Log.IppRead(device.PrinterName, raw.Count, sw.ElapsedMilliseconds);

        var descriptions = Strings(raw, "printer-supply-description");
        var supplies = ParseSupplies(raw, descriptions);

        return new IppSnapshot(
            SidesSupported: Keywords(raw, "sides-supported"),
            SidesDefault: Keywords(raw, "sides-default").FirstOrDefault(),
            FinishingsSupported: Enums(raw, "finishings-supported"),
            PrintQualitySupported: Enums(raw, "print-quality-supported"),
            PrintQualityDefault: Enums(raw, "print-quality-default") is { Count: > 0 } q ? q[0] : null,
            DocumentFormatDefault: MimeTypes(raw, "document-format-default").FirstOrDefault(),
            DocumentFormatsSupported: MimeTypes(raw, "document-format-supported"),
            MediaDatabase: ParseMedia(raw, "media-col-database"),
            MediaReady: ParseMedia(raw, "media-col-ready"),
            State: Enums(raw, "printer-state") is { Count: > 0 } s && Enum.IsDefined((PrinterStateKind)s[0])
                ? (PrinterStateKind)s[0] : PrinterStateKind.Unknown,
            StateReasons: Keywords(raw, "printer-state-reasons"),
            Supplies: supplies);
    }

    public async Task<IppWriteOutcome> WriteDefaultsAsync(IppPrintDevice device, IppDefaults defaults, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(defaults);

        var changes = new Dictionary<string, IppAttributeValue>();
        if (defaults.Sides is { Length: > 0 } sides)
            changes["sides-default"] = IppAttributeValue.CreateKeyword(sides);
        if (defaults.PrintQuality is { } quality)
            changes["print-quality-default"] = IppAttributeValue.CreateEnum(quality);
        if (defaults.Finishings is { Count: > 0 } fin)
            changes["finishings-default"] = IppAttributeValue.CreateEnumArray(fin);
        if (defaults.DocumentFormat is { Length: > 0 } fmt)
            changes["document-format-default"] = IppAttributeValue.CreateMimeMedia(fmt);
        if (defaults.Media is { } m)
        {
            var size = IppAttributeValue.CreateCollection(new Dictionary<string, IppAttributeValue>
            {
                ["x-dimension"] = IppAttributeValue.CreateInteger(m.XHundredthsMm),
                ["y-dimension"] = IppAttributeValue.CreateInteger(m.YHundredthsMm),
            });
            changes["media-col-default"] = IppAttributeValue.CreateCollection(
                new Dictionary<string, IppAttributeValue> { ["media-size"] = size });
        }
        if (changes.Count == 0) return new IppWriteOutcome(true, []);

        IppSetAttributesResult result;
        try
        {
            result = await Task.Run(() => device.SetPrinterAttributes(changes), ct)
                               .WaitAsync(_timeout, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.IppWrite(device.PrinterName, false, ex.Message);
            return new IppWriteOutcome(false, [ex.Message]);
        }

        var errors = new List<string>();
        if (!result.Succeeded)
        {
            foreach (var (name, error) in result.AttributeErrors)
                errors.Add($"{name}: {error.Reason}");
            if (errors.Count == 0) errors.Add("SetPrinterAttributes failed without attribute errors.");
        }
        SeelenPsaEventSource.Log.IppWrite(device.PrinterName, result.Succeeded, string.Join("; ", errors));
        return new IppWriteOutcome(result.Succeeded, errors);
    }

    // ---- attribute decoding helpers ----
    private static IppAttributeValue? Get(IDictionary<string, IppAttributeValue> raw, string key)
        => raw.TryGetValue(key, out var v) ? v : null;

    private static List<string> Keywords(IDictionary<string, IppAttributeValue> raw, string key)
        => Get(raw, key) is { Kind: IppAttributeValueKind.Keyword } v ? [.. v.GetKeywordArray()] : [];

    private static List<string> Strings(IDictionary<string, IppAttributeValue> raw, string key) =>
        Get(raw, key) switch
        {
            { Kind: IppAttributeValueKind.TextWithoutLanguage } v => [.. v.GetTextWithoutLanguageArray()],
            { Kind: IppAttributeValueKind.Keyword } v => [.. v.GetKeywordArray()],
            _ => [],
        };

    private static List<string> MimeTypes(IDictionary<string, IppAttributeValue> raw, string key)
        => Get(raw, key) is { Kind: IppAttributeValueKind.MimeMediaType } v ? [.. v.GetMimeMediaTypeArray()] : [];

    private static List<int> Enums(IDictionary<string, IppAttributeValue> raw, string key) =>
        Get(raw, key) switch
        {
            { Kind: IppAttributeValueKind.Enum } v => [.. v.GetEnumArray()],
            { Kind: IppAttributeValueKind.Integer } v => [.. v.GetIntegerArray()],
            _ => [],
        };

    private static List<MediaSizeInfo> ParseMedia(IDictionary<string, IppAttributeValue> raw, string key)
    {
        var result = new List<MediaSizeInfo>();
        if (Get(raw, key) is not { Kind: IppAttributeValueKind.Collection } v) return result;
        foreach (var col in v.GetCollectionArray())
        {
            if (!col.TryGetValue("media-size", out var sizeVal) ||
                sizeVal.Kind != IppAttributeValueKind.Collection) continue;
            var size = sizeVal.GetCollectionArray().FirstOrDefault();
            if (size is null) continue;
            int? x = size.TryGetValue("x-dimension", out var xv) && xv.GetIntegerArray() is { Count: > 0 } xs ? xs[0] : null;
            int? y = size.TryGetValue("y-dimension", out var yv) && yv.GetIntegerArray() is { Count: > 0 } ys ? ys[0] : null;
            if (x is null || y is null) continue; // range-valued sizes are skipped
            string? type = col.TryGetValue("media-type", out var tv) && tv.Kind == IppAttributeValueKind.Keyword
                ? tv.GetKeywordArray().FirstOrDefault() : null;
            string? source = col.TryGetValue("media-source", out var sv) && sv.Kind == IppAttributeValueKind.Keyword
                ? sv.GetKeywordArray().FirstOrDefault() : null;
            result.Add(new MediaSizeInfo(x.Value, y.Value, type, source));
        }
        return result;
    }

    // printer-supply is octetString "type=toner;level=50;colorant-name=black;..."
    private static List<SupplyInfo> ParseSupplies(IDictionary<string, IppAttributeValue> raw, List<string> descriptions)
    {
        var result = new List<SupplyInfo>();
        if (Get(raw, "printer-supply") is not { Kind: IppAttributeValueKind.OctetString } v) return result;
        int i = 0;
        foreach (var buffer in v.GetOctetStringArray())
        {
            var text = System.Text.Encoding.UTF8.GetString(buffer.ToArray());
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var part in text.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0) map[part[..eq]] = part[(eq + 1)..].Trim('"');
            }
            int? level = map.TryGetValue("level", out var l) && int.TryParse(l, out var n) && n is >= 0 and <= 100 ? n : null;
            result.Add(new SupplyInfo(
                Description: i < descriptions.Count ? descriptions[i] : $"Supply {i + 1}",
                Type: map.GetValueOrDefault("type", "unknown"),
                LevelPercent: level,
                Colorant: map.GetValueOrDefault("colorant-name", "")));
            i++;
        }
        return result;
    }
}
