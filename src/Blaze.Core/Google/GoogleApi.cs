using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Blaze.Google
{
    internal sealed class PhotosApiException : Exception
    {
        public PhotosApiException(string message, bool isBusy = false) : base(message) => IsBusy = isBusy;

        /// <summary>Google allows no more requests for now.</summary>
        public bool IsBusy { get; }
    }

    /// <summary>Requests to one of Google's APIs as the signed-in person.</summary>
    internal sealed class GoogleApi
    {
        private const int MAX_ATTEMPTS = 5;

        private readonly string _address;
        private readonly HttpClient _http;
        private readonly Func<CancellationToken, Task<string>> _accessToken;
        private readonly TimeSpan _firstWait;

        public GoogleApi(string address, HttpClient http, Func<CancellationToken, Task<string>> accessToken, TimeSpan? firstWait = null)
        {
            _address = address;
            _http = http;
            _accessToken = accessToken;
            _firstWait = firstWait ?? TimeSpan.FromSeconds(30); // what Google asks for after "too many requests"
        }

        public static StringContent Json(JObject body) => new(body.ToString(), Encoding.UTF8, "application/json");

        public async Task<JObject> SendAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken) =>
            JObject.Parse(await SendTextAsync(method, path, content, cancellationToken));

        public async Task<string> SendTextAsync(HttpMethod method, string path, Func<HttpContent>? content, CancellationToken cancellationToken)
        {
            using HttpResponseMessage response = await SendAsync(method, _address + path, content, HttpCompletionOption.ResponseContentRead, cancellationToken);
            string text = await response.Content.ReadAsStringAsync(cancellationToken);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new PhotosApiException("Google allows no more photos for now. Try the rest again later, or tomorrow.", isBusy: true);
            }

            return response.IsSuccessStatusCode ? text : throw new PhotosApiException($"Google Photos answered {(int)response.StatusCode}: {Message(text)}");
        }

        /// <summary>Waits and tries again when Google is busy or asks to slow down. The answer can still be a refusal.</summary>
        public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, Func<HttpContent>? content, HttpCompletionOption completion, CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                using HttpRequestMessage request = new(method, url) { Content = content?.Invoke() };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await _accessToken(cancellationToken));
                HttpResponseMessage response = await _http.SendAsync(request, completion, cancellationToken);
                bool busy = response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500;
                if (busy == false || attempt == MAX_ATTEMPTS)
                {
                    return response;
                }

                TimeSpan wait = response.Headers.RetryAfter?.Delta ?? _firstWait * Math.Pow(2, attempt - 1);
                response.Dispose();
                await Task.Delay(wait, cancellationToken);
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
