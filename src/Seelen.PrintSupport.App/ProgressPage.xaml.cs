using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Seelen.PrintSupport.Core.Workflow;
using Windows.System;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Displays honest per-stage processing progress and an always-visible Cancel button.
/// </summary>
internal sealed partial class ProgressPage : Page
{
    private readonly Action _onCancel;
    private ProgressStage? _lastAnnouncedStage;
    private int _lastStageIndex;

    public ProgressPage(Action onCancel)
    {
        _onCancel = onCancel;
        InitializeComponent();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                _onCancel();
                e.Handled = true;
            }
        };
        Loaded += (_, _) => CancelButton.Focus(FocusState.Programmatic);
    }

    public UIElement DragRegion => TitleBarRegion;

    public void Update(JobProgress progress)
    {
        var stageName = Res.Get(progress.Stage switch
        {
            ProgressStage.Receiving => "ProgressStageReceiving",
            ProgressStage.Converting => "ProgressStageConverting",
            ProgressStage.Ocr => "ProgressStageOcr",
            ProgressStage.Archiving => "ProgressStageArchiving",
            ProgressStage.Metadata => "ProgressStageMetadata",
            _ => "ProgressStageReceiving"
        });

        StageText.Text = string.Format(
            Res.Get("ProgressStageFormat"),
            progress.StageIndex,
            progress.StageCount,
            stageName);

        if (_lastAnnouncedStage != progress.Stage || _lastStageIndex != progress.StageIndex)
        {
            _lastAnnouncedStage = progress.Stage;
            _lastStageIndex = progress.StageIndex;
            FrameworkElementAutomationPeer.FromElement(StageText)
                ?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }

        if (progress.Fraction is double fraction)
        {
            ProgressIndicator.IsIndeterminate = false;
            ProgressIndicator.Value = Math.Clamp(fraction * 100.0, 0.0, 100.0);
            WaitHintText.Visibility = Visibility.Collapsed;
        }
        else
        {
            ProgressIndicator.IsIndeterminate = true;
            ProgressIndicator.Value = 0;
            WaitHintText.Visibility = Visibility.Visible;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => _onCancel();
}
