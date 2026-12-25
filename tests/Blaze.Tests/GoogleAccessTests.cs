using System.Net;
using System.Web;
using Blaze.Google;
using Newtonsoft.Json.Linq;

namespace Blaze.Tests
{
    /// <summary>Sign-in and upload against a stand-in for Google. Nothing leaves this PC.</summary>
    public sealed class GoogleAccessTests : IDisposable
    {
        private sealed class FakeGoogle : HttpMessageHandler
        {
            public List<(string Path, string Body)> Requests { get; } = new();
            public Func<string, string, (HttpStatusCode, string)> Answer { get; set; } = (_, _) => (HttpStatusCode.NotFound, "{}");

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                string body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
                string path = request.RequestUri!.AbsolutePath;
                Requests.Add((path, body));
                (HttpStatusCode status, string text) = Answer(path, body);
                return new HttpResponseMessage(status) { Content = new StringContent(text) };
            }
        }

        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-google-").FullName;
        private readonly FakeGoogle _google = new();
        private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(20));

        public void Dispose() => Directory.Delete(_dir, true);

        private TokenStore Store => new(Path.Combine(_dir, "login", "token"));

        /// <summary>A "browser" that goes straight back to the app, as Google does after the person agrees.</summary>
        private GoogleLogin Login(Func<System.Collections.Specialized.NameValueCollection, string> reply) =>
            new(new GoogleClient("id", "secret"), new HttpClient(_google), Store, url => _ = Task.Run(async () =>
            {
                var query = HttpUtility.ParseQueryString(new Uri(url).Query);
                using HttpClient browser = new(new HttpClientHandler { UseProxy = false });
                await browser.GetAsync(query["redirect_uri"] + "favicon.ico");
                await browser.GetAsync(query["redirect_uri"] + "?code=forged&state=wrong");
                await browser.GetAsync(query["redirect_uri"] + reply(query));
            }));

        private static string Tokens(string scope) =>
            new JObject { ["access_token"] = "access", ["refresh_token"] = "refresh", ["expires_in"] = 3600, ["scope"] = scope }.ToString();

        [Fact]
        public async Task Signs_in_and_ignores_answers_that_are_not_googles()
        {
            _google.Answer = (_, _) => (HttpStatusCode.OK, Tokens(string.Join(' ', GoogleLogin.SCOPES)));
            GoogleLogin login = Login(q => $"?code=good&state={q["state"]}");

            await login.SignInAsync(_limit.Token);

            Assert.Contains("code=good", _google.Requests.Single().Body);
            Assert.Contains("code_verifier=", _google.Requests.Single().Body);
            Assert.Equal("refresh", Store.Load());
            Assert.Equal("access", await login.AccessTokenAsync(_limit.Token));
            Assert.Single(_google.Requests); // the token is still good
        }

        [Fact]
        public async Task Refused_or_partly_ticked_permissions_do_not_sign_in()
        {
            await Assert.ThrowsAsync<GoogleLoginException>(() => Login(q => $"?error=access_denied&state={q["state"]}").SignInAsync(_limit.Token));

            _google.Answer = (_, _) => (HttpStatusCode.OK, Tokens(GoogleLogin.SCOPES[0]));
            await Assert.ThrowsAsync<GoogleLoginException>(() => Login(q => $"?code=c&state={q["state"]}").SignInAsync(_limit.Token));
            Assert.Null(Store.Load());
        }

        [Fact]
        public async Task An_expired_login_asks_to_sign_in_again()
        {
            Store.Save("old");
            _google.Answer = (_, _) => (HttpStatusCode.BadRequest, "{\"error\":\"invalid_grant\"}");
            GoogleLogin login = Login(_ => "");

            await Assert.ThrowsAsync<GoogleLoginException>(() => login.AccessTokenAsync(_limit.Token));

            Assert.False(login.IsSignedIn);
        }

        private PhotosApi Api() => new(new HttpClient(_google), _ => Task.FromResult("access"), TimeSpan.FromMilliseconds(1));

        private string Photo()
        {
            string path = Path.Combine(_dir, "a.jpg");
            File.WriteAllText(path, "jpeg");
            return path;
        }

        private static (HttpStatusCode, string) Library(string path, int width) => path switch
        {
            "/v1/uploads" => (HttpStatusCode.OK, "token"),
            "/v1/mediaItems:batchCreate" => (HttpStatusCode.OK, "{\"newMediaItemResults\":[{\"mediaItem\":{\"id\":\"m1\"}}]}"),
            "/v1/mediaItems/m1" => (HttpStatusCode.OK, $"{{\"id\":\"m1\",\"productUrl\":\"https://photos.google.com/x\",\"mediaMetadata\":{{\"width\":\"{width}\",\"height\":\"3000\"}}}}"),
            _ => (HttpStatusCode.NotFound, "{}"),
        };

        [Fact]
        public async Task Uploads_into_the_album_and_confirms_the_photo()
        {
            int calls = 0;
            _google.Answer = (path, _) => ++calls == 1 ? (HttpStatusCode.TooManyRequests, "{}") : Library(path, 4000);

            UploadedPhoto photo = await Api().UploadAsync(Photo(), "IMG_1.jpg", "At the beach", "album", 3000, 4000, _limit.Token);

            Assert.Equal("m1", photo.Id);
            JObject sent = JObject.Parse(_google.Requests.Single(r => r.Path.EndsWith("batchCreate")).Body);
            Assert.Equal("album", (string?)sent["albumId"]);
            Assert.Equal("At the beach", (string?)sent["newMediaItems"]![0]!["description"]);
            Assert.Equal("IMG_1.jpg", (string?)sent["newMediaItems"]![0]!["simpleMediaItem"]!["fileName"]);
        }

        [Fact]
        public async Task A_photo_google_stored_wrongly_or_refused_is_not_reported_as_uploaded()
        {
            _google.Answer = (path, _) => Library(path, 10);
            await Assert.ThrowsAsync<PhotosApiException>(() => Api().UploadAsync(Photo(), "a.jpg", null, null, 4000, 3000, _limit.Token));

            _google.Answer = (path, _) => path.EndsWith("batchCreate")
                ? (HttpStatusCode.OK, "{\"newMediaItemResults\":[{\"status\":{\"message\":\"Failed\"}}]}") : Library(path, 4000);
            await Assert.ThrowsAsync<PhotosApiException>(() => Api().UploadAsync(Photo(), "a.jpg", null, null, 4000, 3000, _limit.Token));
        }
    }
}
