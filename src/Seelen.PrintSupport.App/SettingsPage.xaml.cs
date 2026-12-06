using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Seelen.PrintSupport.App;

public sealed partial class SettingsPage : Page
{
    private bool _dialogOpen;

    public SettingsViewModel ViewModel { get; }

    /// <summary>The custom title-bar drag region.</summary>
    public UIElement DragRegion => TitleBarRegion;

    public SettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        ViewModel.ConfirmDiscard = ConfirmDiscardAsync;
        InitializeComponent();
        // A language error lives inside the collapsed group: open it so the field to fix is visible.
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SettingsViewModel.ErrorMessage) && ViewModel.ErrorMessage == Res.Get("ErrLanguageInvalid"))
                MetadataExpander.IsExpanded = true;
        };
        Loaded += async (_, _) => await ViewModel.LoadAsync();
    }

    /// <summary>"Discard your changes?" The safe answer (keep editing) is the default and the Escape action.</summary>
    private async Task<bool> ConfirmDiscardAsync()
    {
        if (_dialogOpen || XamlRoot is null) return false;
        _dialogOpen = true;
        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = Res.Get("DiscardTitle"),
                Content = Res.Get("DiscardBody"),
                PrimaryButtonText = Res.Get("DiscardYes"),
                CloseButtonText = Res.Get("DiscardNo"),
                DefaultButton = ContentDialogButton.Close,
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        finally { _dialogOpen = false; }
    }
}
