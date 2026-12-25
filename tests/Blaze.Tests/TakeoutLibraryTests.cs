using System.IO.Compression;
using Newtonsoft.Json.Linq;

namespace Blaze.Tests
{
    public sealed class TakeoutLibraryTests : IDisposable
    {
        private const string ROOT = "Takeout/Google Photos/";
        private readonly string _dir = Directory.CreateTempSubdirectory("blaze-takeout-").FullName;

        public void Dispose() => Directory.Delete(_dir, true);

        private string Zip(string name, params (string Path, byte[] Bytes)[] files)
        {
            string path = Path.Combine(_dir, name);
            using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
            foreach ((string entry, byte[] bytes) in files)
            {
                using Stream s = zip.CreateEntry(ROOT + entry).Open();
                s.Write(bytes);
            }

            return path;
        }

        /// <summary>Different content for every seed.</summary>
        private static byte[] Data(int size, int seed)
        {
            byte[] bytes = new byte[size];
            new Random(seed).NextBytes(bytes);
            return bytes;
        }

        private static byte[] Details(string title, Action<JObject>? more = null)
        {
            JObject json = new()
            {
                ["title"] = title, ["description"] = "", ["url"] = "https://photos.google.com/photo/" + title,
                ["photoTakenTime"] = new JObject { ["timestamp"] = "1714979289" },
            };
            more?.Invoke(json);
            return System.Text.Encoding.UTF8.GetBytes(json.ToString());
        }

        private static byte[] Album(string title) => System.Text.Encoding.UTF8.GetBytes(new JObject { ["title"] = title, ["description"] = "" }.ToString());

        [Fact]
        public void A_photo_in_a_year_folder_and_an_album_in_another_zip_is_one_item()
        {
            byte[] big = Data(5000, 1);
            string a = Zip("a.zip", ("Photos from 2024/IMG_1.jpg", big), ("Photos from 2024/clip.mp4", Data(9000, 2)), ("Photos from 2024/clip.mp4.supplemental-metadata.json", Details("clip.mp4")));
            string b = Zip("b.zip", ("Photos from 2024/IMG_1.jpg.supplemental-metadata.json", Details("IMG_1.jpg", j => j["description"] = "Beach")),
                ("Trip/metadata.json", Album("Trip: Japan 2024")), ("Trip/IMG_1.jpg", big));

            TakeoutLibrary library = TakeoutLibrary.Read(new[] { a, b });

            Assert.Equal(new[] { "clip.mp4", "IMG_1.jpg" }, library.Largest(null).Select(i => i.Name));
            LibraryItem photo = Assert.Single(library.Largest(MediaKind.Photo));
            Assert.Equal(("Beach", 5000L, null), (photo.Description, photo.Size, photo.NotYet));
            Assert.Equal(new DateTime(2024, 5, 6, 7, 8, 9), photo.TakenUtc);
            Assert.Equal("https://photos.google.com/photo/IMG_1.jpg", photo.Link);
            Assert.Equal("Trip: Japan 2024", Assert.Single(photo.Albums));
            Assert.Equal(5000, Assert.Single(library.Albums).Size);
            Assert.NotNull(Assert.Single(library.Largest(MediaKind.Video)).NotYet);

            string copy = Path.Combine(_dir, "copy.jpg");
            photo.ExtractTo(copy);
            Assert.Equal(big, File.ReadAllBytes(copy));
        }

        [Fact]
        public void Details_are_found_under_every_name_google_gives_them()
        {
            string longName = "PXL_20240506_070809123.PORTRAIT.ORIGINAL.jpg"; // 44 characters
            string veryLong = "a_very_long_name_that_someone_gave_to_this_picture_of_the_sea.jpg";
            string zip = Zip("a.zip",
                ("Photos from 2024/IMG.jpg", Data(10, 1)), ("Photos from 2024/IMG.jpg.supplemental-metadata.json", Details("first")),
                ("Photos from 2024/IMG(1).jpg", Data(10, 2)), ("Photos from 2024/IMG.jpg.supplemental-metadata(1).json", Details("second")),
                ("Photos from 2024/old.jpg", Data(10, 3)), ("Photos from 2024/old.jpg.json", Details("old")),
                ("Photos from 2024/" + longName, Data(10, 4)), ("Photos from 2024/" + longName + ".s.json", Details("cut")),
                ("Photos from 2024/" + veryLong, Data(10, 5)), ("Photos from 2024/" + veryLong[..46] + ".json", Details("very cut")),
                ("Photos from 2024/none.jpg", Data(10, 6)));

            Assert.Equal(new[] { "cut", "first", "none.jpg", "old", "second", "very cut" },
                TakeoutLibrary.Read(new[] { zip }).Items.Select(i => i.Name).Order(StringComparer.Ordinal));
        }

        [Fact]
        public void Live_photos_edits_and_other_formats_say_why_they_wait()
        {
            string zip = Zip("a.zip",
                ("Photos from 2024/live.jpg", Data(100, 1)), ("Photos from 2024/live.jpg.json", Details("live.jpg")), ("Photos from 2024/live.MP4", Data(50, 2)),
                ("Photos from 2024/pixel.MP.jpg", Data(100, 3)), ("Photos from 2024/pixel.MP.jpg.json", Details("pixel.MP.jpg")), ("Photos from 2024/pixel.MP", Data(40, 4)),
                ("Photos from 2024/edit.jpg", Data(100, 5)), ("Photos from 2024/edit.jpg.json", Details("edit.jpg")), ("Photos from 2024/edit-bearbeitet.jpg", Data(90, 6)),
                ("Photos from 2024/i.heic", Data(100, 7)), ("Photos from 2024/i.heic.json", Details("i.heic")));

            Dictionary<string, LibraryItem> items = TakeoutLibrary.Read(new[] { zip }).Items.ToDictionary(i => i.Name);

            Assert.Equal(4, items.Count);
            Assert.Equal((150L, "Live Photo"), (items["live.jpg"].Size, items["live.jpg"].NotYet));
            Assert.Equal((100L, null), (items["pixel.MP.jpg"].Size, items["pixel.MP.jpg"].NotYet));
            Assert.Equal("Edited in Google Photos", items["edit.jpg"].NotYet);
            Assert.Equal("HEIC comes later", items["i.heic"].NotYet);
        }

        [Fact]
        public void Trash_and_other_peoples_photos_are_left_out()
        {
            string zip = Zip("a.zip",
                ("Shared/metadata.json", Album("Shared")),
                ("Shared/mine.jpg", Data(10, 1)), ("Shared/mine.jpg.json", Details("mine.jpg")),
                ("Shared/theirs.jpg", Data(10, 2)), ("Shared/theirs.jpg.json", Details("theirs.jpg", j => j["googlePhotosOrigin"] = new JObject { ["fromSharedAlbum"] = new JObject() })),
                ("Papierkorb/gone.jpg", Data(10, 3)), ("Papierkorb/gone.jpg.json", Details("gone.jpg", j => j["trashed"] = true)));

            TakeoutLibrary library = TakeoutLibrary.Read(new[] { zip });

            Assert.Equal("mine.jpg", Assert.Single(library.Items).Name);
            Assert.Equal(1, library.FromOthers);
        }

        [Fact]
        public void Year_folders_are_not_albums_in_other_languages_either()
        {
            string zip = Zip("a.zip", ("Fotos von 2023/a.jpg", Data(10, 1)), ("Trip 2023/metadata.json", Album("Trip 2023")), ("Trip 2023/b.jpg", Data(20, 2)));
            Assert.Equal("Trip 2023", Assert.Single(TakeoutLibrary.Read(new[] { zip }).Albums).Title);
        }

        [Fact]
        public void The_wrong_file_is_explained()
        {
            string text = Path.Combine(_dir, "half.zip");
            File.WriteAllText(text, "half a download");
            Assert.Contains("half.zip", Assert.Throws<InvalidDataException>(() => TakeoutLibrary.Read(new[] { text })).Message);
            string empty = Zip("empty.zip", ("notes/readme.txt", Data(5, 1)));
            Assert.Contains("Takeout", Assert.Throws<InvalidDataException>(() => TakeoutLibrary.Read(new[] { empty })).Message);
        }
    }
}
