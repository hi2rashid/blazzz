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

    public AppServices(string dataFolder, string copiesFolder, HttpMessageHandler? network = null, Action<string>? openUrl = null, GoogleClient? key = null)
    {
        _data = Directory.CreateDirectory(dataFolder).FullName;
        CopiesFolder = copiesFolder;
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
        // Not in Pictures: OneDrive often backs that folder up, which would upload every copy.
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), AppName.NAME + " copies"));

    public string CopiesFolder { get; }
    public Action<string> Open { get; }
    public History History { get; }
    public AppSettings Settings { get; }
    /// <summary>Null when Blaze was built without a Google login key.</summary>
    public GoogleLogin? Login { get; }

    private string SettingsPath => Path.Combine(_data, "settings.json");
    private string ThumbnailPath(string hash) => Path.Combine(_data, "thumbnails", hash + ".jpg");

    public string NewTempFolder() => Directory.CreateTempSubdirectory("blaze-").FullName;

    public void SaveSettings() => DurableFile.WriteAllText(SettingsPath, JsonConvert.SerializeObject(Settings, Formatting.Indented));

    public Task<GoogleAccount> AccountAsync(string accessToken, CancellationToken cancellationToken) => GoogleAccount.LoadAsync(_http, accessToken, cancellationToken);

    public PhotosPicker Picker() => new(_http, Login!.AccessTokenAsync, Open);

    public IUploader Uploader(GoogleAccount account) =>
        new AlbumUploader(new PhotosApi(_http, Login!.AccessTokenAsync), $"{AppName.ALBUM} {DateTime.Now:yyyy-MM-dd HH-mm}", account);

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
