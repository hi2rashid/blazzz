using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Blaze.App;

/// <summary>A small message in the corner of the screen, for when the window is closed or behind others.</summary>
internal sealed class Notice : Window
{
    private const int GAP = 16;

    public Notice(string title, string text, Action open)
    {
        (Width, SizeToContent, CanResize, ShowInTaskbar, ShowActivated, Topmost, SystemDecorations) = (360, SizeToContent.Height, false, false, false, true, SystemDecorations.BorderOnly);
        Title = title;
        Background = new SolidColorBrush(Color.Parse("#1E222A"));
        Button show = new() { Content = $"Open {AppName.NAME}", Classes = { "primary" } }, close = new() { Content = "Close" };
        show.Click += (_, _) =>
        {
            Close();
            open();
        };
        close.Click += (_, _) => Close();
        Content = new Border
        {
            BorderBrush = new SolidColorBrush(Color.Parse("#FF6A00")), BorderThickness = new Thickness(1.5), Padding = new Thickness(18, 15),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock { Text = title, FontSize = 16, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = text, Classes = { "muted" }, TextWrapping = TextWrapping.Wrap },
                    new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Children = { close, show } },
                },
            },
        };
        Opened += (_, _) =>
        {
            if (Screens.Primary is { } screen)
            {
                PixelSize size = PixelSize.FromSize(ClientSize, screen.Scaling);
                Position = new PixelPoint(screen.WorkingArea.Right - size.Width - GAP, screen.WorkingArea.Bottom - size.Height - GAP);
            }
        };
    }
}
