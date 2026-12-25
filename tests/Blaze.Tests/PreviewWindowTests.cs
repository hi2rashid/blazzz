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

    /// <summary>The whole preview on generated photos. Set BLAZE_SHOTS to a folder to get pictures of the window.</summary>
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

        /// <summary>What the Google Photos website gives for several photos: one .zip, here with four photos and a video.</summary>
        private string MakeZip()
        {
            string path = Path.Combine(_dir, "Photos-001.zip");
            using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
            for (int i = 0; i < 4; i++)
            {
                using MagickImage image = new($"plasma:hsl({i * 80},70%,60%)-hsl({i * 80 + 60},60%,25%)", new MagickReadSettings { Width = (uint)(1200 + i * 60), Height = 900 });
                image.AddNoise(NoiseType.Gaussian, 0.2);
                image.Quality = 96;
                using Stream s = zip.CreateEntry($"IMG_{i:00}.jpg").Open();
                s.Write(image.ToByteArray(MagickFormat.Jpeg));
            }

            zip.CreateEntry("VID_01.mp4");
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
        public async Task A_batch_can_be_tried_and_compared()
        {
            MainViewModel model = new(Path.Combine(_dir, "out"));
            MainWindow window = new() { DataContext = model };
            window.Show();
            Shot(window, "1-start");
            string zip = MakeZip();
            byte[] before = File.ReadAllBytes(zip);
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.Progress) && model.Progress is > 40 and < 50)
                {
                    Shot(window, "2-working");
                }
            };

            await model.TryPhotosAsync(new[] { zip });
            Shot(window, "3-done");

            Assert.Equal("", model.Error);
            Assert.Contains("not JPEG photos: 1.", model.Message);
            Assert.Equal(4, model.Tries.Count);
            Assert.All(model.Tries, t => Assert.NotNull(t.Thumbnail));
            Assert.All(model.Tries.SelectMany(t => t.Cells), c => Assert.True(c.IsGood, c.Detail));
            Assert.Contains("smaller", model.Totals[0].Saving);
            string output = Assert.Single(Directory.GetDirectories(Path.Combine(_dir, "out")));
            Assert.All(new[] { "Original", "Balanced", "Optimal", "Maximum" }, f => Assert.Equal(4, Directory.GetFiles(Path.Combine(output, f)).Length));
            Assert.Equal(before, File.ReadAllBytes(zip));

            await model.CompareCommand.ExecuteAsync(model.Tries[0].Cells[2]);
            Assert.Equal(model.Comparison!.Before.PixelSize, model.Comparison.After.PixelSize);
            Shot(window, "4-compare");
            model.CloseComparisonCommand.Execute(null);
            Assert.Null(model.Comparison);
            window.Close();
        }

        [AvaloniaFact]
        public async Task Stopping_keeps_what_is_done()
        {
            MainViewModel model = new(Path.Combine(_dir, "out"));
            model.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(model.Progress) && model.Progress > 0)
                {
                    model.StopCommand.Execute(null);
                }
            };

            await model.TryPhotosAsync(new[] { MakeZip() });

            Assert.Equal("Stopped.", model.Message);
            Assert.True(model.IsIdle);
            Assert.True(model.Tries[0].Cells[0].IsGood);
            Assert.Equal("Not done", model.Tries[^1].Cells[2].Status);
        }

        [AvaloniaFact]
        public async Task Wrong_files_and_too_many_photos_are_explained()
        {
            string bad = Path.Combine(_dir, "bad.zip"), text = Path.Combine(_dir, "a.txt"), photo = Path.Combine(_dir, "a.jpg");
            File.WriteAllText(bad, "x");
            File.WriteAllText(text, "x");
            File.WriteAllText(photo, "x");
            MainViewModel model = new(_dir);

            await model.TryPhotosAsync(new[] { bad });
            Assert.Contains("bad.zip", model.Error);
            await model.TryPhotosAsync(new[] { text });
            Assert.Contains("no JPEG", model.Error);
            await model.TryPhotosAsync(Enumerable.Repeat(photo, 51).ToList());
            Assert.Contains("at most 50", model.Error);
            Assert.True(model.IsIdle);
            Assert.False(model.HasTries);
        }
    }
}
