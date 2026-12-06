using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Seelen.PrintSupport.App;

public sealed partial class AppOptionsPage : Page
{
    private bool _dialogOpen;

    public AppOptionsViewModel ViewModel { get; }
    public UIElement DragRegion => TitleBarRegion;

    public AppOptionsPage(AppOptionsViewModel viewModel)
    {
        ViewModel = viewModel;
        DataContext = viewModel;
        ViewModel.ConfirmDiscard = ConfirmDiscardAsync;
        InitializeComponent();
        Loaded += (_, _) => ViewModel.Load();
    }

    private void OnRemoveNamedPrinter(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: InstalledPrinterItem item })
            ViewModel.RemoveNamedVirtualPrinterCommand.Execute(item);
    }

    private async Task<bool> ConfirmDiscardAsync()
    {
        if (_dialogOpen) return false;
        _dialogOpen = true;
        try
        {
            var dlg = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Res.Get("DiscardTitle"),
                Content = Res.Get("DiscardBody"),
                PrimaryButtonText = Res.Get("DiscardButton"),
                CloseButtonText = Res.Get("KeepEditingButton"),
                DefaultButton = ContentDialogButton.Close,
            };
            return await dlg.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { _dialogOpen = false; }
    }
}
