using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    /// <summary>The "Desktop app" client made in Google Cloud. Google does not treat its secret as confidential.</summary>
    internal sealed record GoogleClient(string Id, string Secret)
    {
        /// <summary>Reads the text of the client_secret_….json file that Google Cloud offers for download.</summary>
        public static GoogleClient Parse(string json)
        {
            JToken? installed = JObject.Parse(json)["installed"];
            string? id = (string?)installed?["client_id"];
            string? secret = (string?)installed?["client_secret"];
            return string.IsNullOrEmpty(id) || string.IsNullOrEmpty(secret)
                ? throw new InvalidDataException("This is not a client file for a desktop app. In Google Cloud, create an OAuth client of type \"Desktop app\" and download its JSON file.")
                : new GoogleClient(id, secret);
        }
    }

    internal sealed class GoogleLoginException : Exception
    {
        public GoogleLoginException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// Google sign-in for desktop apps: the person signs in on Google's page in their own browser, and Google sends
    /// the answer to a port on this PC. The app never sees the password. Only the refresh token is stored.
    /// </summary>
    internal sealed class GoogleLogin
    {
        private const string AUTH_URL = "https://accounts.google.com/o/oauth2/v2/auth";
        private const string TOKEN_URL = "https://oauth2.googleapis.com/token";

        /// <summary>See what the person chooses on Google's page, upload, and read only what this app uploaded.</summary>
        public static readonly string[] SCOPES =
        {
            "https://www.googleapis.com/auth/photospicker.mediaitems.readonly",
            "https://www.googleapis.com/auth/photoslibrary.appendonly",
            "https://www.googleapis.com/auth/photoslibrary.readonly.appcreateddata",
        };

        /// <summary>Drive's most limited permission. It shows how full the account is, and none of the person's files. Optional.</summary>
        public const string STORAGE_SCOPE = "https://www.googleapis.com/auth/drive.appdata";

        private readonly GoogleClient _client;
        private readonly HttpClient _http;
        private readonly TokenStore _store;
        private readonly Action<string> _openBrowser;
        private string? _accessToken;
        private DateTime _expiresUtc;

        public GoogleLogin(GoogleClient client, HttpClient http, TokenStore store, Action<string>? openBrowser = null)
        {
            _client = client;
            _http = http;
            _store = store;
            _openBrowser = openBrowser ?? (url => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose());
        }

        public bool IsSignedIn => _store.Load() != null;

        public async Task SignInAsync(CancellationToken cancellationToken)
        {
            string verifier = Base64Url(RandomNumberGenerator.GetBytes(48));
            string state = Base64Url(RandomNumberGenerator.GetBytes(24));
            using HttpListener listener = Listen(out string redirect);

            _openBrowser(AUTH_URL + "?" + Query(new()
            {
                ["client_id"] = _client.Id,
                ["redirect_uri"] = redirect,
                ["response_type"] = "code",
                ["scope"] = string.Join(' ', SCOPES.Append(STORAGE_SCOPE)),
                ["code_challenge"] = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
                ["code_challenge_method"] = "S256",
                ["state"] = state,
                ["access_type"] = "offline",
                ["prompt"] = "consent select_account",
            }));

            string code = await WaitForCodeAsync(listener, state, cancellationToken);
            JObject answer = await TokenAsync(new()
            {
                ["client_id"] = _client.Id,
                ["client_secret"] = _client.Secret,
                ["code"] = code,
                ["code_verifier"] = verifier,
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = redirect,
            }, cancellationToken);

            // Google lets people untick permissions on its page.
            string[] granted = ((string?)answer["scope"] ?? "").Split(' ');
            if (SCOPES.Except(granted).Any())
            {
                throw new GoogleLoginException("Not all permissions were ticked on Google's page. Connect again and tick every box.");
            }

            _store.Save((string?)answer["refresh_token"] ?? throw new GoogleLoginException("Google did not keep the connection. Connect again."));
        }

        public void SignOut()
        {
            _accessToken = null;
            _store.Clear();
        }

        /// <summary>A token that is good for at least another minute.</summary>
        public async Task<string> AccessTokenAsync(CancellationToken cancellationToken)
        {
            if (_accessToken != null && DateTime.UtcNow < _expiresUtc.AddMinutes(-1))
            {
                return _accessToken;
            }

            string refresh = _store.Load() ?? throw new GoogleLoginException("Connect Google Photos first.");
            await TokenAsync(new()
            {
                ["client_id"] = _client.Id,
                ["client_secret"] = _client.Secret,
                ["refresh_token"] = refresh,
                ["grant_type"] = "refresh_token",
            }, cancellationToken);
            return _accessToken!;
        }

        private async Task<JObject> TokenAsync(Dictionary<string, string> form, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await _http.PostAsync(TOKEN_URL, new FormUrlEncodedContent(form), cancellationToken);
            string text = await response.Content.ReadAsStringAsync(cancellationToken);
            JObject? json = null;
            try
            {
                json = JObject.Parse(text);
            }
            catch (JsonException)
            {
            }

            if (response.IsSuccessStatusCode == false || (string?)json?["access_token"] is not string token)
            {
                if ((string?)json?["error"] == "invalid_grant")
                {
                    SignOut();
                    throw new GoogleLoginException("The connection to Google Photos has expired. Connect again.");
                }

                if ((int)response.StatusCode is >= 500 or 429)
                {
                    throw new HttpRequestException("Google does not answer right now.", null, response.StatusCode); // passes by itself
                }

                throw new GoogleLoginException($"Connecting to Google Photos failed ({(int)response.StatusCode} {(string?)json?["error"]}).");
            }

            _accessToken = token;
            _expiresUtc = DateTime.UtcNow.AddSeconds((double?)json["expires_in"] ?? 0);
            return json;
        }

        private static HttpListener Listen(out string redirect)
        {
            for (int attempt = 1; ; attempt++)
            {
                TcpListener probe = new(IPAddress.Loopback, 0);
                probe.Start();
                int port = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();

                redirect = $"http://127.0.0.1:{port}/";
                HttpListener listener = new();
                listener.Prefixes.Add(redirect);
                try
                {
                    listener.Start();
                    return listener;
                }
                catch (HttpListenerException) when (attempt < 5)
                {
                    // Another program took the port in between.
                }
            }
        }

        private static async Task<string> WaitForCodeAsync(HttpListener listener, string state, CancellationToken cancellationToken)
        {
            while (true)
            {
                HttpListenerContext context = await listener.GetContextAsync().WaitAsync(cancellationToken);
                System.Collections.Specialized.NameValueCollection query = context.Request.QueryString;
                bool ours = query["state"] == state && (query["code"] ?? query["error"]) != null;
                byte[] page = Encoding.UTF8.GetBytes(ours
                    ? query["error"] == null ? "Connected. You can close this page and go back to the app." : "Not connected. Go back to the app to try again."
                    : "Not found.");
                context.Response.StatusCode = ours ? 200 : 404;
                context.Response.ContentType = "text/plain; charset=utf-8";
                await context.Response.OutputStream.WriteAsync(page, cancellationToken);
                context.Response.Close();

                if (ours == false)
                {
                    continue; // the browser's icon request, or another program trying the port
                }

                return query["code"] ?? throw new GoogleLoginException("Connecting to Google Photos was cancelled.");
            }
        }

        private static string Query(Dictionary<string, string> values) =>
            string.Join('&', values.Select(v => $"{v.Key}={Uri.EscapeDataString(v.Value)}"));

        private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>Keeps the refresh token: encrypted for the Windows user, or in a file only the user can read elsewhere.</summary>
    internal sealed class TokenStore
    {
        private readonly string _path;

        public TokenStore(string path)
        {
            _path = path;
        }

        public string? Load()
        {
            try
            {
                if (File.Exists(_path) == false)
                {
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(_path);
                return Encoding.UTF8.GetString(OperatingSystem.IsWindows() ? ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser) : bytes);
            }
            catch (CryptographicException)
            {
                return null; // from another Windows user or PC: sign in again
            }
        }

        public void Save(string token)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(token);
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            FileStreamOptions options = new() { Mode = FileMode.Create, Access = FileAccess.Write };
            if (OperatingSystem.IsWindows())
            {
                bytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            }
            else
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using FileStream file = new(_path, options);
            file.Write(bytes);
        }

        public void Clear() => File.Delete(_path);
    }
}
