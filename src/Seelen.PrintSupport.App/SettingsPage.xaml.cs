using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Seelen.PrintSupport.Core.Diagnostics;

namespace Seelen.PrintSupport.App;

public sealed partial class SettingsPage : Page
{
    private bool _dialogOpen;

    public SettingsViewModel ViewModel { get; }

    /// <summary>The custom title-bar drag region.</summary>
    public UIElement DragRegion => TitleBarRegion;

    /// <summary>Host window handle so child windows (Profiles) stay above Print Preferences.</summary>
    internal nint OwnerHwnd { get; set; }

    public SettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        ViewModel.ConfirmDiscard = ConfirmDiscardAsync;
        InitializeComponent();
        Loaded += OnLoaded;
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        Unloaded += (_, _) => ViewModel.PropertyChanged -= OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SettingsViewModel.HasError) or nameof(SettingsViewModel.Watermark)
            or nameof(SettingsViewModel.WatermarkText))) return;

        var watermarkInvalid = ViewModel.HasError && ViewModel.Watermark
            && string.IsNullOrWhiteSpace(ViewModel.WatermarkText);
        WatermarkError.Visibility = watermarkInvalid ? Visibility.Visible : Visibility.Collapsed;
        if (watermarkInvalid && e.PropertyName == nameof(SettingsViewModel.HasError))
            WatermarkBox.Focus(FocusState.Programmatic);
    }

    private void OnToggleRowTapped(object sender, TappedRoutedEventArgs e)
    {
        if (IsInsideToggleSwitch(e.OriginalSource as DependencyObject)) return;

        if (ReferenceEquals(sender, AutoRouteRow) && AutoRouteSwitch.IsEnabled)
            ViewModel.AutoRoute = !ViewModel.AutoRoute;
        else if (ReferenceEquals(sender, WatermarkRow) && WatermarkSwitch.IsEnabled)
            ViewModel.Watermark = !ViewModel.Watermark;
    }

    private static bool IsInsideToggleSwitch(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ToggleSwitch) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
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
            }, OwnerHwnd);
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
