using System.Diagnostics;
using System.Text;
using Blaze.Google;
using Newtonsoft.Json;

namespace Blaze.App;

internal sealed class AppSettings
{
    public int BatchSize { get; set; } = 10;
    public string Quality { get; set; } = QualityPreset.Optimal.Name;
}

/// <summary>Folders, settings and the Google connection. Tests give their own folders and their own "Google".</summary>
internal sealed class AppServices
{
    private readonly string _data;
    private readonly HttpClient _http;

    public AppServices(string dataFolder, string copiesFolder, HttpMessageHandler? network = null, Action<string>? openUrl = null)
    {
        _data = Directory.CreateDirectory(dataFolder).FullName;
        CopiesFolder = copiesFolder;
        _http = new HttpClient(network ?? new HttpClientHandler()) { Timeout = TimeSpan.FromMinutes(10) };
        Open = openUrl ?? (target => Process.Start(new ProcessStartInfo(target) { UseShellExecute = true })?.Dispose());
        History = new History(Path.Combine(_data, "history.json"));
        Settings = LoadSettings();
        LoadLogin();
    }

    public static AppServices Default() => new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Blaze"),
        // Not in Pictures: OneDrive often backs that folder up, which would upload every copy.
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Blaze copies"));

    public string CopiesFolder { get; }
    public Action<string> Open { get; }
    public History History { get; }
    public AppSettings Settings { get; }
    /// <summary>Null until the person has added their Google login key.</summary>
    public GoogleLogin? Login { get; private set; }

    private string KeyPath => Path.Combine(_data, "google-login-key.json");
    private string SettingsPath => Path.Combine(_data, "settings.json");
    private string ThumbnailPath(string hash) => Path.Combine(_data, "thumbnails", hash + ".jpg");

    public string NewTempFolder() => Directory.CreateTempSubdirectory("blaze-").FullName;

    public void SaveSettings() => DurableFile.WriteAllText(SettingsPath, JsonConvert.SerializeObject(Settings, Formatting.Indented));

    /// <summary>Checks the key file from Google Cloud and keeps a copy in the app's own folder.</summary>
    public void UseKey(string path)
    {
        GoogleClient.Load(path);
        Login?.SignOut();
        File.Copy(path, KeyPath, true);
        LoadLogin();
    }

    public Task<GoogleAccount> AccountAsync(string accessToken, CancellationToken cancellationToken) => GoogleAccount.LoadAsync(_http, accessToken, cancellationToken);

    public IUploader Uploader(GoogleAccount account) =>
        new AlbumUploader(new PhotosApi(_http, Login!.AccessTokenAsync), $"Blaze_Shrunk {DateTime.Now:yyyy-MM-dd HH-mm}", account);

    public void SaveThumbnail(PhotoFile file)
    {
        if (file.Thumbnail != null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(ThumbnailPath(file.Hash))!);
            File.WriteAllBytes(ThumbnailPath(file.Hash), file.Thumbnail);
        }
    }

    public byte[]? LoadThumbnail(string hash) => File.Exists(ThumbnailPath(hash)) ? File.ReadAllBytes(ThumbnailPath(hash)) : null;

    private void LoadLogin()
    {
        try
        {
            Login = File.Exists(KeyPath) ? new GoogleLogin(GoogleClient.Load(KeyPath), _http, new TokenStore(Path.Combine(_data, "google-login")), Open) : null;
        }
        catch (Exception e) when (e is JsonException or InvalidDataException)
        {
            Login = null;
        }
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
