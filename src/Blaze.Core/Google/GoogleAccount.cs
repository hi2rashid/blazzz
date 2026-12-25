using System.Globalization;
using System.Net.Http.Headers;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    /// <summary>The address and the storage of the signed-in account. Any of it can be unknown.</summary>
    internal sealed record GoogleAccount(string? Email, long? Used, long? Limit)
    {
        public static readonly GoogleAccount Unknown = new(null, null, null);

        /// <summary>
        /// Google Photos doesn't tell apps how full the storage is; Drive does. Needs the Drive API turned on for the
        /// login key and <see cref="GoogleLogin.STORAGE_SCOPE"/>. Without them Blaze still works, only without the bar.
        /// </summary>
        public static async Task<GoogleAccount> LoadAsync(HttpClient http, string accessToken, CancellationToken cancellationToken)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "https://www.googleapis.com/drive/v3/about?fields=user(emailAddress),storageQuota(limit,usage)");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            try
            {
                using HttpResponseMessage response = await http.SendAsync(request, cancellationToken);
                if (response.IsSuccessStatusCode == false)
                {
                    return Unknown;
                }

                JObject json = JObject.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
                return new GoogleAccount((string?)json["user"]?["emailAddress"], Number(json["storageQuota"]?["usage"]), Number(json["storageQuota"]?["limit"]));
            }
            catch (Exception e) when (e is HttpRequestException or JsonException)
            {
                return Unknown;
            }
        }

        private static long? Number(JToken? token) => long.TryParse((string?)token, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : null;
    }

    /// <summary>Uploads one run's copies into a new album.</summary>
    internal sealed class AlbumUploader : IUploader
    {
        private readonly PhotosApi _api;
        private readonly string _album;
        private readonly Func<CancellationToken, Task<GoogleAccount>> _account;
        private readonly Action<string> _albumCreated;

        /// <param name="albumId">The album of an interrupted run, to go on with; null for a new one.</param>
        public AlbumUploader(PhotosApi api, string album, string? albumId, Action<string> albumCreated, GoogleAccount account, Func<CancellationToken, Task<GoogleAccount>> refresh)
        {
            AlbumId = albumId;
            _albumCreated = albumCreated;
            _account = refresh;
            _api = api;
            _album = album;
            FreeBytes = account.Limit - account.Used;
        }

        public string? AlbumId { get; private set; }
        public long? FreeBytes { get; private set; }

        public async Task RefreshAsync(CancellationToken cancellationToken)
        {
            try
            {
                GoogleAccount account = await _account(cancellationToken);
                FreeBytes = account.Limit - account.Used;
            }
            catch (HttpRequestException)
            {
                // Offline as well: the next upload finds out.
            }
        }

        public async Task<UploadedPhoto> UploadAsync(string path, string fileName, uint width, uint height, IProgress<double> progress, CancellationToken cancellationToken)
        {
            if (AlbumId == null)
            {
                AlbumId = await _api.CreateAlbumAsync(_album, cancellationToken);
                _albumCreated(AlbumId);
            }

            UploadedPhoto photo = await _api.UploadAsync(path, fileName, null, AlbumId, width, height, cancellationToken, progress);
            FreeBytes -= new FileInfo(path).Length;
            return photo;
        }
    }
}
