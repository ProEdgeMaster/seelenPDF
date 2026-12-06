using Microsoft.UI.Dispatching;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Workflow;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Window-based <see cref="IProgressPresenter"/> that waits <see cref="ProgressShowThreshold"/> before showing
/// <see cref="ProgressWindow"/>, updates it on the UI thread, and closes it cleanly before details/save UI opens.
/// </summary>
internal sealed class WindowProgressPresenter(DispatcherQueue ui) : IProgressPresenter
{
    public static readonly TimeSpan ProgressShowThreshold = TimeSpan.FromMilliseconds(1000);

    private sealed class JobEntry(JobProgress latest, Action onCancel)
    {
        public JobProgress Latest { get; set; } = latest;
        public Action OnCancel { get; set; } = onCancel;
        public DispatcherQueueTimer? Timer { get; set; }
        public ProgressWindow? Window { get; set; }
    }

    private readonly Dictionary<string, JobEntry> _jobs = new(StringComparer.Ordinal);

    public void ShowOrUpdate(JobProgress progress, Action onCancelRequested)
    {
        if (!ui.HasThreadAccess)
        {
            ui.TryEnqueue(() => ShowOrUpdate(progress, onCancelRequested));
            return;
        }

        if (progress.Final)
        {
            CloseOnUi(progress.JobId);
            return;
        }

        if (_jobs.TryGetValue(progress.JobId, out var entry))
        {
            entry.Latest = progress;
            entry.OnCancel = onCancelRequested;
            entry.Window?.Update(progress);
            return;
        }

        entry = new JobEntry(progress, onCancelRequested);
        _jobs[progress.JobId] = entry;

        var timer = ui.CreateTimer();
        timer.Interval = ProgressShowThreshold;
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_jobs.TryGetValue(progress.JobId, out var current) || current.Window is not null)
                return;

            try
            {
                var window = new ProgressWindow(() =>
                {
                    current.OnCancel();
                    CloseOnUi(progress.JobId);
                });
                current.Window = window;
                window.Update(current.Latest);
            }
            catch (Exception ex)
            {
                FileLog.Write("progress-ui: failed to open ProgressWindow: " + ex);
            }
        };
        entry.Timer = timer;
        timer.Start();
    }

    public void Close(string jobId)
    {
        if (!ui.HasThreadAccess)
        {
            ui.TryEnqueue(() => CloseOnUi(jobId));
            return;
        }
        CloseOnUi(jobId);
    }

    public Task CloseAllAsync()
    {
        if (ui.HasThreadAccess)
        {
            CloseAllOnUi();
            return Task.CompletedTask;
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!ui.TryEnqueue(() =>
        {
            try
            {
                CloseAllOnUi();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }))
        {
            tcs.TrySetResult();
        }
        return tcs.Task;
    }

    private void CloseOnUi(string jobId)
    {
        if (!_jobs.Remove(jobId, out var entry)) return;
        entry.Timer?.Stop();
        entry.Window?.CloseProgrammatically();
    }

    private void CloseAllOnUi()
    {
        foreach (var entry in _jobs.Values)
        {
            entry.Timer?.Stop();
            entry.Window?.CloseProgrammatically();
        }
        _jobs.Clear();
    }
}
