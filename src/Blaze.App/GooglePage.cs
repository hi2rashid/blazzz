using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Avalonia;
using Avalonia.Threading;

namespace Blaze.App;

/// <summary>
/// Google's page in a small window of the person's own browser, laid over Blazzz. Google refuses its login in a
/// browser built into an app, and in their own browser people are often connected to Google already.
/// A browser that has no such windows shows a normal tab.
/// </summary>
internal sealed partial class GooglePage
{
    private const string WINDOW_CLASS = "Chrome_WidgetWin_1";
    private const uint NO_ACTIVATE = 0x10, SHOW = 0x40, ASYNC = 0x4000, WM_CLOSE = 0x10;
    private const int SW_RESTORE = 9;

    /// <summary>The program names of browsers that know --app, with how the titles of their normal windows end.</summary>
    private static readonly Dictionary<string, string> BROWSERS = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = "Chrome", ["msedge"] = "Edge", ["brave"] = "Brave", ["vivaldi"] = "Vivaldi",
    };

    private readonly Action<string> _openTab;
    private string? _url;
    private int _shown;
    private nint _window;

    public GooglePage(Action<string> openTab)
    {
        _openTab = openTab;
    }

    /// <summary>Where on the screen the page belongs; null while Blazzz itself is not visible.</summary>
    public Func<PixelRect?>? Area { get; set; }

    /// <summary>The page's own window; 0 while there is none, such as when it is a normal tab.</summary>
    public nint Window => OperatingSystem.IsWindows() && _window != 0 && IsWindow(_window) ? _window : 0;

    public void Open(string url)
    {
        Close();
        _url = url;
        if (OperatingSystem.IsWindows() && OpenWindow(url))
        {
            return;
        }

        _openTab(url);
    }

    /// <summary>For someone who closed the page or can't find it.</summary>
    public void ShowAgain()
    {
        if (_url == null)
        {
            return;
        }

        if (OperatingSystem.IsWindows() && _window != 0 && IsWindow(_window))
        {
            Follow();
            _ = SetForegroundWindow(_window);
        }
        else
        {
            Open(_url);
        }
    }

    /// <summary>Lays the page over its place in Blazzz again. Call it on the window's thread.</summary>
    public void Follow()
    {
        if (OperatingSystem.IsWindows() && _window != 0 && Area?.Invoke() is PixelRect area)
        {
            _ = SetWindowPos(_window, 0, area.X, area.Y, area.Width, area.Height, NO_ACTIVATE | SHOW | ASYNC);
        }
    }

    /// <summary>Closes the page if it has its own window. A normal tab stays: it is among the person's other tabs.</summary>
    public void Close()
    {
        _shown++;
        _url = null;
        nint window = _window;
        _window = 0;
        if (OperatingSystem.IsWindows() && window != 0 && IsWindow(window))
        {
            _ = PostMessage(window, WM_CLOSE, 0, 0);
        }
    }

    /// <summary>Whether a browser window with this title is one page without tabs. The browser's name ends all others.</summary>
    internal static bool IsPageTitle(string browser, string title) =>
        title.Length > 0 && BROWSERS.TryGetValue(browser, out string? ending) && title.EndsWith(ending, StringComparison.Ordinal) == false;

    [SupportedOSPlatform("windows")]
    private bool OpenWindow(string url)
    {
        if (DefaultBrowser() is not string exe || BROWSERS.ContainsKey(Path.GetFileNameWithoutExtension(exe)) == false
            || Uri.TryCreate(url, UriKind.Absolute, out Uri? page) == false || page.Scheme != Uri.UriSchemeHttps)
        {
            return false;
        }

        HashSet<nint> before = Windows().ToHashSet();
        _ = AllowSetForegroundWindow(-1); // else the page can open behind Blazzz
        try
        {
            ProcessStartInfo start = new(exe) { UseShellExecute = false };
            start.ArgumentList.Add("--app=" + page.AbsoluteUri);
            if (Area?.Invoke() is PixelRect area)
            {
                // Only heeded when the browser wasn't running yet; Follow does it otherwise.
                start.ArgumentList.Add($"--window-position={area.X},{area.Y}");
                start.ArgumentList.Add($"--window-size={area.Width},{area.Height}");
            }

            Process.Start(start)?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or IOException)
        {
            return false;
        }

        _ = FindAsync(_shown, Path.GetFileNameWithoutExtension(exe), before);
        return true;
    }

    [SupportedOSPlatform("windows")]
    private async Task FindAsync(int shown, string browser, HashSet<nint> before)
    {
        for (Stopwatch time = Stopwatch.StartNew(); time.Elapsed < TimeSpan.FromSeconds(20) && shown == _shown;)
        {
            nint found = await Task.Run(() => Windows().FirstOrDefault(w => before.Contains(w) == false && IsWindowVisible(w)
                && IsPageTitle(browser, Title(w)) && string.Equals(Program(w), browser, StringComparison.OrdinalIgnoreCase)));
            if (found != 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (shown == _shown)
                    {
                        _window = found;
                        _ = ShowWindowAsync(found, SW_RESTORE); // it may remember being maximized
                        Follow();
                    }
                });
                return;
            }

            await Task.Delay(100);
        }
    }

    [SupportedOSPlatform("windows")]
    private static List<nint> Windows()
    {
        List<nint> windows = new();
        for (nint window = 0; (window = FindWindowEx(0, window, WINDOW_CLASS, null)) != 0 && windows.Count < 1000;)
        {
            windows.Add(window);
        }

        return windows;
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string Title(nint window)
    {
        const int SIZE = 512;
        char* text = stackalloc char[SIZE];
        return new string(text, 0, GetWindowText(window, text, SIZE));
    }

    [SupportedOSPlatform("windows")]
    private static string? Program(nint window)
    {
        try
        {
            _ = GetWindowThreadProcessId(window, out int id);
            using Process process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null; // it has just ended
        }
    }

    [SupportedOSPlatform("windows")]
    private static unsafe string? DefaultBrowser()
    {
        const int IS_PROTOCOL = 0x1000, EXECUTABLE = 2;
        int length = 1024;
        char* path = stackalloc char[length];
        return AssocQueryString(IS_PROTOCOL, EXECUTABLE, "https", "open", path, &length) == 0 ? new string(path) : null;
    }

    [LibraryImport("shlwapi.dll", EntryPoint = "AssocQueryStringW", StringMarshalling = StringMarshalling.Utf16)]
    private static unsafe partial int AssocQueryString(int flags, int what, string association, string? extra, char* text, int* length);

    [LibraryImport("user32.dll", EntryPoint = "FindWindowExW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowEx(nint parent, nint after, string? className, string? title);

    [LibraryImport("user32.dll", EntryPoint = "GetWindowTextW")]
    private static unsafe partial int GetWindowText(nint window, char* text, int size);

    [LibraryImport("user32.dll")]
    private static partial uint GetWindowThreadProcessId(nint window, out int process);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindowVisible(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindowAsync(nint window, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(nint window);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool AllowSetForegroundWindow(int process);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "PostMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PostMessage(nint window, uint message, nint w, nint l);
}
