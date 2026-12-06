using Seelen.PrintSupport.Core.Contracts;
using Seelen.PrintSupport.Core.Diagnostics;

namespace Seelen.PrintSupport.Core.Workflow;

public sealed class ResilientSeelenDispatcher(ISeelenWorkflowDispatcher primary, ISeelenWorkflowDispatcher fallback)
    : ISeelenWorkflowDispatcher
{
    public async ValueTask<DispatchResult> DispatchAsync(SeelenJobEnvelope envelope, StagedPayload payload, CancellationToken ct)
    {
        try
        {
            return await primary.DispatchAsync(envelope, payload, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SeelenPsaEventSource.Log.IpcFallback(ex.GetType().Name);
            return await fallback.DispatchAsync(envelope, payload, ct).ConfigureAwait(false);
        }
    }
}
