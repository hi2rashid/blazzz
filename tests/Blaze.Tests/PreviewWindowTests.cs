using System.IO.Compression;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Blaze.App;
using ImageMagick;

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

    /// <summary>The whole preview on a generated export. Set BLAZE_SHOTS to a folder to get pictures of the window.</summary>
    [Collection("PowerToys")]
    public sealed class PreviewWindowTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-preview-").FullName;

        public PreviewWindowTests() => PowerToys.OverridePath = "";

        public void Dispose()
        {
            PowerToys.OverridePath = null;
            Directory.Delete(_dir, true);
        }

        private string MakeExport()
        {
            string path = Path.Combine(_dir, "takeout-001.zip");
            using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
            void Add(string name, byte[] bytes)
            {
                using Stream s = zip.CreateEntry("Takeout/Google Photos/" + name).Open();
                s.Write(bytes);
            }

            Add("Family/metadata.json", "{\"title\":\"Family weekend\"}"u8.ToArray());
            Add("Desert/metadata.json", "{\"title\":\"Desert trip\"}"u8.ToArray());
            for (int i = 0; i < 12; i++)
            {
                using MagickImage image = new($"gradient:hsl({i * 30},70%,60%)-hsl({i * 30 + 60},60%,25%)", new MagickReadSettings { Width = (uint)(1200 + i * 60), Height = 900 });
                image.AddNoise(NoiseType.Gaussian, 0.4);
                image.Quality = 96;
                byte[] jpeg = image.ToByteArray(MagickFormat.Jpeg);
                Add($"Photos from 2024/IMG_{i:00}.jpg", jpeg);
                Add($"{(i % 3 == 0 ? "Family" : "Desert")}/IMG_{i:00}.jpg", jpeg);
            }

            byte[] video = new byte[9_000_000];
            new Random(1).NextBytes(video);
            Add("Photos from 2024/VID_01.mp4", video);
            Add("Photos from 2024/IMG_99.heic", video[..3_000_000]);
            return path;
        }

        private static void Shot(MainWindow window, string name)
        {
            Dispatcher.UIThread.RunJobs();
            if (Environment.GetEnvironmentVariable("BLAZE_SHOTS") is string folder)
            {
                window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"));
            }
        }

        [AvaloniaFact]
        public async Task An_export_can_be_explored_and_tried()
        {
            MainViewModel model = new(Path.Combine(_dir, "out"));
            MainWindow window = new() { DataContext = model };
            window.Show();
            Shot(window, "1-start");

            string export = MakeExport();
            byte[] before = File.ReadAllBytes(export);
            await model.ReadExportAsync(new[] { export });
            Shot(window, "2-largest");

            Assert.Equal("", model.Error);
            Assert.Equal(10, model.Files.Count);
            Assert.False(model.Files[0].CanShrink); // the HEIC
            Assert.True(model.Files[1].IsSelected);
            Assert.NotNull(model.Files[1].Thumbnail);
            model.Filter = 1;
            Assert.Equal("VID_01.mp4", Assert.Single(model.Files).Name);
            model.Filter = 2;
            Assert.Equal("VID_01.mp4", model.Files[0].Name);
            Assert.Equal(new[] { "Desert trip", "Family weekend" }, model.Albums.Select(a => a.Title));
            model.Tab = 1;
            Shot(window, "3-albums");

            await model.TryAlbumCommand.ExecuteAsync(model.Albums[1]);
            Shot(window, "4-before-after");

            Assert.Equal((2, 4), (model.Tab, model.Tries.Count));
            Assert.All(model.Tries.SelectMany(t => t.Cells), c => Assert.True(c.IsGood, c.Detail));
            Assert.Contains("smaller", model.Totals[0].Saving);
            string output = Assert.Single(Directory.GetDirectories(Path.Combine(_dir, "out")));
            Assert.All(new[] { "Original", "Balanced", "Optimal", "Maximum" }, f => Assert.Equal(4, Directory.GetFiles(Path.Combine(output, f)).Length));
            Assert.Equal(before, File.ReadAllBytes(export));
            window.Close();
        }

        [AvaloniaFact]
        public async Task Stopping_keeps_what_is_done()
        {
            MainViewModel model = new(Path.Combine(_dir, "out"));
            await model.ReadExportAsync(new[] { MakeExport() });
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.Progress) && model.Progress > 0)
                {
                    model.StopCommand.Execute(null);
                }
            };

            await model.TrySelectedCommand.ExecuteAsync(null);

            Assert.Equal("Stopped.", model.Message);
            Assert.True(model.IsIdle);
            Assert.True(model.Tries[0].Cells[0].IsGood);
            Assert.Equal("Not done", model.Tries[^1].Cells[2].Status);
        }

        [AvaloniaFact]
        public async Task A_wrong_file_shows_an_error()
        {
            string bad = Path.Combine(_dir, "bad.zip");
            File.WriteAllText(bad, "x");
            MainViewModel model = new(_dir);
            await model.ReadExportAsync(new[] { bad });
            Assert.Contains("bad.zip", model.Error);
            Assert.True(model.IsIdle);
        }
    }
}
