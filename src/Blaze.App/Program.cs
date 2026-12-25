using Avalonia;

namespace Blaze.App;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (OperatingSystem.IsWindows() == false)
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }

        using EventWaitHandle show = new(false, EventResetMode.AutoReset, @"Local\" + AppName.NAME + ".Show", out bool isFirst);
        if (isFirst == false)
        {
            show.Set();
            return 0;
        }

        App.ShowRequested = show;
        return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>().UsePlatformDetect().WithInterFont().LogToTrace();
}
