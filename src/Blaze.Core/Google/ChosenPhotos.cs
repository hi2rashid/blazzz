using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    /// <summary>
    /// What the person chose on Google's page. Only names and sizes are read at first; every photo is downloaded when its
    /// turn comes, so a choice of thousands doesn't fill the PC. Google's links work for an hour and are renewed as long
    /// as the choice stays open, so it is closed only when it is replaced or the app ends.
    /// </summary>
    internal sealed class ChosenPhotos
    {
        private const int SIZES_AT_ONCE = 16;
        private static readonly TimeSpan LINK_LIFE = TimeSpan.FromMinutes(50);

        private readonly GoogleApi _api;
        private readonly string _session;
        private readonly SemaphoreSlim _gate = new(1);
        private Dictionary<string, string> _links = new();
        private DateTime _linksUtc;

        public ChosenPhotos(GoogleApi api, string session, DateTime? endsUtc)
        {
            _api = api;
            _session = session;
            EndsUtc = endsUtc;
        }

        public string Session => _session;

        /// <summary>When Google closes access to these photos; null when it doesn't say.</summary>
        public DateTime? EndsUtc { get; }

        /// <summary>Largest first; videos, whose size Google doesn't tell, at the end.</summary>
        public IReadOnlyList<PhotoFile> Files { get; private set; } = Array.Empty<PhotoFile>();

        public async Task LoadAsync(IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            List<JToken> items = await ListAsync(cancellationToken);
            ConcurrentBag<PhotoFile> files = new();
            await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = SIZES_AT_ONCE, CancellationToken = cancellationToken }, async (item, token) =>
            {
                files.Add(await DescribeAsync(item, token));
                progress?.Report(new ScanProgress(files.Count, (double)files.Count / items.Count));
            });
            Files = files.OrderByDescending(f => f.Size).ThenBy(f => f.Name, StringComparer.Ordinal).ToList();
        }

        /// <summary>Google asks to close a session after use. It expires by itself when that fails.</summary>
        public async Task CloseAsync()
        {
            using CancellationTokenSource limit = new(TimeSpan.FromSeconds(5));
            try
            {
                await _api.SendTextAsync(HttpMethod.Delete, "sessions/" + _session, null, limit.Token);
            }
            catch (Exception e) when (e is HttpRequestException or PhotosApiException or GoogleLoginException or OperationCanceledException)
            {
            }
        }

        /// <summary>Asks for every photo again, which also renews the links.</summary>
        private async Task<List<JToken>> ListAsync(CancellationToken cancellationToken)
        {
            List<JToken> items = new();
            string? next = null;
            do
            {
                JObject page = await _api.SendAsync(HttpMethod.Get, $"mediaItems?sessionId={_session}&pageSize=100" + (next == null ? "" : "&pageToken=" + Uri.EscapeDataString(next)), null, cancellationToken);
                items.AddRange(page["mediaItems"] ?? new JArray());
                next = (string?)page["nextPageToken"];
            }
            while (string.IsNullOrEmpty(next) == false);
            items.RemoveAll(i => i["id"] == null || i["mediaFile"]?["baseUrl"] == null);
            _links = items.GroupBy(i => (string)i["id"]!).ToDictionary(g => g.Key, g => (string)g.First()["mediaFile"]!["baseUrl"]!);
            _linksUtc = DateTime.UtcNow;
            return items;
        }

        private async Task<PhotoFile> DescribeAsync(JToken item, CancellationToken cancellationToken)
        {
            string id = (string)item["id"]!;
            JToken file = item["mediaFile"]!;
            bool video = (string?)item["type"] == "VIDEO";
            string name = video ? (string?)file["filename"] ?? "video" : PhotoSource.NameFor((string?)file["filename"], (string?)file["mimeType"]);
            double pixels = ((double?)file["mediaFileMetadata"]?["width"] ?? 0) * ((double?)file["mediaFileMetadata"]?["height"] ?? 0);
            long size = video ? 0 : await SizeAsync((string)file["baseUrl"]!, cancellationToken) ?? 0;
            string? notYet = video ? PhotoSource.VIDEOS_LATER : PhotoSource.NotYet(name);
            return new PhotoFile(name, "", size, video ? MediaKind.Video : MediaKind.Photo)
            {
                Source = "google:" + id,
                Taken = DateTime.TryParse(Json(item["createTime"]), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime taken) ? taken : null,
                LocationRemoved = true,
                NotYet = notYet,
                Estimates = notYet == null ? QualityPreset.All.Select(p => PhotoShrinker.RoughEstimate(size, pixels, p)).ToList() : Array.Empty<long>(),
                Fetch = (path, token) => FetchAsync(id, path, token),
                FetchThumbnail = token => ThumbnailAsync(id, token),
            };
        }

        /// <summary>Json.NET reads times as dates of its own accord.</summary>
        internal static string? Json(JToken? time) => time?.Type == JTokenType.Date ? ((DateTime)time).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) : (string?)time;

        /// <summary>How large the download is, without downloading it. Null when Google doesn't tell.</summary>
        private async Task<long?> SizeAsync(string link, CancellationToken cancellationToken)
        {
            try
            {
                foreach (HttpMethod method in new[] { HttpMethod.Head, HttpMethod.Get })
                {
                    using HttpResponseMessage response = await _api.SendAsync(method, link + "=d", null, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                    if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is long and > 0)
                    {
                        return response.Content.Headers.ContentLength;
                    }
                }
            }
            catch (Exception e) when (e is HttpRequestException || (e is TaskCanceledException && cancellationToken.IsCancellationRequested == false))
            {
            }

            return null;
        }

        private async Task<PhotoFile> FetchAsync(string id, string path, CancellationToken cancellationToken)
        {
            using (HttpResponseMessage response = await GetAsync(id, "=d", cancellationToken))
            {
                if (response.IsSuccessStatusCode == false)
                {
                    throw new PhotosApiException($"Google did not deliver this photo ({(int)response.StatusCode})");
                }

                await using FileStream file = File.Create(path + ".part");
                await response.Content.CopyToAsync(file, cancellationToken);
                if (response.Content.Headers.ContentLength is long length && length != file.Length)
                {
                    throw new PhotosApiException("The photo did not arrive completely");
                }

                file.Flush(flushToDisk: true);
            }

            // Google doesn't say which photos have a clip (Live Photo, motion photo), and leaves it out of the download.
            using HttpResponseMessage clip = await GetAsync(id, "=dv", cancellationToken);
            if ((int)clip.StatusCode is 401 or 403 or 429 or >= 500)
            {
                throw new PhotosApiException("Google did not say whether this photo has a clip");
            }

            bool hasClip = clip.IsSuccessStatusCode && clip.Content.Headers.ContentType?.MediaType?.StartsWith("video/", StringComparison.OrdinalIgnoreCase) == true;
            PhotoFile original = Files.First(f => f.Source == "google:" + id);
            File.Move(path + ".part", path, true);
            return await Task.Run(() => PhotoSource.ReadDownloaded(original, path, hasClip), cancellationToken);
        }

        private async Task<byte[]?> ThumbnailAsync(string id, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await GetAsync(id, "=w360-h360-no", cancellationToken);
            return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync(cancellationToken) : null;
        }

        private async Task<HttpResponseMessage> GetAsync(string id, string ending, CancellationToken cancellationToken)
        {
            (string link, DateTime linkUtc) = await LinkAsync(id, null, cancellationToken);
            HttpResponseMessage response = await _api.SendAsync(HttpMethod.Get, link + ending, null, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (response.StatusCode is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
            {
                return response;
            }

            response.Dispose(); // the link can end before its hour is over
            (link, _) = await LinkAsync(id, linkUtc, cancellationToken);
            return await _api.SendAsync(HttpMethod.Get, link + ending, null, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        }

        /// <param name="refusedUtc">From when the link is that Google refused; null when none was.</param>
        private async Task<(string Link, DateTime Utc)> LinkAsync(string id, DateTime? refusedUtc, CancellationToken cancellationToken)
        {
            await _gate.WaitAsync(cancellationToken);
            try
            {
                if (_linksUtc == refusedUtc || DateTime.UtcNow - _linksUtc > LINK_LIFE)
                {
                    await ListAsync(cancellationToken);
                }

                return _links.TryGetValue(id, out string? link) ? (link, _linksUtc) : throw new ChoiceEndedException();
            }
            catch (PhotosApiException e) when (e.IsBusy == false)
            {
                throw new ChoiceEndedException();
            }
            finally
            {
                _gate.Release();
            }
        }
    }
}
