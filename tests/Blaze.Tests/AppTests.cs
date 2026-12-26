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
        public volatile bool IsOffline;
        /// <summary>Every request needs a new access token, which Google gives until the connection has <see cref="Expired"/>.</summary>
        public volatile bool ShortTokens;
        public volatile bool Expired;
        public int Downloads;
        public string? MaxPhotos { get; private set; }
        public long Used { get; set; } = 112_400_000_000;
        /// <summary>Answers instead of the library when it returns something.</summary>
        public Func<string, HttpStatusCode?> Fail { get; set; } = _ => null;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string path = request.RequestUri!.AbsolutePath;
            if (IsOffline)
            {
                throw new HttpRequestException(HttpRequestError.NameResolutionError);
            }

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
                    ["id"] = "p" + at, ["type"] = Chosen[at].Type, ["createTime"] = "2024-05-06T07:08:09Z",
                    ["mediaFile"] = new JObject { ["baseUrl"] = $"https://lh3.googleusercontent.com/pick/{at}", ["mimeType"] = "image/jpeg", ["filename"] = Chosen[at].Name, ["mediaFileMetadata"] = Size(Chosen[at].Bytes) },
                }) };
                if (at + 1 < Chosen.Count)
                {
                    list["nextPageToken"] = (at + 1).ToString();
                }

                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list.ToString()) };
            }

            byte[] body = request.Content == null ? Array.Empty<byte>() : await request.Content.ReadAsByteArrayAsync(cancellationToken);
            if (path == "/token" && Expired && System.Text.Encoding.UTF8.GetString(body).Contains("grant_type=refresh_token"))
            {
                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":\"invalid_grant\"}") };
            }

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
                    return new JObject { ["access_token"] = "a", ["refresh_token"] = "r", ["expires_in"] = ShortTokens ? 0 : 3600, ["scope"] = string.Join(' ', GoogleLogin.SCOPES) }.ToString();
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
        private readonly List<AppServices> _services = new();
        private long _free = long.MaxValue;
        private IPhotoGrid? _grid;

        /// <summary>Like Google's page: it keeps only the photos near the visible part, and shows a click a moment later.</summary>
        private sealed class FakeGrid : IPhotoGrid
        {
            private const int COLUMNS = 5, ROWS = 8;
            private readonly int _count;
            private readonly Dictionary<int, int> _late = new();
            private int _top;

            public FakeGrid(int count) => _count = count;

            public HashSet<int> Selected { get; } = new();
            public int ClicksOnOthers { get; private set; }
            public bool IgnoresClicks { get; init; }
            public string Label { get; init; } = "Photo - Landscape - May 9, 2024, 10:00:{0:00} AM";
            public int LoadsAfter { get; set; }

            public IReadOnlyList<GridPhoto> Read()
            {
                foreach (int i in _late.Keys.ToList())
                {
                    if (--_late[i] <= 0)
                    {
                        _late.Remove(i);
                        if (Selected.Remove(i) == false) // a second click undoes the first
                        {
                            Selected.Add(i);
                        }
                    }
                }

                List<GridPhoto> photos = new() { new("day", "Select all photos from Sat, May 9", false, 0) };
                if (LoadsAfter-- <= 0)
                {
                    photos.AddRange(Enumerable.Range(_top * COLUMNS, Math.Clamp(_count - _top * COLUMNS, 0, COLUMNS * ROWS)).Select(i => new GridPhoto("p" + i, string.Format(Label, i % 60), Selected.Contains(i), i / COLUMNS * 100, i)));
                }

                return photos;
            }

            public void Click(GridPhoto photo)
            {
                if (photo.Element is not int i)
                {
                    ClicksOnOthers++;
                }
                else if (IgnoresClicks == false)
                {
                    _late[i] = 2;
                }
            }

            public void ScrollTo(GridPhoto photo) => _top = Math.Max(0, (int)photo.Element! / COLUMNS - 3);
            public string Describe() => "nothing known";
        }

        [Theory]
        [InlineData(0, 2000, nameof(SelectOutcome.PageChanged), 0)]
        [InlineData(3, 2000, nameof(SelectOutcome.AllSelected), 3)]
        [InlineData(333, 2000, nameof(SelectOutcome.AllSelected), 333)]
        [InlineData(333, 100, nameof(SelectOutcome.LimitReached), 100)]
        [InlineData(2000, 2000, nameof(SelectOutcome.AllSelected), 2000)]
        public async Task Every_photo_is_selected_once_also_beyond_the_visible_part(int photos, int limit, string outcome, int selected)
        {
            FakeGrid grid = new(photos) { LoadsAfter = 3 };
            SelectResult result = await PhotoSelector.RunAsync(grid, limit, TimeSpan.FromMilliseconds(1), null, CancellationToken.None);
            Assert.Equal((outcome, selected, selected, 0), (result.Outcome.ToString(), result.Count, grid.Selected.Count, grid.ClicksOnOthers));
        }

        [Fact]
        public async Task Selecting_stops_when_the_page_takes_no_clicks_or_is_unknown()
        {
            foreach (FakeGrid grid in new[] { new FakeGrid(50) { IgnoresClicks = true }, new FakeGrid(50) { Label = "Item {0}" } })
            {
                Assert.Equal(new SelectResult(SelectOutcome.PageChanged, 0), await PhotoSelector.RunAsync(grid, 2000, TimeSpan.FromMilliseconds(1), null, CancellationToken.None));
                Assert.Empty(grid.Selected);
            }
        }

        [Theory]
        [InlineData("Photo - Landscape - Oct 9, 2026, 6:47:52 PM", true)]
        [InlineData("Foto - Hochformat - 09.10.2026, 18:47:52", true)]
        [InlineData("\u0635\u0648\u0631\u0629 - \u0669\u200f/\u0661\u0660\u200f/\u0662\u0660\u0662\u0666 \u0666:\u0664\u0667:\u0665\u0662 \u0645", true)]
        [InlineData("Select all photos from Sat, May 9", false)]
        [InlineData("", false)]
        public void Photos_are_told_apart_in_every_language(string label, bool isPhoto) => Assert.Equal(isPhoto, PhotoSelector.IsPhoto(label));

        [AvaloniaFact]
        public async Task Select_all_asks_once_clicks_on_googles_page_and_leaves_done_to_the_person()
        {
            SignInBefore();
            _library.Chosen.Add(("a.jpg", "PHOTO", Photo(1)));
            _browser = _ => { };
            using MainViewModel model = new(Services());
            await model.StartAsync();
            Task choose = model.ChooseFromGoogleCommand.ExecuteAsync(null);
            await model.SelectAllForMeCommand.ExecuteAsync(null);
            Assert.True(model.IsExplainingSelectAll);
            model.DeclineSelectAllCommand.Execute(null);
            Assert.True(model.IsWaitingForAlbum);

            await model.SelectAllForMeCommand.ExecuteAsync(null);
            await model.AgreeSelectAllCommand.ExecuteAsync(null);
            await Until(() => model.IsPicking && _opened[^1].EndsWith("/autoclose"));
            Assert.False(model.IsWaitingForAlbum);

            await model.SelectAllForMeCommand.ExecuteAsync(null); // Firefox, for example
            Assert.Contains("default browser", model.SelectStatus);
            FakeGrid grid = new(120);
            _grid = grid;
            await model.SelectAllForMeCommand.ExecuteAsync(null); // doesn't ask again
            Assert.Equal(120, grid.Selected.Count);
            Assert.StartsWith("120 photos selected", model.SelectStatus);
            Assert.True(model.IsPicking); // the person presses Done

            _grid = new FakeGrid(9) { IgnoresClicks = true };
            await model.SelectAllForMeCommand.ExecuteAsync(null);
            Assert.Contains("different", model.SelectStatus);
            Assert.Equal("nothing known", File.ReadAllText(Path.Combine(Folder, "select-all-report.txt")));

            model.DownloadAllCommand.Execute(null);
            await Until(() => model.IsWaitingForAlbum);
            Assert.Contains("/albums", _opened[^1]);
            await model.SelectAllForMeCommand.ExecuteAsync(null);
            await Until(() => model.IsPicking);
            _library.IsChosen = true;
            await choose;
            Assert.Equal((2, "1", false, ""), (model.Step, model.CountText, model.IsOnGooglePage, model.Error));
        }

        public AppTests() => PowerToys.OverridePath = "";

        public void Dispose()
        {
            PowerToys.OverridePath = null;
            foreach (AppServices services in _services)
            {
                services.History.Dispose();
            }

            Thread.Sleep(100); // a backup may just be ending
            Directory.Delete(_dir, true);
        }

        private string Data => Path.Combine(_dir, "data");
        private string Folder => Path.Combine(_dir, "folder");
        private string Downloads => Directory.CreateDirectory(Path.Combine(_dir, "downloads")).FullName;
        private string Copies => Path.Combine(Folder, "Copies");
        private AppServices Services(bool withFolder = true)
        {
            AppServices services = new(Data, Folder, _library, url => { _opened.Add(url); _browser?.Invoke(url); }, _key) { DownloadsFolder = Downloads, DownloadsPause = TimeSpan.FromMilliseconds(30), PhotoGrid = _ => _grid, SelectStep = TimeSpan.FromMilliseconds(5), RunOptions = new RunOptions { Waits = new(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)), FreeSpace = _ => _free } };
            _services.Add(services);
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

        /// <summary>Chooses photos on Google's page, not a whole album.</summary>
        private static Task Pick(MainViewModel model)
        {
            if (model.Guide == model.Guides[0])
            {
                model.ChooseGuideCommand.Execute(model.Guides[1]);
            }

            return model.ChooseFromGoogleCommand.ExecuteAsync(null);
        }

        private static byte[] WithExif(byte[] photo, Action<ExifProfile>? change)
        {
            using MagickImage image = new(photo);
            ExifProfile exif = new();
            change?.Invoke(exif);
            image.RemoveProfile("exif");
            if (change != null)
            {
                image.SetProfile(exif);
            }

            return image.ToByteArray();
        }

        private string Album(string name, params (string Name, byte[] Bytes)[] files)
        {
            string path = Path.Combine(_dir, name);
            using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach ((string file, byte[] bytes) in files)
            {
                using Stream s = zip.CreateEntry(file, CompressionLevel.NoCompression).Open();
                s.Write(bytes);
            }

            return path;
        }

        [Theory]
        [InlineData("Summer in Italy", "Summer in Italy.zip")]
        [InlineData("Summer in Italy", "Summer in Italy (1).zip")]
        [InlineData("Summer in Italy", "Summer in Italy-20261226T101446Z-1-001.zip", "Summer in Italy-20261226T101446Z-1-002.zip")]
        [InlineData("Eid 2025", "Eid 2025-001.zip")]
        [InlineData(null, "Photos-001.zip")]
        [InlineData(null, "Photos-3-001 (2).zip")]
        [InlineData(null, "Rome.zip", "Paris.zip")]
        [InlineData(null)]
        public void The_new_album_is_named_after_the_original_one(string? name, params string[] files) => Assert.Equal(name, AlbumDownload.NameOf(files));

        [AvaloniaFact]
        public async Task A_whole_album_goes_on_by_itself_once_it_is_downloaded()
        {
            SignInBefore();
            string old = Album("old.zip", ("x.jpg", Photo(5)));
            File.Move(old, Path.Combine(Downloads, "old.zip")); // was there before
            string album = Album("Summer in Italy.zip", ("a.jpg", WithExif(Photo(1), e =>
            {
                e.SetValue(ExifTag.DateTimeOriginal, "2024:05:06 07:08:09");
                e.SetValue(ExifTag.GPSLatitude, new Rational[] { new(41), new(53), new(24) });
                e.SetValue(ExifTag.GPSLongitude, new Rational[] { new(12), new(29), new(32) });
            })), ("b.jpg", Photo(2)), ("small.jpg", WithExif(Photo(3), null)), ("v.mp4", new byte[9]));
            _browser = _ => { };
            using MainViewModel model = new(Services());
            await model.StartAsync();
            Assert.Equal("A whole album", model.Guide.Title); // what most people choose
            Task choose = model.ChooseFromGoogleCommand.ExecuteAsync(null);
            Assert.Equal("https://photos.google.com/albums?authuser=sarah%40example.com", _opened[^1]);
            Assert.True(model.IsWaitingForAlbum && model.IsOnGooglePage);
            Assert.Contains("Waiting", model.AlbumStatus);

            File.WriteAllText(Path.Combine(Downloads, "letter.pdf"), "another download");
            string part = Path.Combine(Downloads, "Unconfirmed 1.crdownload");
            File.WriteAllBytes(part, new byte[3_000_000]);
            await Until(() => model.AlbumStatus.Contains("3.0 MB"));
            _free = 1_000_000_000;
            await Until(() => model.AlbumSpace.StartsWith("Only 1.0 GB"));
            _free = long.MaxValue;
            Assert.False(choose.IsCompleted);
            File.Copy(album, part, true);
            File.Move(part, Path.Combine(Downloads, "Summer in Italy.zip"));
            await choose;

            Assert.Equal((2, "2", false, false), (model.Step, model.CountText, model.IsWaitingForAlbum, model.IsOnGooglePage));
            Assert.Equal(PhotoSource.DATE_LOST, model.Shown.Single(p => p.Name == "small.jpg").Badge); // it could be a small copy
            Assert.Contains("1 photo arrived without the date", model.Error);
            Assert.StartsWith("1 photo arrived without a location", model.LocationText);
            await model.StartShrinkingCommand.ExecuteAsync(null);

            Assert.Equal("", model.Error);
            Assert.Equal("Summer in Italy (Blazzz)", Assert.Single(_library.Albums));
            Assert.Equal(2, model.Originals.Count);
            Assert.Equal("b.jpg", Assert.Single(model.Originals, o => o.LocationRemoved).Name);
            Assert.All(model.Originals, o => Assert.NotNull(o.Thumbnail));
            Assert.True(model.HasAlbumFile);
            Assert.True(File.Exists(Path.Combine(Downloads, "Summer in Italy.zip"))); // the person's own file

            // The same photo, now picked on Google's page: it arrives without its location, but is not done twice.
            _library.Chosen.Add(("a.jpg", "PHOTO", Photo(1)));
            Browse(() => { });
            await Pick(model);
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal("LEFT ALONE", Assert.Single(model.Batch).Badge);
        }

        [AvaloniaFact]
        public async Task An_album_saved_elsewhere_or_unpacked_by_the_browser_is_used_too()
        {
            SignInBefore();
            _browser = _ => { };
            using MainViewModel model = new(Services());
            await model.StartAsync();
            Task choose = model.ChooseFromGoogleCommand.ExecuteAsync(null);
            model.UseAlbum(new[] { Album("Rome.zip", ("a.jpg", Photo(1))) });
            await choose;
            Assert.Equal((2, "1"), (model.Step, model.CountText));

            choose = model.ChooseFromGoogleCommand.ExecuteAsync(null);
            string folder = Directory.CreateDirectory(Path.Combine(Downloads, "Paris")).FullName;
            File.WriteAllBytes(Path.Combine(folder, "b.jpg"), Photo(2));
            File.WriteAllBytes(Path.Combine(folder, "c.jpg"), Photo(3));
            await choose;
            Assert.Equal("2", model.CountText);
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal("Paris (Blazzz)", Assert.Single(_library.Albums));
            Assert.Equal(2, Directory.GetFiles(folder).Length);

            choose = model.ChooseFromGoogleCommand.ExecuteAsync(null);
            model.CancelGooglePageCommand.Execute(null);
            await choose;
            Assert.Equal((false, ""), (model.IsOnGooglePage, model.Error));
        }

        [Fact]
        public void A_large_album_is_read_quickly_and_without_keeping_its_pictures()
        {
            byte[] photo = Photo(1);
            string path = Path.Combine(_dir, "large.zip");
            using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                for (int i = 0; i < 3000; i++)
                {
                    using Stream s = zip.CreateEntry($"IMG_{i}.jpg", CompressionLevel.NoCompression).Open();
                    s.Write(photo);
                    s.Write(BitConverter.GetBytes(i)); // after the end of the picture: every file is different
                }
            }

            System.Diagnostics.Stopwatch time = System.Diagnostics.Stopwatch.StartNew();
            IReadOnlyList<PhotoFile> files = PhotoSource.Open(new[] { path });
            Assert.Equal(3000, files.Count(f => f.NotYet == null && f.Thumbnail == null && f.Taken != null));
            Assert.True(time.Elapsed < TimeSpan.FromSeconds(60), time.Elapsed.ToString());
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
            Assert.Empty(Directory.GetFiles(Folder, "*_blazzz.jpg", SearchOption.AllDirectories)); // Google has them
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

        private static async Task Until(Func<bool> done)
        {
            for (int i = 0; done() == false; i++)
            {
                Assert.True(i < 400, "It never happened.");
                await Task.Delay(50);
            }
        }

        [AvaloniaFact]
        public async Task Full_storage_waits_for_the_person_and_then_goes_on_by_itself()
        {
            SignInBefore();
            _library.Used = 114_999_990_000;
            using MainViewModel model = new(Services());
            List<string> told = new();
            model.Notify += (title, _) => told.Add(title);
            await model.StartAsync();
            await model.AddPhotosAsync(new[] { Zip(1) });
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            await Until(() => model.IsStorageFull);
            Assert.Equal("GOOGLE STORAGE IS FULL", model.RunTitle);
            Assert.Empty(_library.Names);
            model.ReviewCommand.Execute(null);
            Assert.Equal((4, true), (model.Step, model.IsRunning));

            _library.Used = 100_000_000_000; // the person has deleted something
            await run;
            Assert.Equal(("FINISHED", false, 3), (model.RunTitle, model.IsStorageFull, model.Originals.Count));
            Assert.Equal(new[] { "Your Google storage is full", "Your photos are done" }, told);
        }

        [AvaloniaFact]
        public async Task Without_internet_it_waits_and_goes_on()
        {
            SignInBefore();
            Browse(() => { });
            _library.Chosen.AddRange(Enumerable.Range(0, 4).Select(i => ($"{i}.jpg", "PHOTO", Photo(i))));
            using MainViewModel model = new(Services());
            await model.StartAsync();
            await Pick(model);
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            _library.IsOffline = true;
            await Until(() => model.RunTitle == "WAITING FOR THE INTERNET...");
            await Task.Delay(1000);
            Assert.DoesNotContain(model.Batch, t => t.Badge == "FAILED");
            _library.IsOffline = false;
            await run;
            Assert.All(model.Batch, t => Assert.Equal("CONFIRMED", t.Badge));
            Assert.Equal(4, _library.Names.Count());
        }

        private sealed class BusyUploader : IUploader
        {
            public int Tries;
            public long? FreeBytes => null;
            public Task RefreshAsync(CancellationToken cancellationToken) => Task.CompletedTask;

            public Task<UploadedPhoto> UploadAsync(string path, string name, uint width, uint height, IProgress<double> progress, CancellationToken cancellationToken) =>
                ++Tries <= 2 ? throw new PhotosApiException("Enough for today.", isBusy: true) : Task.FromResult(new UploadedPhoto("id", "https://photos.google.com/x"));
        }

        [Fact]
        public async Task When_google_allows_no_more_for_now_it_waits_and_goes_on()
        {
            BusyUploader uploader = new();
            TimeSpan wait = TimeSpan.FromMilliseconds(20);
            List<WaitReason> reasons = new();
            IReadOnlyList<PhotoFile> files = PhotoSource.Open(new[] { Zip(3) }, new Progress<ScanProgress>(), CancellationToken.None).Where(f => f.NotYet == null).ToList();
            using History history = new(Path.Combine(_dir, "h.db"));
            history.StartRun(new SavedRun(), files, Array.Empty<PhotoFile>());
            BatchRunner runner = new(files, 10, QualityPreset.All[0], Path.Combine(_dir, "copies"), Path.Combine(_dir, "work"), history, uploader, new RunOptions { Waits = new(wait, wait, wait), FreeSpace = _ => null });
            runner.Waiting += reasons.Add;
            await runner.RunAsync(CancellationToken.None);
            Assert.Equal(new[] { WaitReason.GoogleLimit, WaitReason.None }, reasons);
            Assert.All(runner.Batches[0], i => Assert.Equal(PhotoState.Confirmed, i.State));
        }

        [AvaloniaTheory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task An_unfinished_run_goes_on_after_a_restart(bool fromGoogle)
        {
            SignInBefore();
            Browse(() => { });
            _library.Chosen.AddRange(Enumerable.Range(0, 5).Select(i => ($"{i}.jpg", "PHOTO", Photo(i))));
            MainViewModel model = new(Services());
            await model.StartAsync();
            await (fromGoogle ? Pick(model) : model.AddPhotosAsync(new[] { Zip(3) }));
            model.Shown.Last(p => p.CanShrink).IsSelected = false; // stays out after the restart too
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            await Until(() => model.Batch.Any(t => t.IsDone));
            model.Dispose();
            await run;
            Assert.InRange(_library.Names.Count(), 1, 3);
            Assert.False(_library.SessionClosed);

            _library.IsOffline = true; // as right after the PC has started
            using MainViewModel again = new(Services());
            Task start = again.StartAsync();
            await Task.Delay(300);
            Assert.False(again.IsRunning);
            _library.IsOffline = false;
            await start;
            Assert.Equal(("FINISHED", 3), (again.RunTitle, again.Step));
            Assert.Contains("of 4 photos", again.Resumed);
            Assert.Equal(4, _library.Names.Distinct().Count());
            Assert.Equal(4, again.Originals.Count);
            Assert.Single(_library.Albums);

            using MainViewModel third = new(Services());
            await third.StartAsync();
            Assert.False(third.HasRun); // nothing is left to do
        }

        [AvaloniaFact]
        public async Task After_a_long_break_what_is_on_this_pc_is_finished_and_the_rest_is_chosen_again()
        {
            SignInBefore();
            Browse(() => { });
            _library.Chosen.AddRange(Enumerable.Range(0, 5).Select(i => ($"{i}.jpg", "PHOTO", Photo(i))));
            MainViewModel model = new(Services());
            await model.StartAsync();
            await Pick(model);
            _library.Fail = path => path == "/v1/uploads" ? HttpStatusCode.TooManyRequests : null; // copies wait on this PC
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            History history = _services[0].History;
            await Until(() => history.Pending(1).Count(p => p.CopyFile != null) >= 2);
            model.Dispose();
            await run;
            int copies = history.Pending(1).Count(p => p.CopyFile != null);
            Assert.Empty(_library.Names);

            _library.Fail = path => path == "/v1/mediaItems" ? HttpStatusCode.NotFound : null; // weeks later
            using MainViewModel again = new(Services());
            string told = "";
            again.Notify += (_, text) => told = text;
            await again.StartAsync();
            Assert.InRange(_library.Names.Count(), copies, 4);
            int left = 5 - _library.Names.Count();
            Assert.Contains($"{left} photo", again.Error);
            Assert.Contains("6 May 2024", again.Error);
            Assert.Equal(again.Error, told);
            Assert.False(again.CanRetry);

            _library.Fail = _ => null;
            await Pick(again);
            Assert.Equal(left.ToString(), again.CountText);
            await again.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Equal(5, _library.Names.Count());
            again.OpenHistoryCommand.Execute(null);
            Assert.Equal(5, again.HistoryRows.Count);
            Assert.Contains("5 photos done", again.HistoryText);
            again.HistoryRows[0].ToggleCommand.Execute(null);
            Assert.Contains(again.HistoryRows[0].Steps, s => s.What.Contains("confirmed"));
        }

        [AvaloniaFact]
        public async Task A_full_computer_and_a_missing_drive_are_waited_for()
        {
            SignInBefore();
            Browse(() => { });
            string drive = Path.Combine(_dir, "drive"), away = drive + "-away";
            _library.Chosen.AddRange(Enumerable.Range(0, 2).Select(i => ("same.jpg", "PHOTO", Photo(i))));
            using MainViewModel model = new(Services());
            List<string> told = new();
            model.Notify += (_, text) => told.Add(text);
            await model.StartAsync();
            model.KeepOriginals(drive);
            Assert.True(model.KeepsOriginals);
            await Pick(model);
            _free = 1_000_000_000;
            Directory.Move(drive, away);
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            await Until(() => model.RunTitle == "THIS COMPUTER IS FULL");
            Assert.Equal(0, _library.Downloads);
            _free = long.MaxValue;
            await Until(() => model.RunTitle == "WAITING FOR YOUR DRIVE...");
            Assert.Empty(_library.Names);
            Directory.Move(away, drive);
            await run;
            Assert.Equal("FINISHED", model.RunTitle);
            Assert.Contains(told, t => t.Contains("2.0 GB"));
            Assert.Equal(_library.Chosen.Select(c => c.Bytes.Length).Order(), Directory.GetFiles(Path.Combine(drive, "2024")).Select(f => (int)new FileInfo(f).Length).Order());
        }

        [AvaloniaFact]
        public async Task The_history_of_earlier_versions_is_taken_over()
        {
            Directory.CreateDirectory(Path.Combine(Data, "thumbnails"));
            File.WriteAllBytes(Path.Combine(Data, "thumbnails", "AB.jpg"), Photo(1));
            File.WriteAllText(Path.Combine(Data, "history.json"), """[{"Name":"a.jpg","Hash":"AB","Before":1000,"After":400,"Taken":"2024-05-06T07:08:09","FinishedUtc":"2026-12-25T16:00:00Z","CopyLink":"https://photos.google.com/a","LocationRemoved":true,"Source":"google:1","OriginalDeleted":false}]""");
            using MainViewModel model = new(Services());
            await model.StartAsync();
            OriginalRow row = Assert.Single(model.Originals);
            Assert.Equal(("a.jpg", true, true), (row.Name, row.LocationRemoved, row.HasCopy));
            Assert.NotNull(row.Thumbnail);
            Assert.False(File.Exists(Path.Combine(Data, "history.json")));
            Assert.Single(new MainViewModel(Services()).Originals);
        }

        [AvaloniaFact]
        public async Task An_expired_connection_keeps_the_rest_for_after_connecting_again()
        {
            SignInBefore();
            Browse(() => { });
            _library.Chosen.AddRange(Enumerable.Range(0, 3).Select(i => ($"{i}.jpg", "PHOTO", Photo(i))));
            using MainViewModel model = new(Services());
            string told = "";
            model.Notify += (title, _) => told = title;
            _library.ShortTokens = true;
            await model.StartAsync();
            await Pick(model);
            _library.Expired = true;
            await model.StartShrinkingCommand.ExecuteAsync(null);
            Assert.Contains("Connect again", model.Error);
            Assert.Equal(("Blazzz needs you", false), (told, model.CanRetry));

            _library.Expired = false;
            await model.SignInCommand.ExecuteAsync(null);
            Assert.Equal("FINISHED", model.RunTitle);
            Assert.Equal(3, _library.Names.Count());
        }

        [AvaloniaFact]
        public async Task Closing_the_window_during_a_run_only_hides_it()
        {
            using MainViewModel model = new(Services());
            MainWindow window = new() { DataContext = model };
            window.Show();
            await model.AddPhotosAsync(new[] { Zip(3) });
            Task run = model.StartShrinkingCommand.ExecuteAsync(null);
            window.Close();
            Assert.False(window.IsVisible);
            Assert.True(model.IsRunning);
            await run;
            Assert.Equal("FINISHED", model.RunTitle);
            new Notice("a", "b", () => { }).Show();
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
            model.ChooseGuideCommand.Execute(model.Guides[2]);
            model.SearchText = " Summer ";
            await Pick(model);

            Assert.Equal((2, "", "Summer", "2000"), (model.Step, model.Error, copied, _library.MaxPhotos));
            Assert.Contains("Summer", model.GuideSteps[0].Text);
            Assert.EndsWith("/picker/s/autoclose", _opened[^1]);
            Assert.False(model.IsOnGooglePage);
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
            Assert.All(Directory.GetFiles(Folder, "*", SearchOption.AllDirectories), f => Assert.Contains("history", Path.GetFileName(f))); // no photo is left on this PC

            // Choosing the same photos again doesn't do them twice.
            await Pick(model);
            Assert.Equal("1", model.CountText);
            using MainViewModel again = new(Services());
            Assert.All(again.Originals, o => Assert.True(o.LocationRemoved)); // the warning survives a restart
        }

        [Theory]
        [InlineData("chrome", "Google Photos", true)]
        [InlineData("msedge", "Sign in - Google Accounts", true)]
        [InlineData("chrome", "Google Photos - Google Chrome", false)]
        [InlineData("msedge", "Mail and 2 more pages - Personal - Microsoft\u200b Edge", false)]
        [InlineData("chrome", "", false)]
        [InlineData("firefox", "Google Photos", false)]
        public void Only_a_page_without_tabs_is_moved_and_closed(string browser, string title, bool isPage) =>
            Assert.Equal(isPage, GooglePage.IsPageTitle(browser, title));

        [AvaloniaFact]
        public async Task The_steps_stay_visible_while_a_google_page_is_open_and_it_can_be_opened_again()
        {
            _key = new GoogleClient("id", "secret");
            _library.Chosen.Add(("a.jpg", "PHOTO", Photo(1)));
            using MainViewModel model = new(Services());
            MainWindow window = new() { DataContext = model, Width = 1280, Height = 800 };
            window.Show();
            Task connect = model.SignInCommand.ExecuteAsync(null);
            Assert.True(model.IsOnGooglePage);
            Assert.Equal(3, model.GuideSteps.Count);
            model.CancelGooglePageCommand.Execute(null);
            await connect;
            Assert.False(model.IsOnGooglePage);

            Browse(() => { });
            await model.SignInCommand.ExecuteAsync(null);
            Browse(); // the person looks around and doesn't press Done yet
            model.ChooseGuideCommand.Execute(model.Guides[2]);
            model.SearchText = "Summer in Italy";
            Task choose = Pick(model);
            await Until(() => _opened[^1].EndsWith("/autoclose"));
            Assert.True(model.IsOnGooglePage);
            Avalonia.PixelRect area = model.GooglePage.Area!()!.Value;
            Assert.True(area is { X: >= 330, Width: > 900, Height: > 700 }, area.ToString());

            int opened = _opened.Count;
            Browse(() => { });
            model.ShowGooglePageCommand.Execute(null);
            await choose;
            Assert.Equal((opened + 1, 2, false), (_opened.Count, model.Step, model.IsOnGooglePage));
            Assert.Null(model.GooglePage.Area!());
            window.Close();
        }

        [AvaloniaFact]
        public async Task Choosing_can_be_cancelled_and_photos_that_do_not_arrive_can_be_tried_again()
        {
            SignInBefore();
            Browse();
            using MainViewModel model = new(Services());
            await model.StartAsync();
            Task choosing = Pick(model);
            Assert.True(model.IsChoosing);
            await Task.Delay(200);
            model.CancelGooglePageCommand.Execute(null);
            await choosing;
            Assert.Equal((false, 1, "", true), (model.IsChoosing, model.Step, model.Error, model.CanChoose));
            Assert.True(_library.SessionClosed);

            _library.Chosen.AddRange(new[] { ("a.jpg", "PHOTO", Photo(1)), ("b.jpg", "PHOTO", Photo(2)) });
            _library.Fail = path => path == "/pick/1=d" ? HttpStatusCode.NotFound : null;
            Browse(() => { });
            await Pick(model);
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
            await Pick(model);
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
            Assert.Empty(Directory.GetFiles(other, "*.jpg", SearchOption.AllDirectories)); // unpacked one at a time, when its turn comes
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
