using System.IO.Compression;
using System.Net;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Blaze.App;
using Blaze.Google;
using ImageMagick;
using Newtonsoft.Json.Linq;

[assembly: AvaloniaTestApplication(typeof(Blaze.Tests.TestAppBuilder))]

namespace Blaze.Tests
{
    public static class TestAppBuilder
    {
        public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App.App>().UseSkia().WithInterFont()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
    }

    [CollectionDefinition("PowerToys", DisableParallelization = true)]
    public class PowerToysCollection;

    /// <summary>A Google Photos library in memory. Nothing leaves this PC.</summary>
    internal sealed class FakeLibrary : HttpMessageHandler
    {
        private readonly Dictionary<string, (string Name, uint Width, uint Height)> _items = new();
        private readonly Dictionary<string, byte[]> _uploads = new();

        public IEnumerable<string> Names => _items.Values.Select(i => i.Name);
        public List<string> Albums { get; } = new();
        /// <summary>What the person chooses on Google's photo page.</summary>
        public List<(string Name, string Type, byte[] Bytes)> Chosen { get; } = new();
        public volatile bool IsChosen;
        public bool SessionClosed { get; private set; }
        public volatile bool LinksEnded;
        public int Downloads;
        public string? MaxPhotos { get; private set; }
        public long Used { get; set; } = 112_400_000_000;
        /// <summary>Answers instead of the library when it returns something.</summary>
        public Func<string, HttpStatusCode?> Fail { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (request.RequestUri.Host == "photospicker.googleapis.com" || path.StartsWith("/pick/"))
            {
                Assert.Equal("a", request.Headers.Authorization?.Parameter);
            }

            if (request.Method == HttpMethod.Delete)
            {
                SessionClosed = true;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
            }

            if (path.StartsWith("/pick/") && Fail(path) == null)
            {
                (string name, _, byte[] photo) = Chosen[path[6] - '0'];
                if (LinksEnded)
                {
                    return new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("") };
                }

                if (request.Method == HttpMethod.Get && path.EndsWith("=d"))
                {
                    Downloads++;
                }

                bool clip = path.EndsWith("=dv");
                HttpResponseMessage answer = new(clip && name != "clip.jpg" ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new ByteArrayContent(clip ? new byte[1] : photo) };
                answer.Content.Headers.ContentType = new(clip ? "video/mp4" : "image/jpeg");
                return answer;
            }

            if (path == "/v1/mediaItems" && Fail(path) == null)
            {
                LinksEnded = false;
                // One photo a page.
                int at = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["pageToken"] is string page ? int.Parse(page) : 0;
                JObject list = new() { ["mediaItems"] = new JArray(new JObject
                {
                    ["id"] = "p" + at, ["type"] = Chosen[at].Type,
                    ["mediaFile"] = new JObject { ["baseUrl"] = $"https://lh3.googleusercontent.com/pick/{at}", ["mimeType"] = "image/jpeg", ["filename"] = Chosen[at].Name, ["mediaFileMetadata"] = Size(Chosen[at].Bytes) },
                }) };
                if (at + 1 < Chosen.Count)
                {
                    list["nextPageToken"] = (at + 1).ToString();
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list.ToString()) };
            }

            byte[] body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            return Fail(path) is HttpStatusCode status ? new HttpResponseMessage(status) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Answer(path, body)) };
        }

        private static JObject Size(byte[] photo)
        {
            if (photo.Length < 100)
            {
                return new JObject();
            }

            MagickImageInfo info = new(photo);
            return new JObject { ["width"] = info.Width, ["height"] = info.Height };
        }

        private string Answer(string path, byte[] body)
        {
            switch (path)
            {
                case "/token":
                    return new JObject { ["access_token"] = "a", ["refresh_token"] = "r", ["expires_in"] = 3600, ["scope"] = string.Join(' ', GoogleLogin.SCOPES) }.ToString();
                case "/v1/sessions":
                    IsChosen = SessionClosed = false;
                    MaxPhotos = (string?)JObject.Parse(System.Text.Encoding.UTF8.GetString(body))["pickingConfig"]!["maxItemCount"];
                    return "{\"id\":\"s\",\"pickerUri\":\"https://photos.google.com/picker/s\",\"pollingConfig\":{\"pollInterval\":\"0.05s\",\"timeoutIn\":\"60s\"}}";
                case "/v1/sessions/s":
                    return IsChosen ? "{\"id\":\"s\",\"mediaItemsSet\":true}" : "{\"id\":\"s\",\"pollingConfig\":{\"pollInterval\":\"0.05s\",\"timeoutIn\":\"60s\"}}";
                case "/drive/v3/about":
                    return $"{{\"user\":{{\"emailAddress\":\"sarah@example.com\"}},\"storageQuota\":{{\"limit\":\"115000000000\",\"usage\":\"{Used}\"}}}}";
                case "/v1/albums":
                    Albums.Add((string)JObject.Parse(System.Text.Encoding.UTF8.GetString(body))["album"]!["title"]!);
                    return "{\"id\":\"album\"}";
                case "/v1/uploads":
                    string token = "u" + _uploads.Count;
                    _uploads.Add(token, body);
                    return token;
                case "/v1/mediaItems:batchCreate":
                    JToken item = JObject.Parse(System.Text.Encoding.UTF8.GetString(body))["newMediaItems"]![0]!["simpleMediaItem"]!;
                    MagickImageInfo info = new(_uploads[(string)item["uploadToken"]!]);
                    string id = "m" + _items.Count;
                    _items.Add(id, ((string)item["fileName"]!, info.Width, info.Height));
                    return $"{{\"newMediaItemResults\":[{{\"mediaItem\":{{\"id\":\"{id}\"}}}}]}}";
                default:
                    (_, uint width, uint height) = _items[path[(path.LastIndexOf('/') + 1)..]];
                    return $"{{\"productUrl\":\"https://photos.google.com/lr/photo/1\",\"mediaMetadata\":{{\"width\":\"{width}\",\"height\":\"{height}\"}}}}";
            }
        }
    }

    /// <summary>The whole app on generated photos and a stand-in for Google.</summary>
    [Collection("PowerToys")]
    public sealed class AppTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-app-").FullName;
        private readonly FakeLibrary _library = new();
        private readonly List<string> _opened = new();
        private GoogleClient? _key;
        private Action<string>? _browser;

        public AppTests() => PowerToys.OverridePath = "";

        public void Dispose()
        {
            PowerToys.OverridePath = null;
            Directory.Delete(_dir, true);
        }

        private string Data => Path.Combine(_dir, "data");
        private string Folder => Path.Combine(_dir, "folder");
        private string Copies => Path.Combine(Folder, "Copies");
        private AppServices Services(bool withFolder = true)
        {
            AppServices services = new(Data, Folder, _library, url => { _opened.Add(url); _browser?.Invoke(url); }, _key);
            if (withFolder)
            {
                services.UseFolder(Folder);
            }

            return services;
        }

        private static byte[] Photo(int seed, uint width = 900)
        {
            using MagickImage image = new($"plasma:hsl({seed * 60 % 360},70%,60%)-hsl({(seed * 60 + 60) % 360},60%,25%)", new MagickReadSettings { Width = width + (uint)seed * 20, Height = 700 });
            image.AddNoise(NoiseType.Gaussian, 0.2);
            ExifProfile exif = new();
            exif.SetValue(ExifTag.DateTimeOriginal, "2024:05:06 07:08:09");
            image.SetProfile(exif);
            image.Quality = 96;
            return image.ToByteArray(MagickFormat.Jpeg);
        }

        /// <summary>What the Google Photos website gives for several photos, with a video, a HEIC, a Live Photo and a repeated photo.</summary>
        private string Zip(int photos)
        {
            string path = Path.Combine(_dir, "Photos-001.zip");
            using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
            void Add(string name, byte[] bytes)
            {
                using Stream s = zip.CreateEntry(name).Open();
                s.Write(bytes);
            }

            byte[] first = Photo(0);
            Add("IMG_00.jpg", first);
            Add("again.jpg", first);
            for (int i = 1; i < photos; i++)
            {
                Add($"IMG_{i:00}.jpg", Photo(i));
            }

            Add("IMG_00.jpg", Photo(20)); // names can repeat
            Add("IMG_00(1).jpg", Photo(21));
            Add("VID.mp4", new byte[2_000_000]);
            Add("a.heic", new byte[10]);
            Add("live.jpg", Photo(22));
            Add("live.MOV", new byte[1000]);
            return path;
        }

        private void SignInBefore()
        {
            Directory.CreateDirectory(Data);
            _key = new GoogleClient("id", "secret");
            new TokenStore(Path.Combine(Data, "google-login")).Save("refresh");
        }

        [AvaloniaFact]
        public async Task Photos_go_through_all_four_steps()
        {
            SignInBefore();
            string zip = Zip(11);
            byte[] original = File.ReadAllBytes(zip);
            using MainViewModel model = new(Services());
            MainWindow window = new() { DataContext = model };
            window.Show();

            await model.StartAsync();
            Assert.Equal(("sarah@example.com", true, true), (model.Email, model.IsSignedIn, model.HasStorage));
            Assert.Contains("98%", model.StorageNote);

            await model.AddPhotosAsync(new[] { zip });
            Assert.Equal("", model.Error);
            Assert.True(model.CanContinue);
            model.ContinueCommand.Execute(null);

            // 13 photos can be shrunk; the HEIC and the Live Photo wait, and the video is only in its own filter.
            Assert.Equal("13", model.CountText);
            Assert.Equal(10, model.Shown.Count);
            model.ShowMoreCommand.Execute(null);
            Assert.Equal(15, model.Shown.Count);
            Assert.Contains("clip", model.Shown.Single(p => p.Name == "live.jpg").Badge);
            Assert.False(model.Shown.Single(p => p.Name == "a.heic").CanShrink);
            model.Filter = 1;
            Assert.Equal(new[] { "VID.mp4", "live.MOV" }, model.Shown.Select(p => p.Name));
            model.Filter = 0;
            model.Shown.First(p => p.CanShrink).IsSelected = false;
            Assert.Equal("12", model.CountText);

            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal(("FINISHED", 3, ""), (model.RunTitle, model.Step, model.Error));
            Assert.All(model.Batch, t => Assert.Equal("CONFIRMED", t.Badge));
            Assert.Equal(2, model.Batch.Count); // the second batch
            Assert.Equal(12, _library.Names.Count());
            Assert.All(_library.Names, n => Assert.EndsWith("_blazzz.jpg", n));
            Assert.StartsWith("Blazzz_Shrunk", Assert.Single(_library.Albums));
            Assert.Empty(Directory.GetFiles(Copies, "*", SearchOption.AllDirectories)); // Google has them
            Assert.Equal(original, File.ReadAllBytes(zip));

            model.ReviewCommand.Execute(null);
            Assert.Equal(12, model.Originals.Count);
            Assert.Contains("6 May 2024", model.Originals[0].TakenText);
            model.FindOriginalCommand.Execute(model.Originals[0]);
            Assert.StartsWith("https://photos.google.com/search/IMG_", _opened[^1]);
            model.Originals[0].IsDeleted = true;
            Assert.Contains(": 11", model.ReclaimCount);
            window.CaptureRenderedFrame();
            window.Close();

            // Everything is still known after a restart, and the same photos are not uploaded twice.
            using MainViewModel again = new(Services());
            Assert.Equal(11, again.Originals.Count);
            Assert.NotNull(again.Originals[0].Thumbnail);
            await again.StartAsync();
            await again.AddPhotosAsync(new[] { zip });
            await again.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal(13, _library.Names.Count());
        }

        [AvaloniaFact]
        public async Task Without_signing_in_the_copies_stay_on_this_pc()
        {
            using MainViewModel model = new(Services());
            await model.StartAsync();
            await model.AddPhotosAsync(new[] { Zip(1) });
            await model.StartShrinkingCommand.ExecuteAsync(null);

            Assert.All(model.Batch, t => Assert.Equal("SAVED ON THIS PC", t.Badge));
            Assert.Equal(3, Directory.GetFiles(Copies, "*.jpg", SearchOption.AllDirectories).Length);
            Assert.True(model.CanOpenCopies);
            Assert.False(model.CanReview);
            Assert.Empty(model.Originals); // nothing may be deleted
            Assert.Empty(_library.Names);
        }

        [AvaloniaFact]
        public async Task A_refused_photo_can_be_tried_again()
        {
            SignInBefore();
            int creates = 0;
            _library.Fail = path => path.EndsWith("batchCreate") && ++creates == 1 ? HttpStatusCode.BadRequest : null;
            using MainViewModel model = new(Services());
            await model.StartAsync();
            await model.AddPhotosAsync(new[] { Zip(1) });
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Single(model.Batch, t => t.Badge == "FAILED");
            Assert.Equal(2, model.Originals.Count);

            await model.RetryCommand.ExecuteAsync(null);
            Assert.Equal("CONFIRMED", Assert.Single(model.Batch).Badge);
            Assert.False(model.CanRetry);
            Assert.Equal(3, model.Originals.Count);
        }

        [AvaloniaFact]
        public async Task Full_storage_stops_before_uploading()
        {
            SignInBefore();
            _library.Used = 114_999_990_000;
            using MainViewModel model = new(Services());
            await model.StartAsync();
            await model.AddPhotosAsync(new[] { Zip(1) });
            await model.StartShrinkingCommand.ExecuteAsync(null);

            Assert.Contains("storage is full", model.Error);
            Assert.Empty(_library.Names);
            Assert.Empty(model.Originals);
            Assert.All(model.Batch, t => Assert.Equal("STOPPED", t.Badge));
        }

        [AvaloniaFact]
        public async Task When_google_refuses_everything_no_original_is_listed()
        {
            SignInBefore();
            using MainViewModel model = new(Services());
            await model.StartAsync();
            await model.AddPhotosAsync(new[] { Zip(1) });
            _library.Fail = path => path.StartsWith("/v1/") ? HttpStatusCode.Unauthorized : null;
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Empty(model.Originals);
            Assert.True(model.CanRetry);
        }

        [AvaloniaFact]
        public async Task Pause_waits_and_stop_ends()
        {
            using MainViewModel model = new(Services());
            await model.AddPhotosAsync(new[] { Zip(4) });
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            model.PauseCommand.Execute(null);
            Assert.Equal(("PAUSED", "RESUME"), (model.RunTitle, model.PauseText));
            await Task.Delay(1500);
            int done = model.Batch.Count(t => t.IsDone);
            await Task.Delay(1000);
            Assert.Equal(done, model.Batch.Count(t => t.IsDone));
            Assert.InRange(done, 0, 1);
            Assert.False(run.IsCompleted);

            model.StopCommand.Execute(null);
            await run;
            Assert.Equal("STOPPED", model.RunTitle);
            Assert.True(model.CanRetry);
            await model.RetryCommand.ExecuteAsync(null);
            Assert.All(model.Batch, t => Assert.True(t.IsDone));
        }

        [AvaloniaFact]
        public async Task Wrong_files_are_explained()
        {
            string bad = Path.Combine(_dir, "bad.zip"), text = Path.Combine(_dir, "a.txt");
            File.WriteAllText(bad, "x");
            File.WriteAllText(text, "x");
            using MainViewModel model = new(Services());
            await model.AddPhotosAsync(new[] { bad });
            Assert.Contains("bad.zip", model.Error);
            await model.AddPhotosAsync(new[] { text });
            Assert.Contains("no photos", model.Error);
            Assert.False(model.CanContinue);

            Assert.Throws<InvalidDataException>(() => GoogleClient.Parse("{\"web\":{}}"));
        }

        /// <summary>A browser in which the person agrees to sign in, and presses Done on the photo page.</summary>
        private void Browse(Action? done = null) => _browser = url => _ = Task.Run(async () =>
        {
            if (url.StartsWith("https://accounts.google.com/"))
            {
                var query = System.Web.HttpUtility.ParseQueryString(new Uri(url).Query);
                using HttpClient browser = new(new HttpClientHandler { UseProxy = false });
                await browser.GetAsync($"{query["redirect_uri"]}?code=c&state={query["state"]}");
            }
            else if (url.Contains("/picker/"))
            {
                done?.Invoke();
                _library.IsChosen = done != null;
            }
        });

        [AvaloniaFact]
        public async Task Chosen_photos_are_listed_first_and_downloaded_only_when_their_turn_comes()
        {
            _key = new GoogleClient("id", "secret");
            _library.Chosen.AddRange(new[]
            {
                ("a.jpg", "PHOTO", Photo(1)), ("clip.jpg", "PHOTO", Photo(2)), ("noending", "PHOTO", Photo(3)), ("v.mp4", "VIDEO", new byte[5]),
                ("old_blazzz.jpg", "PHOTO", Photo(4)), ("x.HEIC", "PHOTO", new byte[9]),
            });
            Browse(() => { });
            using MainViewModel model = new(Services());
            string? copied = null;
            model.CopyText = text => { copied = text; return Task.CompletedTask; };

            await model.SignInCommand.ExecuteAsync(null);
            Assert.True(model.CanChoose); // Blazzz explains first, before Google's page opens
            model.ChooseGuideCommand.Execute(model.Guides[1]);
            model.SearchText = " Summer ";
            await model.ChooseFromGoogleCommand.ExecuteAsync(null);

            Assert.Equal((2, "", "Summer", "2000"), (model.Step, model.Error, copied, _library.MaxPhotos));
            Assert.Contains("Summer", model.GuideSteps);
            Assert.Equal(0, _library.Downloads);
            Assert.Equal("3", model.CountText); // not the copy made earlier, the HEIC or the video
            Assert.Equal(_library.Chosen[2].Bytes.Length, model.Shown.Single(p => p.Name == "noending.jpg").File.Size);
            Assert.Equal(model.Shown.Select(p => p.File.Size).OrderDescending(), model.Shown.Select(p => p.File.Size));
            model.Filter = 1;
            Assert.Equal("v.mp4", Assert.Single(model.Shown).Name);
            model.SelectNoneCommand.Execute(null);
            Assert.False(model.CanStart);
            model.SelectAllCommand.Execute(null);
            Assert.False(_library.SessionClosed);

            _library.LinksEnded = true; // after an hour; they can be renewed
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal("", model.Error);
            Assert.Equal(2, model.Batch.Count(t => t.Badge == "CONFIRMED"));
            Assert.Equal("LEFT ALONE", model.Batch.Single(t => t.Name == "clip.jpg").Badge); // Google leaves the clip out
            Assert.True(model.OriginalsHaveLocation);
            Assert.Empty(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories)); // nothing is left on this PC

            // Choosing the same photos again doesn't do them twice.
            await model.ChooseFromGoogleCommand.ExecuteAsync(null);
            Assert.Equal("1", model.CountText);
            using MainViewModel again = new(Services());
            Assert.All(again.Originals, o => Assert.True(o.LocationRemoved)); // the warning survives a restart
        }

        [AvaloniaFact]
        public async Task Choosing_can_be_cancelled_and_photos_that_do_not_arrive_can_be_tried_again()
        {
            SignInBefore();
            Browse();
            using MainViewModel model = new(Services());
            await model.StartAsync();
            Task choosing = model.ChooseFromGoogleCommand.ExecuteAsync(null);
            Assert.True(model.IsChoosing);
            await Task.Delay(200);
            model.CancelChoosingCommand.Execute(null);
            await choosing;
            Assert.Equal((false, 1, "", true), (model.IsChoosing, model.Step, model.Error, model.CanChoose));
            Assert.True(_library.SessionClosed);

            _library.Chosen.AddRange(new[] { ("a.jpg", "PHOTO", Photo(1)), ("b.jpg", "PHOTO", Photo(2)) });
            _library.Fail = path => path == "/pick/1=d" ? HttpStatusCode.NotFound : null;
            Browse(() => { });
            await model.ChooseFromGoogleCommand.ExecuteAsync(null);
            Assert.Equal("Size unknown", model.Shown[1].Badge);
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal("FAILED", model.Batch.Single(t => t.Name == "b.jpg").Badge);
            _library.Fail = _ => null;
            await model.RetryCommand.ExecuteAsync(null);
            Assert.Equal("CONFIRMED", Assert.Single(model.Batch).Badge);
        }

        [AvaloniaFact]
        public async Task A_run_stops_when_google_closed_the_choice_or_allows_no_more()
        {
            SignInBefore();
            Browse(() => { });
            for (int i = 0; i < 5; i++)
            {
                _library.Chosen.Add(($"{i}.jpg", "PHOTO", Photo(i)));
            }

            using MainViewModel model = new(Services());
            await model.StartAsync();
            await model.ChooseFromGoogleCommand.ExecuteAsync(null);
            _library.LinksEnded = true;
            _library.Fail = path => path == "/v1/mediaItems" ? HttpStatusCode.NotFound : null;
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Contains("Choose them again", model.Error);
            Assert.Empty(model.Originals);
            Assert.All(model.Batch, t => Assert.Equal("STOPPED", t.Badge));
        }

        [AvaloniaFact]
        public async Task The_first_step_is_a_folder_on_this_computer()
        {
            string cloud = Path.Combine(_dir, "OneDrive"), other = Path.Combine(_dir, "mine");
            using MainViewModel model = new(Services(withFolder: false));
            Assert.Equal((false, false, Folder), (model.HasFolder, model.CanConnect, model.FolderText));
            await model.AddPhotosAsync(new[] { Zip(1) });
            Assert.False(model.CanContinue);

            Environment.SetEnvironmentVariable("OneDrive", cloud);
            model.UseFolder(Path.Combine(cloud, "x"));
            Environment.SetEnvironmentVariable("OneDrive", null);
            Assert.Contains("OneDrive", model.Error);
            Assert.False(model.HasFolder);

            model.UseFolder(other);
            Assert.Equal((true, true, "", other), (model.HasFolder, model.CanConnect, model.Error, model.FolderText));
            await model.AddPhotosAsync(new[] { Path.Combine(_dir, "Photos-001.zip") });
            Assert.True(model.CanContinue);
            Assert.NotEmpty(Directory.GetFiles(other, "*.jpg", SearchOption.AllDirectories));
            model.Dispose();
            Assert.Empty(Directory.GetFiles(other, "*", SearchOption.AllDirectories));
            using MainViewModel again = new(Services(withFolder: false));
            Assert.Equal((true, other), (again.HasFolder, again.FolderText));
        }

        [AvaloniaFact]
        public async Task Without_a_built_in_key_signing_in_is_explained()
        {
            using MainViewModel model = new(Services());
            if (Services().Login == null) // a build of your own can have one
            {
                await model.SignInCommand.ExecuteAsync(null);
                Assert.Contains("login key", model.Error);
            }
        }

        [AvaloniaFact]
        public async Task A_photo_can_be_compared_first()
        {
            using MainViewModel model = new(Services());
            await model.AddPhotosAsync(new[] { Zip(1) });
            await model.CompareCommand.ExecuteAsync(model.Shown.First(p => p.CanShrink));
            Assert.Equal(model.Comparison!.Before.PixelSize, model.Comparison.After.PixelSize);
        }
    }
}
