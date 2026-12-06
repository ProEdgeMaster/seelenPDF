using Seelen.PrintSupport.Core.Contracts;

namespace Seelen.PrintSupport.Core.Workflow;

public enum DispatchTransport { NamedPipe, Folder, SaveAs }

public sealed record DispatchResult(DispatchTransport Transport, string Location);

public interface ISeelenWorkflowDispatcher
{
    ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct);
}
