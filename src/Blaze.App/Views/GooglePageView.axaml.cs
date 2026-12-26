using Avalonia;
using Avalonia.Controls;

namespace Blaze.App.Views;

public partial class GooglePageView : UserControl
{
    public GooglePageView()
    {
        InitializeComponent();
        PageArea.SizeChanged += (_, _) => (DataContext as MainViewModel)?.GooglePage.Follow();
    }

    /// <summary>Where Google's page belongs on the screen.</summary>
    internal PixelRect? Area => IsEffectivelyVisible && PageArea.Bounds is { Width: > 0, Height: > 0 } bounds
        ? new PixelRect(PageArea.PointToScreen(default), PageArea.PointToScreen(new Point(bounds.Width, bounds.Height))) : null;
}
