using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Seelen.PrintSupport.Core.Diagnostics;
using Seelen.PrintSupport.Core.Settings;
using Windows.ApplicationModel;
using Windows.Storage;

namespace Seelen.PrintSupport.App;

public sealed partial class HubPage : Page
{
    private readonly Action _openAppSettings;
    private readonly Action _openProfiles;

    public UIElement DragRegion => TitleBarRegion;

    public HubPage(Action openAppSettings, Action openProfiles)
    {
        _openAppSettings = openAppSettings;
        _openProfiles = openProfiles;
        InitializeComponent();

        var v = Package.Current.Id.Version;
        VersionHeading.Text = $"Seelen Print {v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
        Loaded += (_, _) => RefreshPrinterStatus();
    }

    public async void RefreshPrinterStatus()
    {
        try
        {
            var printers = await Task.Run(VirtualPrinterInstaller.ListInstalledPrinters);
            if (printers.Count > 0)
            {
                PrinterStatusBar.Severity = InfoBarSeverity.Success;
                PrinterStatusBar.Message = Res.Get("HubPrinterReady", printers.Count);
                PrinterStatusBar.IsOpen = true;
            }
            else
            {
                PrinterStatusBar.Severity = InfoBarSeverity.Warning;
                PrinterStatusBar.Message = Res.Get("HubPrinterMissing");
                PrinterStatusBar.IsOpen = true;
            }
        }
        catch (Exception ex) { FileLog.Warn("HubPage RefreshPrinterStatus failed: " + ex.Message); }
    }

    private void OnAppOptionsClick(object sender, RoutedEventArgs e) => _openAppSettings();
    private void OnProfileOptionsClick(object sender, RoutedEventArgs e) => _openProfiles();

    private async void OnAboutClick(object sender, RoutedEventArgs e)
    {
        var v = Package.Current.Id.Version;
        var effective = new LocalSettingsStore().LoadEffective();
        var s = effective.Values;
        var logPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, "diagnostics.log");

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(new TextBlock
        {
            Text = Res.Get("HubAboutVersion", $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}"),
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = effective.HasPolicies ? Res.Get("HubAboutGpoOn") : Res.Get("HubAboutGpoOff"),
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = s.SyslogEnabled
                ? Res.Get("HubAboutSyslogOn", s.SyslogHost, s.SyslogPort)
                : Res.Get("HubAboutSyslogOff"),
            TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(new TextBlock
        {
            Text = Res.Get("HubAboutLogPath", logPath),
            TextWrapping = TextWrapping.Wrap,
            IsTextSelectionEnabled = true,
        });

        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Res.Get("HubAboutTitle"),
            Content = body,
            PrimaryButtonText = Res.Get("HubOpenLogsBtn"),
            CloseButtonText = Res.Get("CloseBtn"),
            DefaultButton = ContentDialogButton.Close,
        };

        var result = await dlg.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            try
            {
                var folder = ApplicationData.Current.LocalFolder.Path;
                Process.Start(new ProcessStartInfo("explorer.exe", folder) { UseShellExecute = true });
            }
            catch (Exception ex) { FileLog.Warn("HubPage RefreshPrinterStatus failed: " + ex.Message); }
        }
    }

    private async void OnHelpClick(object sender, RoutedEventArgs e)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = Res.Get("HubHelpTitle"),
            Content = new TextBlock
            {
                Text = Res.Get("HubHelpBody"),
                TextWrapping = TextWrapping.Wrap,
            },
            CloseButtonText = Res.Get("CloseBtn"),
            DefaultButton = ContentDialogButton.Close,
        };
        await dlg.ShowAsync();
    }
}
