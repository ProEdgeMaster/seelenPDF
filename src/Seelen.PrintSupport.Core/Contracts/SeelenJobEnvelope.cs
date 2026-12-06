using System.Text.Json.Serialization;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Profiles;
using Seelen.PrintSupport.Core.Workflow;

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
[JsonSerializable(typeof(PrintProfileSet))]
[JsonSerializable(typeof(OaisSidecar))]
[JsonSerializable(typeof(AuditEvent))]
[JsonSerializable(typeof(PendingJobInfo))]
internal sealed partial class SeelenJson : JsonSerializerContext;
