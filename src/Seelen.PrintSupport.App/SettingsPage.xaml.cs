using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Seelen.PrintSupport.Core.Diagnostics;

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
        Loaded += OnLoaded;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Unloaded += (_, _) => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    /// <summary>
    /// Shows the validation message next to the field that caused it and moves focus there,
    /// so keyboard and screen-reader users land on the problem (WCAG 3.3.1, 3.3.3, 2.4.3).
    /// </summary>
    private void OnViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SettingsViewModel.HasError) or nameof(SettingsViewModel.Watermark)
            or nameof(SettingsViewModel.WatermarkText))) return;

        var watermarkInvalid = ViewModel.HasError && ViewModel.Watermark
            && string.IsNullOrWhiteSpace(ViewModel.WatermarkText);
        WatermarkError.Visibility = watermarkInvalid ? Visibility.Visible : Visibility.Collapsed;
        if (watermarkInvalid && e.PropertyName == nameof(SettingsViewModel.HasError))
            WatermarkBox.Focus(FocusState.Programmatic);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            await ViewModel.LoadAsync();
        }
        catch (Exception ex)
        {
            FileLog.Error("SettingsPage Load failed: " + ex);
        }
    }

    private ProfilesWindow? _profilesWindow;

    private void OnOpenProfiles(object sender, RoutedEventArgs e)
    {
        if (_profilesWindow is null)
            _profilesWindow = new ProfilesWindow(() =>
            {
                _profilesWindow = null;
                ViewModel.ReloadProfiles();
            });
        _profilesWindow.ShowAndActivate();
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
