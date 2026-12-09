using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Seelen.PrintSupport.App;

/// <summary>
/// Keeps the custom title-bar content clear of the system caption buttons. The inset comes from the
/// platform (physical pixels, DPI and language aware) instead of a hard-coded margin per page (WCAG 1.4.10, 2.4.11).
/// </summary>
internal static class TitleBarInsets
{
    private const double BreathingRoom = 8;

    public static void Apply(Window window, UIElement region)
    {
        if (region is not FrameworkElement element) return;

        void Update()
        {
            if (element.XamlRoot is null) return;
            var scale = element.XamlRoot.RasterizationScale;
            if (scale <= 0) return;
            var right = window.AppWindow.TitleBar.RightInset / scale + BreathingRoom;
            switch (region)
            {
                case StackPanel sp:
                    sp.Padding = new Thickness(sp.Padding.Left, sp.Padding.Top, right, sp.Padding.Bottom);
                    break;
                case Grid g:
                    g.Padding = new Thickness(g.Padding.Left, g.Padding.Top, right, g.Padding.Bottom);
                    break;
            }
        }

        element.Loaded += (_, _) => Update();
        window.AppWindow.Changed += (_, args) =>
        {
            if (args.DidSizeChange || args.DidPresenterChange)
                window.DispatcherQueue.TryEnqueue(Update);
        };
    }
}
