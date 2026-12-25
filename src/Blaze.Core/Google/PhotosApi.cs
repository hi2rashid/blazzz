using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    internal sealed record UploadedPhoto(string Id, string? Link);

    /// <summary>
    /// The official Google Photos Library API: makes albums and uploads into them. It can't read, change or delete
    /// photos this app did not upload. Google asks for one write at a time per person, so callers must not run
    /// uploads in parallel.
    /// </summary>
    internal sealed class PhotosApi
    {
        private readonly GoogleApi _api;

        public PhotosApi(HttpClient http, Func<CancellationToken, Task<string>> accessToken, TimeSpan? firstWait = null) =>
            _api = new GoogleApi("https://photoslibrary.googleapis.com/v1/", http, accessToken, firstWait);

        public async Task<string> CreateAlbumAsync(string title, CancellationToken cancellationToken)
        {
            JObject album = await _api.SendAsync(HttpMethod.Post, "albums", () => GoogleApi.Json(new JObject { ["album"] = new JObject { ["title"] = title } }), cancellationToken);
            return (string?)album["id"] ?? throw new PhotosApiException("Google did not create the album.");
        }

        /// <summary>
        /// Uploads one photo and asks Google for it again: returns only when Google has it with the expected size in
        /// pixels. Uploading the same bytes twice gives the same photo, so a repeated upload makes no duplicate.
        /// </summary>
        public async Task<UploadedPhoto> UploadAsync(string path, string fileName, string? description, string? albumId, uint width, uint height, CancellationToken cancellationToken, IProgress<double>? progress = null)
        {
            byte[] bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            string token = await _api.SendTextAsync(HttpMethod.Post, "uploads", () =>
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

            JObject answer = await _api.SendAsync(HttpMethod.Post, "mediaItems:batchCreate", () => GoogleApi.Json(body), cancellationToken);
            JToken? result = answer["newMediaItemResults"]?.FirstOrDefault();
            string? id = (string?)result?["mediaItem"]?["id"];
            if (id == null)
            {
                string reason = (string?)result?["status"]?["message"] ?? "no reason given";
                throw reason.Contains("storage", StringComparison.OrdinalIgnoreCase) ? new StorageFullException() : new PhotosApiException($"Google did not accept {fileName}: {reason}");
            }

            JObject stored = await _api.SendAsync(HttpMethod.Get, "mediaItems/" + Uri.EscapeDataString(id), null, cancellationToken);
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
    }
}
