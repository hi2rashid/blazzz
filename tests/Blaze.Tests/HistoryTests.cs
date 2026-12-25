using System.Diagnostics;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace Blaze.Tests
{
    public sealed class HistoryTests : IDisposable
    {
        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-history-").FullName;

        public void Dispose() => Directory.Delete(_dir, true);

        private string In(string name) => Path.Combine(_dir, name);

        private static PhotoFile Photo(string name, string? source = null) => new(name, "", 1000, MediaKind.Photo) { Hash = source == null ? "hash-" + name : "", Source = source, LocationRemoved = source != null };

        /// <summary>A real process that is killed, then started again. "+" is right after a step was written, "-" right before.</summary>
        [Theory]
        [InlineData("Downloading-", 1, 1)]
        [InlineData("Downloading+", 1, 1)]
        [InlineData("half", 2, 1)]
        [InlineData("Downloaded-", 2, 1)]
        [InlineData("Downloaded+", 1, 1)]
        [InlineData("Compressing-", 1, 1)]
        [InlineData("Compressing+", 1, 1)]
        [InlineData("Shrunk-", 1, 1)]
        [InlineData("Shrunk+", 1, 1)]
        [InlineData("Uploading-", 1, 1)]
        [InlineData("Uploading+", 1, 1)]
        [InlineData("Confirmed-", 1, 2)]
        [InlineData("Confirmed+", 1, 1)]
        public void Killed_at_any_step_nothing_is_lost_done_twice_or_uploaded_twice(string moment, int downloads, int uploads)
        {
            foreach (int count in new[] { 1, 3 })
            {
                string root = In(count.ToString());
                foreach (string folder in new[] { "library", "google", "kept" })
                {
                    Directory.CreateDirectory(Path.Combine(root, folder));
                }

                for (int i = 0; i < count; i++)
                {
                    using MagickImage image = new($"plasma:red-blue", new MagickReadSettings { Width = 500, Height = 400 + (uint)i });
                    image.AddNoise(NoiseType.Gaussian, 0.2);
                    image.Quality = 97;
                    image.Write(Path.Combine(root, "library", i + ".jpg"), MagickFormat.Jpeg);
                }

                Assert.NotEqual(0, Run(root, moment));
                Assert.Equal(0, Run(root, ""));

                Assert.Equal(count, Directory.GetFiles(Path.Combine(root, "google")).Length);
                Assert.Equal(count, Directory.GetFiles(Path.Combine(root, "kept"), "*.jpg", SearchOption.AllDirectories).Length);
                Assert.Empty(Directory.GetFiles(Path.Combine(root, "work"), "*", SearchOption.AllDirectories));
                using History history = new(Path.Combine(root, "history.db"));
                Assert.Null(history.OpenRun());
                Assert.Equal(count, history.Photos.Count);
                if (count == 1)
                {
                    Assert.Equal((downloads, uploads), (File.ReadAllLines(Path.Combine(root, "downloads.log")).Length, File.ReadAllLines(Path.Combine(root, "uploads.log")).Length));
                    // What was finished before the crash isn't made again.
                    int shrinks = history.Events(history.Photos[0].Id).Count(e => e.What == "Shrunk");
                    Assert.Equal(1, shrinks);
                }
            }
        }

        private static int Run(string root, string moment)
        {
            using Process process = Process.Start(new ProcessStartInfo("dotnet", new[] { Path.Combine(AppContext.BaseDirectory, "Blaze.Crash.dll"), root, moment }) { RedirectStandardError = true })!;
            string errors = process.StandardError.ReadToEnd();
            process.WaitForExit();
            Assert.Equal("", errors);
            return process.ExitCode;
        }

        [Fact]
        public void A_damaged_or_missing_history_comes_back_from_its_backup()
        {
            string path = In("history.db"), backup = In("backup/history.db");
            using (History history = new(path, backup))
            {
                Assert.Null(history.Problem);
                history.StartRun(new SavedRun(), new[] { Photo("a.jpg") }, Array.Empty<PhotoFile>());
                history.Confirmed("hash-a.jpg", "id", "https://photos.google.com/a");
                history.Backup(backup);
                history.Backup(backup);
            }

            byte[] bytes = File.ReadAllBytes(path);
            for (int i = 0; i < bytes.Length; i += 3)
            {
                bytes[i] ^= 0x55;
            }

            File.WriteAllBytes(path, bytes);
            using (History history = new(path, backup))
            {
                Assert.Contains("damaged", history.Problem);
                Assert.Equal("a.jpg", Assert.Single(history.Photos).Name);
            }

            Assert.Single(Directory.GetFiles(_dir, "*.damaged-*")); // kept, just in case
            File.Delete(path);
            using (History history = new(path, backup))
            {
                Assert.Contains("missing", history.Problem);
                Assert.Single(history.Photos);
            }
        }

        [Fact]
        public void Every_photo_stays_with_its_reason_and_can_be_listed()
        {
            using History history = new(In("history.db"));
            PhotoFile[] photos = { Photo("done.jpg", "google:1"), Photo("failed.jpg", "google:2"), Photo("left.jpg", "google:3") };
            SavedRun run = history.StartRun(new SavedRun { Session = "s", Paths = new[] { "x" }, SessionEndsUtc = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc) }, photos, new[] { Photo("b.heic", "google:4") with { NotYet = "HEIC coming soon" } });
            Assert.Equal(("s", "x", 2027), (history.OpenRun()!.Session, history.OpenRun()!.Paths[0], history.OpenRun()!.SessionEndsUtc!.Value.Year));
            history.Shrunk("google:1", "f", "h", 400, 10, 20, "Optimal", null);
            history.Confirmed("google:1", "id", null);
            history.Step("google:2", PhotoState.Failed, "=broken, \"really\"");
            Assert.Equal((3, 1), history.Progress(run.Id));
            Assert.Equal(2, history.Pending(run.Id).Count);
            history.EndRun(run.Id, "Stopped");
            Assert.Null(history.OpenRun());
            Assert.Equal(1, history.Left(run.Id).Count);
            Assert.Equal(new HistoryTotals(1, 1, 1, 1, 1, 1, 1000, 400), history.Totals());
            Assert.Equal("HEIC coming soon", Assert.Single(history.List(HistoryFilter.Skipped, 10)).Note);
            Assert.Equal(new[] { "Chosen", "Shrunk", "Confirmed" }, history.Events(history.Photos[0].Id).Select(e => e.What));

            // Chosen again, and Google calls it differently: still the same photo, with its whole story.
            history.StartRun(new SavedRun(), new[] { Photo("left.jpg", "google:33") }, Array.Empty<PhotoFile>());
            Assert.Equal(4, history.List(HistoryFilter.All, 10).Count);
            Assert.Equal(new[] { "Chosen", "Stopped", "Chosen" }, history.Events(history.Get("google:33")!.Id).Select(e => e.What));

            history.Export(In("list.csv"));
            string list = File.ReadAllText(In("list.csv"));
            Assert.Contains("\"'=broken, \"\"really\"\"\"", list); // not a formula
            Assert.Contains("Location (removed by Google)", list);
        }
    }
}
