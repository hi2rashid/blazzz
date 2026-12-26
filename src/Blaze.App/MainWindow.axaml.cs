using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Blaze.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        TitleBar.PointerPressed += (_, e) =>
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed == false)
            {
                return;
            }

            if (e.ClickCount == 2)
            {
                ToggleMaximized();
            }
            else
            {
                BeginMoveDrag(e);
            }
        };
        Minimize.Click += (_, _) => WindowState = WindowState.Minimized;
        Maximize.Click += (_, _) => ToggleMaximized();
        CloseWindow.Click += (_, _) => Close();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel model)
            {
                model.Returned += ToFront;
                model.GooglePage.Area = () => WindowState == WindowState.Minimized || IsVisible == false ? null : GooglePage.Area;
                model.CopyText = text => Clipboard?.SetTextAsync(text) ?? Task.CompletedTask;
            }
        };
        // Google's page moves along, and stays on top of its place when the person clicks on Blazzz.
        PositionChanged += (_, _) => (DataContext as MainViewModel)?.GooglePage.Follow();
        Activated += (_, _) => (DataContext as MainViewModel)?.GooglePage.Follow();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && DataContext is MainViewModel model)
            {
                model.CloseComparisonCommand.Execute(null);
                model.CloseSettingsCommand.Execute(null);
                model.CloseHistoryCommand.Execute(null);
            }
        };
    }

    /// <summary>Closing the window doesn't end a run: it goes on next to the clock.</summary>
    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.CloseReason == WindowCloseReason.WindowClosing && DataContext is MainViewModel { IsRunning: true } model)
        {
            e.Cancel = true;
            Hide();
            model.OnHidden();
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == OffScreenMarginProperty || change.Property == WindowStateProperty)
        {
            // A maximized window without the system frame is a little larger than the screen.
            Padding = OffScreenMargin;
        }
    }

    /// <summary>Windows may refuse to give an app the focus, but not to put it on top.</summary>
    private void ToFront()
    {
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Topmost = true;
        Topmost = false;
        Activate();
    }

    private void ToggleMaximized() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
}
