using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Seelen.PrintSupport.App;

public sealed partial class SettingsPage : Page
{
    public SettingsViewModel ViewModel { get; }

    /// <summary>The custom title-bar drag region.</summary>
    public UIElement DragRegion => TitleBarRegion;

    public SettingsPage(SettingsViewModel viewModel)
    {
        ViewModel = viewModel;
        InitializeComponent();
        Loaded += async (_, _) => await ViewModel.LoadAsync();
    }
}
