using System.Globalization;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    /// <summary>Google no longer gives access to what the person chose.</summary>
    internal sealed class ChoiceEndedException : Exception
    {
        public ChoiceEndedException() : base("Google closed access to the photos you chose. Choose them again to continue with the rest.")
        {
        }
    }

    /// <summary>
    /// Google's own page where the person chooses photos from their library. Blaze gets only what they choose, and
    /// Google removes the location from it.
    /// </summary>
    internal sealed class PhotosPicker
    {
        /// <summary>The most Google allows at once.</summary>
        public const int MAX_PHOTOS = 2000;

        private readonly GoogleApi _api;
        private readonly Action<string> _openBrowser;

        public PhotosPicker(HttpClient http, Func<CancellationToken, Task<string>> accessToken, Action<string> openBrowser)
        {
            _api = new GoogleApi("https://photospicker.googleapis.com/v1/", http, accessToken, TimeSpan.FromSeconds(2));
            _openBrowser = openBrowser;
        }

        /// <param name="chosen">Called once the person has pressed Done.</param>
        public async Task<ChosenPhotos> PickAsync(Action chosen, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            JObject session = await _api.SendAsync(HttpMethod.Post, "sessions",
                () => GoogleApi.Json(new JObject { ["pickingConfig"] = new JObject { ["maxItemCount"] = MAX_PHOTOS.ToString(CultureInfo.InvariantCulture) } }), cancellationToken);
            string id = Uri.EscapeDataString((string?)session["id"] ?? throw new PhotosApiException("Google Photos did not open its photo page."));
            ChosenPhotos photos = new(_api, id, null);
            try
            {
                string page = (string?)session["pickerUri"] ?? "";
                if (page.StartsWith("https://", StringComparison.Ordinal) == false)
                {
                    throw new PhotosApiException("Google Photos did not open its photo page.");
                }

                _openBrowser(page.TrimEnd('/') + "/autoclose"); // the page closes after Done
                session = await WaitAsync(id, session, cancellationToken);
                photos = new ChosenPhotos(_api, id, Time(session["expireTime"]));
                chosen();
                await photos.LoadAsync(progress, cancellationToken);
                return photos;
            }
            catch
            {
                await photos.CloseAsync();
                throw;
            }
        }

        /// <summary>Goes on with a choice made earlier, as long as Google still has it.</summary>
        public async Task<ChosenPhotos> ReopenAsync(string session, DateTime? endsUtc, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            ChosenPhotos photos = new(_api, session, endsUtc);
            try
            {
                await photos.LoadAsync(progress, cancellationToken);
            }
            catch (PhotosApiException e) when (e.IsBusy == false)
            {
                throw new ChoiceEndedException();
            }

            return photos;
        }

        private async Task<JObject> WaitAsync(string id, JObject session, CancellationToken cancellationToken)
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

            return session;
        }

        private static DateTime? Time(JToken? token) =>
            DateTime.TryParse(ChosenPhotos.Json(token), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal, out DateTime time) ? time : null;

        /// <summary>Google writes durations as "3.5s".</summary>
        private static TimeSpan? Duration(JToken? token) =>
            double.TryParse(((string?)token)?.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out double seconds) && seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    }
}
