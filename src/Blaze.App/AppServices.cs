using System.Diagnostics;
using System.Text;
using Blaze.Google;
using Newtonsoft.Json;

namespace Blaze.App;

internal sealed class AppSettings
{
    /// <summary>Where all the work on photos happens; null until the person has chosen it.</summary>
    public string? Folder { get; set; }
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
        History = new History(Path.Combine(_data, "history.json"));
        Settings = LoadSettings();
        if ((key ?? BuiltInKey()) is GoogleClient client)
        {
            Login = new GoogleLogin(client, _http, new TokenStore(Path.Combine(_data, "google-login")), Open);
        }
    }

    public static AppServices Default() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppName.NAME),
        // Not in Pictures or Documents: OneDrive often backs those up, which would put every photo online again.
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppName.NAME));

    public string DefaultFolder { get; }
    public string CopiesFolder => Path.Combine(Settings.Folder!, "Copies");
    public Action<string> Open { get; }
    public History History { get; }
    public AppSettings Settings { get; }
    /// <summary>Null when Blaze was built without a Google login key.</summary>
    public GoogleLogin? Login { get; }

    /// <summary>Shorter in tests.</summary>
    public Waits? Waits { get; init; }

    private string RunPath => Path.Combine(_data, "run.json");
    private string SettingsPath => Path.Combine(_data, "settings.json");
    private string ThumbnailPath(string hash) => Path.Combine(_data, "thumbnails", hash + ".jpg");

    /// <summary>For the photos that are being worked on. Also clears what a crash left behind.</summary>
    public string NewWorkFolder()
    {
        DirectoryInfo work = Directory.CreateDirectory(Path.Combine(Settings.Folder!, "Work"));
        foreach (DirectoryInfo old in work.GetDirectories("run-*").Where(d => d.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-2)))
        {
            try
            {
                old.Delete(true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }

        return work.CreateSubdirectory("run-" + Guid.NewGuid().ToString("N")).FullName;
    }

    /// <summary>Throws when photos can't or shouldn't be kept in this folder.</summary>
    public void UseFolder(string folder)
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
        Settings.Folder = folder;
        SaveSettings();
    }

    public void SaveSettings() => DurableFile.WriteAllText(SettingsPath, JsonConvert.SerializeObject(Settings, Formatting.Indented));

    public Task<GoogleAccount> AccountAsync(string accessToken, CancellationToken cancellationToken) => GoogleAccount.LoadAsync(_http, accessToken, cancellationToken);

    public PhotosPicker Picker() => new(_http, Login!.AccessTokenAsync, Open);

    public AlbumUploader Uploader(GoogleAccount account, string? albumId) =>
        new(new PhotosApi(_http, Login!.AccessTokenAsync), $"{AppName.ALBUM} {DateTime.Now:yyyy-MM-dd HH-mm}", albumId, account,
            async token => await AccountAsync(await Login.AccessTokenAsync(token), token));

    /// <summary>Null when every run has finished.</summary>
    public SavedRun? LoadRun()
    {
        try
        {
            return File.Exists(RunPath) ? JsonConvert.DeserializeObject<SavedRun>(File.ReadAllText(RunPath, Encoding.UTF8)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void SaveRun(SavedRun? run)
    {
        if (run == null)
        {
            File.Delete(RunPath);
        }
        else
        {
            DurableFile.WriteAllText(RunPath, JsonConvert.SerializeObject(run));
        }
    }

    public void SaveThumbnail(PhotoFile file)
    {
        if (file.Thumbnail != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThumbnailPath(file.Hash))!);
            File.WriteAllBytes(ThumbnailPath(file.Hash), file.Thumbnail);
        }
    }

    public byte[]? LoadThumbnail(string hash) => File.Exists(ThumbnailPath(hash)) ? File.ReadAllBytes(ThumbnailPath(hash)) : null;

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
