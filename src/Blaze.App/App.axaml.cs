using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Blaze.App;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainViewModel model = new();
            desktop.MainWindow = new MainWindow { DataContext = model };
            desktop.MainWindow.Opened += async (_, _) => await model.StartAsync();
            desktop.Exit += (_, _) => model.Dispose();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
