using System.Text.Json.Serialization;

namespace Seelen.PrintSupport.Core.Contracts;

public sealed record SeelenRouting(bool AutoRoute, bool PdfA, bool SilentExport, bool Watermark, string? WatermarkText);

public sealed record SeelenJobEnvelope(
    int ProtocolVersion,
    string JobId,
    string? Title,
    string? SourceApp,
    string? PrinterName,
    string ContentType,
    long PayloadLength,
    string PayloadSha256,
    DateTimeOffset CreatedUtc,
    SeelenRouting Routing)
{
    public const int CurrentProtocolVersion = 1;
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(SeelenJobEnvelope))]
internal sealed partial class SeelenJson : JsonSerializerContext;
