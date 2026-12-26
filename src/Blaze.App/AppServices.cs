using System.Diagnostics;
using System.Text;
using Blaze.Google;
using Newtonsoft.Json;

namespace Blaze.App;

internal sealed class AppSettings
{
    /// <summary>Where all the work on photos happens; null until the person has chosen it.</summary>
    public string? Folder { get; set; }
    /// <summary>Where the person keeps the originals that come from Google; null = nowhere.</summary>
    public string? KeepFolder { get; set; }
    /// <summary>The person has read what "Select all for me" does.</summary>
    public bool KnowsSelectAll { get; set; }
    public int BatchSize { get; set; } = 10;
    public string Quality { get; set; } = QualityPreset.Optimal.Name;
}

/// <summary>Folders, settings and the Google connection. Tests give their own folders and their own "Google".</summary>
internal sealed class AppServices
{
    private readonly string _data;
    private readonly HttpClient _http;

    public AppServices(string dataFolder, string defaultFolder, HttpMessageHandler? network = null, Action<string>? openUrl = null, GoogleClient? key = null)
    {
        _data = Directory.CreateDirectory(dataFolder).FullName;
        DefaultFolder = defaultFolder;
        _http = new HttpClient(network ?? new HttpClientHandler()) { Timeout = TimeSpan.FromMinutes(10) };
        Open = openUrl ?? (target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose());
        GooglePage = new GooglePage(Open);
        Settings = LoadSettings();
        History = new History(Path.Combine(_data, "history.db"), Settings.Folder == null ? null : BackupPath);
        OldHistory.TakeOver(_data, History);
        CleanWork();
        if ((key ?? BuiltInKey()) is GoogleClient client)
        {
            Login = new GoogleLogin(client, _http, new TokenStore(Path.Combine(_data, "google-login")), GooglePage.Open);
        }
    }

    public static AppServices Default() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName.NAME),
        // Not in Pictures or Documents: OneDrive often backs those up, which would put every photo online again.
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppName.NAME));

    public string DefaultFolder { get; }
    public string CopiesFolder => Path.Combine(Settings.Folder!, "Copies");
    public Action<string> Open { get; }
    /// <summary>Connecting and choosing photos.</summary>
    public GooglePage GooglePage { get; }
    public History History { get; }
    public AppSettings Settings { get; }
    /// <summary>Null when Blaze was built without a Google login key.</summary>
    public GoogleLogin? Login { get; }

    /// <summary>Null when the photos on Google's page can't be clicked for the person.</summary>
    public Func<GooglePage, IPhotoGrid?> PhotoGrid { get; init; } = page => OperatingSystem.IsWindows() && page.Window != 0 ? new WindowsPhotoGrid(page.Window) : null;
    public TimeSpan SelectStep { get; init; } = TimeSpan.FromMilliseconds(400);

    /// <summary>Where the browser puts an album.</summary>
    public string DownloadsFolder { get; init; } = Desktop.Downloads();
    public TimeSpan DownloadsPause { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Shorter in tests.</summary>
    public RunOptions RunOptions { get; init; } = new();

    private string BackupPath => Path.Combine(Settings.Folder!, "Backup", "blazzz-history.db");
    private string WorkPath => Path.Combine(Settings.Folder!, "Work");
    private string SettingsPath => Path.Combine(_data, "settings.json");

    /// <summary>A new folder for photos that are being worked on.</summary>
    public string NewWorkFolder(string kind) => Directory.CreateDirectory(Path.Combine(WorkPath, kind + "-" + Guid.NewGuid().ToString("N"))).FullName;

    /// <summary>Clears what a crash left behind, except what the unfinished run goes on with.</summary>
    private void CleanWork()
    {
        if (Settings.Folder == null || Directory.Exists(WorkPath) == false)
        {
            return;
        }

        string? needed = History.OpenRun()?.WorkFolder;
        foreach (string old in new[] { "run-*", "view-*" }.SelectMany(kind => Directory.GetDirectories(WorkPath, kind)).Where(d => d != needed))
        {
            Delete(old);
        }
    }

    public static void Delete(string? folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A photo is still being read; the next start clears it.
        }
    }

    /// <summary>A copy of the history in the person's own folder: once a day, and after every run.</summary>
    public void BackUp(bool now)
    {
        if (Settings.Folder == null || (now == false && File.Exists(BackupPath) && File.GetLastWriteTimeUtc(BackupPath) > DateTime.UtcNow.AddDays(-1)))
        {
            return;
        }

        try
        {
            History.Backup(BackupPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            // The history itself is fine; the next one is tried again.
        }
    }

    /// <summary>Null turns it off. Throws when originals can't or shouldn't be kept in this folder.</summary>
    public void KeepOriginals(string? folder)
    {
        Settings.KeepFolder = folder == null ? null : Checked(folder);
        SaveSettings();
    }

    /// <summary>Throws when photos can't or shouldn't be kept in this folder.</summary>
    public void UseFolder(string folder)
    {
        Settings.Folder = Checked(folder);
        SaveSettings();
    }

    private static string Checked(string folder)
    {
        folder = Path.GetFullPath(folder);
        foreach (string? cloud in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(Environment.GetEnvironmentVariable))
        {
            if (string.IsNullOrEmpty(cloud) == false && (folder + Path.DirectorySeparatorChar).StartsWith(cloud.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("This folder is inside OneDrive, which would put your photos online. Choose another one.");
            }
        }

        Directory.CreateDirectory(folder);
        string test = Path.Combine(folder, Guid.NewGuid().ToString("N"));
        File.WriteAllText(test, "");
        File.Delete(test);
        return folder;
    }

    public void SaveSettings() => DurableFile.WriteAllText(SettingsPath, JsonConvert.SerializeObject(Settings, Formatting.Indented));

    public Task<GoogleAccount> AccountAsync(string accessToken, CancellationToken cancellationToken) => GoogleAccount.LoadAsync(_http, accessToken, cancellationToken);

    public PhotosPicker Picker() => new(_http, Login!.AccessTokenAsync, GooglePage.Open);

    /// <param name="original">The name of the album that the photos come from; null when they come from several places.</param>
    public AlbumUploader Uploader(GoogleAccount account, string? original, string? albumId, Action<string> albumCreated) =>
        new(new PhotosApi(_http, Login!.AccessTokenAsync), original == null ? $"{AppName.ALBUM} {DateTime.Now:yyyy-MM-dd HH-mm}" : $"{original} ({AppName.NAME})", albumId, albumCreated, account,
            async token => await AccountAsync(await Login.AccessTokenAsync(token), token));

    /// <summary>google-login-key.json from the top folder of the source, put into the program when it is built.</summary>
    private static GoogleClient? BuiltInKey()
    {
        using Stream? stream = typeof(AppServices).Assembly.GetManifestResourceStream("google-login-key");
        if (stream == null)
        {
            return null;
        }

        using StreamReader reader = new(stream);
        return GoogleClient.Parse(reader.ReadToEnd());
    }

    private AppSettings LoadSettings()
    {
        try
        {
            return File.Exists(SettingsPath) ? JsonConvert.DeserializeObject<AppSettings>(File.ReadAllText(SettingsPath, Encoding.UTF8)) ?? new() : new();
        }
        catch (JsonException)
        {
            return new();
        }
    }
}
