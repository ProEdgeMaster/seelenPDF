using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Seelen.PrintSupport.Core.Workflow;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Seelen.PrintSupport.App;

/// <summary>
/// "Save as" dialog. It is owned by the settings window when that is visible; otherwise by a short-lived
/// invisible window so nothing extra appears on screen. The picker always runs on the UI thread.
/// </summary>
internal sealed class SaveFilePrompter(DispatcherQueue ui, Func<Window?> visibleWindow) : ISaveLocationPrompter, IDetailsPrompter
{
    public async ValueTask<DocumentDetails?> PromptDetailsAsync(DocumentDetails suggested, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<DocumentDetails?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));
        if (!ui.TryEnqueue(async () =>
        {
            try { tcs.TrySetResult(await new DocumentDetailsWindow(suggested, ct).Result); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
            throw new InvalidOperationException("The UI thread is not accepting work.");
        return await tcs.Task.ConfigureAwait(false);
    }

    public async ValueTask<SaveDestination?> PromptAsync(string suggestedFileName, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<SaveDestination?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reg = ct.Register(() => tcs.TrySetCanceled(ct));

        if (!ui.TryEnqueue(async () =>
        {
            try
            {
                var dest = await PickOnUiThreadAsync(suggestedFileName);
                if (!tcs.TrySetResult(dest) && dest is not null)
                    await dest.Stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }))
            throw new InvalidOperationException("The UI thread is not accepting work.");

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task<SaveDestination?> PickOnUiThreadAsync(string suggestedFileName)
    {
        var owner = visibleWindow();
        Window? temp = null;
        if (owner is null)
        {
            temp = HiddenOwnerWindow.Create();
            owner = temp;
        }
        else if (owner is SettingsWindow sw)
        {
            sw.ActivateForeground();
        }

        try
        {
            var picker = new FileSavePicker
            {
                SuggestedStartLocation = PickerLocationId.DocumentsLibrary,
                SuggestedFileName = suggestedFileName,
                DefaultFileExtension = ".pdf",
            };
            picker.FileTypeChoices.Add("PDF", [".pdf"]);
            InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));

            var file = await picker.PickSaveFileAsync();
            if (file is null) return null;
            var stream = await file.OpenStreamForWriteAsync();
            return new SaveDestination(stream, file.Path);
        }
        finally
        {
            temp?.Close();
        }
    }
}
