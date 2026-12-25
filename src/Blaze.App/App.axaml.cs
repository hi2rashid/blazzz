using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Platform;
using Avalonia.Threading;

namespace Blaze.App;

public partial class App : Application
{
    /// <summary>Set by a second start of the app, which then ends: two runs at once would do photos twice.</summary>
    internal static WaitHandle? ShowRequested { get; set; }

    private MainWindow? _window;
    private Notice? _notice;

    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            MainViewModel model = new();
            _window = new MainWindow { DataContext = model };
            desktop.MainWindow = _window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            desktop.Exit += (_, _) => model.Dispose();
            AddTrayIcon(desktop, model);
            model.Notify += Tell;
            bool started = false;
            _window.Opened += async (_, _) =>
            {
                if (started == false)
                {
                    started = true;
                    await model.StartAsync();
                }
            };
            if (ShowRequested != null)
            {
                ThreadPool.RegisterWaitForSingleObject(ShowRequested, (_, _) => Dispatcher.UIThread.Post(ShowWindow), null, Timeout.Infinite, false);
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    private void AddTrayIcon(IClassicDesktopStyleApplicationLifetime desktop, MainViewModel model)
    {
        NativeMenuItem open = new($"Open {AppName.NAME}"), quit = new("Quit (continues next time)");
        open.Click += (_, _) => ShowWindow();
        quit.Click += (_, _) => desktop.Shutdown();
        TrayIcon tray = new()
        {
            Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://Blaze/Assets/blaze.ico"))), ToolTipText = AppName.TITLE, Menu = new NativeMenu { open, quit }, IsVisible = false,
        };
        tray.Clicked += (_, _) => ShowWindow();
        TrayIcon.SetIcons(this, new TrayIcons { tray });
        void Update() => tray.IsVisible = model.IsRunning || _window!.IsVisible == false;
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.RunPercentText) or nameof(MainViewModel.IsRunning))
            {
                tray.ToolTipText = model.IsRunning ? $"{AppName.NAME}: {model.RunPercentText}" : AppName.TITLE;
                Update();
            }
        };
        _window!.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty)
            {
                Update();
            }
        };
    }

    private void ShowWindow()
    {
        _notice?.Close();
        _window!.Show();
        if (_window.WindowState == WindowState.Minimized)
        {
            _window.WindowState = WindowState.Normal;
        }

        _window.Activate();
    }

    private void Tell(string title, string text)
    {
        if (_window!.IsVisible && _window.IsActive)
        {
            return; // they see it happen
        }

        _notice?.Close();
        _notice = new Notice(title, text, ShowWindow);
        _notice.Show();
    }
}
