using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    internal sealed record UploadedPhoto(string Id, string? Link);

    internal sealed class PhotosApiException : Exception
    {
        public PhotosApiException(string message) : base(message)
        {
        }
    }

    /// <summary>
    /// The official Google Photos Library API: makes albums and uploads into them. It can't read, change or delete
    /// photos this app did not upload. Google asks for one write at a time per person, so callers must not run
    /// uploads in parallel.
    /// </summary>
    internal sealed class PhotosApi
    {
        private const string API = "https://photoslibrary.googleapis.com/v1/";
        private const int MAX_ATTEMPTS = 5;

        private readonly HttpClient _http;
        private readonly Func<CancellationToken, Task<string>> _accessToken;
        private readonly TimeSpan _firstWait;

        public PhotosApi(HttpClient http, Func<CancellationToken, Task<string>> accessToken, TimeSpan? firstWait = null)
        {
            _http = http;
            _accessToken = accessToken;
            _firstWait = firstWait ?? TimeSpan.FromSeconds(30); // what Google asks for after "too many requests"
        }

        public async Task<string> CreateAlbumAsync(string title, CancellationToken cancellationToken)
        {
            JObject album = await SendAsync(HttpMethod.Post, "albums", () => Json(new JObject { ["album"] = new JObject { ["title"] = title } }), cancellationToken);
            return (string?)album["id"] ?? throw new PhotosApiException("Google did not create the album.");
        }

        /// <summary>
        /// Uploads one photo and asks Google for it again: returns only when Google has it with the expected size in
        /// pixels. Uploading the same bytes twice gives the same photo, so a repeated upload makes no duplicate.
        /// </summary>
        public async Task<UploadedPhoto> UploadAsync(string path, string fileName, string? description, string? albumId, uint width, uint height, CancellationToken cancellationToken, IProgress<double>? progress = null)
        {
            byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            string token = await SendTextAsync(HttpMethod.Post, "uploads", () =>
            {
                ProgressContent content = new(bytes, progress);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                content.Headers.Add("X-Goog-Upload-Content-Type", "image/jpeg");
                content.Headers.Add("X-Goog-Upload-Protocol", "raw");
                return content;
            }, cancellationToken);

            JObject item = new() { ["simpleMediaItem"] = new JObject { ["uploadToken"] = token, ["fileName"] = fileName } };
            if (string.IsNullOrWhiteSpace(description) == false)
            {
                item["description"] = description;
            }

            JObject body = new() { ["newMediaItems"] = new JArray(item) };
            if (albumId != null)
            {
                body["albumId"] = albumId;
            }

            JObject answer = await SendAsync(HttpMethod.Post, "mediaItems:batchCreate", () => Json(body), cancellationToken);
            JToken? result = answer["newMediaItemResults"]?.FirstOrDefault();
            string? id = (string?)result?["mediaItem"]?["id"];
            if (id == null)
            {
                throw new PhotosApiException($"Google did not accept {fileName}: {(string?)result?["status"]?["message"] ?? "no reason given"}");
            }

            JObject stored = await SendAsync(HttpMethod.Get, "mediaItems/" + Uri.EscapeDataString(id), null, cancellationToken);
            JToken? size = stored["mediaMetadata"];
            // Google reports the size as shown, so a photo stored on its side comes back turned.
            uint w = (uint?)size?["width"] ?? 0, h = (uint?)size?["height"] ?? 0;
            if ((w, h) != (width, height) && (w, h) != (height, width))
            {
                throw new PhotosApiException($"Google has {fileName} as {w}x{h} instead of {width}x{height}.");
            }

            return new UploadedPhoto(id, (string?)stored["productUrl"]);
        }

        /// <summary>Reports how much has been sent, in percent.</summary>
        private sealed class ProgressContent : HttpContent
        {
            private const int CHUNK = 64 * 1024;
            private readonly byte[] _bytes;
            private readonly IProgress<double>? _progress;

            public ProgressContent(byte[] bytes, IProgress<double>? progress)
            {
                _bytes = bytes;
                _progress = progress;
            }

            protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
            {
                for (int at = 0; at < _bytes.Length; at += CHUNK)
                {
                    int count = Math.Min(CHUNK, _bytes.Length - at);
                    await stream.WriteAsync(_bytes.AsMemory(at, count));
                    _progress?.Report(100.0 * (at + count) / _bytes.Length);
                }
            }

            protected override bool TryComputeLength(out long length)
            {
                length = _bytes.Length;
                return true;
            }
        }

        private static StringContent Json(JObject body) => new(body.ToString(), Encoding.UTF8, "application/json");

        private async Task<JObject> SendAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken) =>
            JObject.Parse(await SendTextAsync(method, path, content, cancellationToken));

        /// <summary>Waits and tries again when Google is busy or asks to slow down.</summary>
        private async Task<string> SendTextAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                using HttpRequestMessage request = new(method, API + path) { Content = content?.Invoke() };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _accessToken(cancellationToken));
                using HttpResponseMessage response = await _http.SendAsync(request, cancellationToken);
                string text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode)
                {
                    return text;
                }

                bool busy = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (busy == false || attempt == MAX_ATTEMPTS)
                {
                    throw new PhotosApiException($"Google Photos answered {(int)response.StatusCode}: {Message(text)}");
                }

                await Task.Delay(response.Headers.RetryAfter?.Delta ?? _firstWait * Math.Pow(2, attempt - 1), cancellationToken);
            }
        }

        private static string Message(string text)
        {
            try
            {
                return (string?)JObject.Parse(text)["error"]?["message"] ?? "no reason given";
            }
            catch (Newtonsoft.Json.JsonException)
            {
                return "no reason given";
            }
        }
    }
}
