using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    /// <summary>A photo as Google delivered it.</summary>
    internal sealed record PickedPhoto(string Name, string Path, bool HasClip);

    internal sealed record PickedPhotos(IReadOnlyList<PickedPhoto> Photos, int Videos, int Failed);

    /// <summary>
    /// Google's own page where the person chooses photos from their library. Blaze gets only what they choose, and
    /// Google removes the location from it.
    /// </summary>
    internal sealed class PhotosPicker
    {
        /// <summary>The largest batch size.</summary>
        public const int MAX_PHOTOS = 50;
        private const int DOWNLOADS = 4;

        private readonly GoogleApi _api;
        private readonly Action<string> _openBrowser;

        public PhotosPicker(HttpClient http, Func<CancellationToken, Task<string>> accessToken, Action<string> openBrowser)
        {
            _api = new GoogleApi("https://photospicker.googleapis.com/v1/", http, accessToken, TimeSpan.FromSeconds(2));
            _openBrowser = openBrowser;
        }

        /// <param name="chosen">Called once the person has pressed Done.</param>
        public async Task<PickedPhotos> PickAsync(string folder, Action chosen, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            JObject session = await _api.SendAsync(HttpMethod.Post, "sessions",
                () => GoogleApi.Json(new JObject { ["pickingConfig"] = new JObject { ["maxItemCount"] = MAX_PHOTOS.ToString(CultureInfo.InvariantCulture) } }), cancellationToken);
            string id = Uri.EscapeDataString((string?)session["id"] ?? throw new PhotosApiException("Google Photos did not open its photo page."));
            try
            {
                string page = (string?)session["pickerUri"] ?? "";
                if (page.StartsWith("https://", StringComparison.Ordinal) == false)
                {
                    throw new PhotosApiException("Google Photos did not open its photo page.");
                }

                _openBrowser(page);
                await WaitAsync(id, session, cancellationToken);
                chosen();
                return await DownloadAsync(await ListAsync(id, cancellationToken), folder, progress, cancellationToken);
            }
            finally
            {
                await CloseAsync(id);
            }
        }

        private async Task WaitAsync(string id, JObject session, CancellationToken cancellationToken)
        {
            DateTime? endUtc = null;
            while ((bool?)session["mediaItemsSet"] != true)
            {
                JToken? polling = session["pollingConfig"];
                endUtc ??= DateTime.UtcNow + (Duration(polling?["timeoutIn"]) ?? TimeSpan.FromMinutes(30));
                if (DateTime.UtcNow >= endUtc)
                {
                    throw new PhotosApiException("Google Photos stopped waiting for your choice. Choose your photos again.");
                }

                await Task.Delay(Duration(polling?["pollInterval"]) ?? TimeSpan.FromSeconds(5), cancellationToken);
                session = await _api.SendAsync(HttpMethod.Get, "sessions/" + id, null, cancellationToken);
            }
        }

        private async Task<List<JToken>> ListAsync(string id, CancellationToken cancellationToken)
        {
            List<JToken> items = new();
            string? next = null;
            do
            {
                JObject page = await _api.SendAsync(HttpMethod.Get, $"mediaItems?sessionId={id}&pageSize=100" + (next == null ? "" : "&pageToken=" + Uri.EscapeDataString(next)), null, cancellationToken);
                items.AddRange(page["mediaItems"] ?? new JArray());
                next = (string?)page["nextPageToken"];
            }
            while (string.IsNullOrEmpty(next) == false);
            return items;
        }

        private async Task<PickedPhotos> DownloadAsync(List<JToken> items, string folder, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            List<JToken> photos = items.Where(i => (string?)i["type"] != "VIDEO").ToList();
            PickedPhoto?[] picked = new PickedPhoto?[photos.Count];
            int done = 0;
            Directory.CreateDirectory(folder);
            await Parallel.ForEachAsync(Enumerable.Range(0, photos.Count), new ParallelOptions { MaxDegreeOfParallelism = DOWNLOADS, CancellationToken = cancellationToken }, async (i, token) =>
            {
                picked[i] = await DownloadAsync(photos[i], Path.Combine(folder, i.ToString(CultureInfo.InvariantCulture)), token);
                int count = Interlocked.Increment(ref done);
                progress?.Report(new ScanProgress(count, (double)count / photos.Count));
            });
            List<PickedPhoto> arrived = picked.OfType<PickedPhoto>().ToList();
            return new PickedPhotos(arrived, items.Count - photos.Count, photos.Count - arrived.Count);
        }

        /// <summary>Null when the photo did not arrive completely.</summary>
        private async Task<PickedPhoto?> DownloadAsync(JToken item, string path, CancellationToken cancellationToken)
        {
            string? url = (string?)item["mediaFile"]?["baseUrl"];
            if (url == null)
            {
                return null;
            }

            try
            {
                using (HttpResponseMessage response = await _api.SendAsync(HttpMethod.Get, url + "=d", null, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
                {
                    if (response.IsSuccessStatusCode == false)
                    {
                        return null;
                    }

                    await using FileStream file = File.Create(path);
                    await response.Content.CopyToAsync(file, cancellationToken);
                    if (response.Content.Headers.ContentLength is long length && length != file.Length)
                    {
                        return null;
                    }
                }

                // Google doesn't say which photos have a clip (Live Photo, motion photo), and leaves it out of the download.
                using HttpResponseMessage clip = await _api.SendAsync(HttpMethod.Get, url + "=dv", null, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if ((int)clip.StatusCode is 401 or 403 or 429 or >= 500)
                {
                    return null; // not an answer to whether there is a clip
                }

                bool hasClip = clip.IsSuccessStatusCode && clip.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
                return new PickedPhoto(PhotoSource.NameFor((string?)item["mediaFile"]!["filename"], (string?)item["mediaFile"]!["mimeType"]), path, hasClip);
            }
            catch (Exception e) when (e is HttpRequestException or IOException || (e is TaskCanceledException && cancellationToken.IsCancellationRequested == false))
            {
                return null;
            }
        }

        /// <summary>Google asks to delete a session after use. It expires by itself when that fails.</summary>
        private async Task CloseAsync(string id)
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(5));
            try
            {
                await _api.SendTextAsync(HttpMethod.Delete, "sessions/" + id, null, limit.Token);
            }
            catch (Exception e) when (e is HttpRequestException or PhotosApiException or GoogleLoginException or OperationCanceledException)
            {
            }
        }

        /// <summary>Google writes durations as "3.5s".</summary>
        private static TimeSpan? Duration(JToken? token) =>
            double.TryParse(((string?)token)?.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    }
}
