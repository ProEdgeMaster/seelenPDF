using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Abstraction for presenting per-job processing progress (window now; toast/policy-driven presenters later).
/// </summary>
internal interface IProgressPresenter
{
    void ShowOrUpdate(JobProgress progress, Action onCancelRequested);
    void Close(string jobId);
    Task CloseAllAsync();
}
