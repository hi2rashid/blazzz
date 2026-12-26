using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Blaze.App;

/// <summary>What a long run needs from Windows. Does nothing on other systems.</summary>
internal static partial class Desktop
{
    private const uint ES_CONTINUOUS = 0x80000000, ES_SYSTEM_REQUIRED = 1;
    private const string RUN_ONCE = @"Software\Microsoft\Windows\CurrentVersion\RunOnce";

    /// <summary>Keeps the PC from falling asleep by itself; the screen may still turn off. Call it on the window's thread.</summary>
    public static void StayAwake(bool on)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetThreadExecutionState(on ? ES_CONTINUOUS | ES_SYSTEM_REQUIRED : ES_CONTINUOUS);
        }
    }

    /// <summary>Opens the app once when the person logs in to Windows again, because a run isn't finished.</summary>
    public static void OpenAfterRestart(bool on)
    {
        if (OperatingSystem.IsWindows())
        {
            SetRunOnce(on);
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SetRunOnce(bool on)
    {
        try
        {
            using RegistryKey key = Registry.CurrentUser.CreateSubKey(RUN_ONCE);
            if (on && Environment.ProcessPath is string path)
            {
                key.SetValue(AppName.NAME, $"\"{path}\"");
            }
            else
            {
                key.DeleteValue(AppName.NAME, false);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            // Then the person opens the app, and it goes on from there.
        }
    }

    /// <summary>Where browsers save downloads, unless the person changed that in the browser.</summary>
    public static string Downloads()
    {
        if (OperatingSystem.IsWindows() && SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out nint text) == 0)
        {
            string? path = Marshal.PtrToStringUni(text);
            Marshal.FreeCoTaskMem(text);
            if (string.IsNullOrEmpty(path) == false)
            {
                return path;
            }
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    [LibraryImport("shell32.dll")]
    private static partial int SHGetKnownFolderPath(in Guid folder, uint flags, nint user, out nint path);

    [LibraryImport("kernel32.dll")]
    private static partial uint SetThreadExecutionState(uint flags);
}
