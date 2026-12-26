using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using ImageMagick;

namespace Blaze
{
    internal enum MediaKind
    {
        Photo,
        Video,
    }

    /// <summary>One file the person chose.</summary>
    internal sealed record PhotoFile(string Name, string Path, long Size, MediaKind Kind)
    {
        /// <summary>SHA-256 of the file: the same photo is the same, whatever its name.</summary>
        public string Hash { get; init; } = "";
        /// <summary>Where it comes from, when that isn't this PC.</summary>
        public string? Source { get; init; }
        /// <summary>Tells photos apart, also before they are downloaded.</summary>
        public string Key => Source ?? Hash;
        /// <summary>Downloads or unpacks the photo to this path; null when it already is a file of its own on this PC.</summary>
        public Func<string, CancellationToken, Task<PhotoFile>>? Fetch { get; init; }
        public Func<CancellationToken, Task<byte[]?>>? FetchThumbnail { get; init; }
        public DateTime? Taken { get; init; }
        /// <summary>It came through Google, which removes the location; whether there was one is unknown.</summary>
        public bool LocationRemoved { get; init; }
        /// <summary>Why Blaze can't shrink it; null when it can.</summary>
        public string? NotYet { get; init; }
        /// <summary>Expected size at each of <see cref="QualityPreset.All"/>.</summary>
        public IReadOnlyList<long> Estimates { get; init; } = Array.Empty<long>();
        /// <summary>A small JPEG to show; null when the file can't be shown.</summary>
        public byte[]? Thumbnail { get; init; }

        public long Estimate(QualityPreset preset) => NotYet != null || Estimates.Count == 0 ? Size : Estimates[QualityPreset.All.ToList().IndexOf(preset)];
    }

    internal sealed record ScanProgress(int Found, double Fraction);

    /// <summary>
    /// Where the photos come from: chosen in Google Photos, files on this PC, or the .zip files that the Google Photos
    /// website gives for several photos.
    /// </summary>
    internal static class PhotoSource
    {
        /// <summary>As many as an album in Google Photos can have.</summary>
        public const int MAX_FILES = 20_000;
        public const string VIDEOS_LATER = "Videos coming soon";
        private const string NOT_JPEG = "Not really a JPEG photo", DAMAGED = "Damaged: it can't be opened";
        /// <summary>Google sometimes gives a smaller picture without any details. A copy of that could not replace the original.</summary>
        internal const string DATE_LOST = "Arrived without its date";
        private const string CLIP_LOST = "Live Photo: its clip would be lost";

        private static readonly string[] JPEG = { ".jpg", ".jpeg" };
        private static readonly string[] OTHER_PHOTOS = { ".heic", ".heif", ".png", ".webp", ".gif", ".avif", ".tif", ".tiff", ".bmp", ".dng" };
        private static readonly string[] VIDEOS = { ".mp4", ".mov", ".m4v", ".3gp", ".avi", ".mkv", ".webm", ".mts", ".wmv", ".mpg" };

        /// <summary>
        /// Largest first, every photo once. Photos in a .zip are unpacked one at a time, when their turn comes. A folder
        /// is a .zip that the browser has unpacked already.
        /// </summary>
        public static IReadOnlyList<PhotoFile> Open(IEnumerable<string> paths, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            List<Entry> files = new();
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Directory.Exists(path))
                {
                    files.AddRange(Directory.GetFiles(path).Where(IsMedia).Select(f => new Entry(Path.GetFileName(f), f, null, true)));
                }
                else if (IsOneOf(path, ".zip"))
                {
                    files.AddRange(Entries(path));
                }
                else if (KindOf(path) != null)
                {
                    files.Add(new Entry(Path.GetFileName(path), path, null, false));
                }

                if (files.Count > MAX_FILES)
                {
                    throw new InvalidDataException($"That is more than {MAX_FILES:N0} files. Choose fewer at a time.");
                }
            }

            if (files.Count == 0)
            {
                throw new InvalidDataException($"There are no photos in what you chose. {AppName.NAME} takes photos, or the .zip file from the Google Photos website.");
            }

            return Read(files, progress, cancellationToken);
        }

        /// <summary>The photo as Google delivered it.</summary>
        public static PhotoFile ReadDownloaded(PhotoFile photo, string path, bool hasClip)
        {
            PhotoFile file = Read(photo.Name, path, new HashSet<string>(), estimate: false);
            return file with
            {
                NotYet = file.NotYet ?? (hasClip ? CLIP_LOST : null), Estimates = photo.Estimates,
                Source = photo.Source, LocationRemoved = photo.LocationRemoved, Fetch = photo.Fetch, FetchThumbnail = photo.FetchThumbnail,
            };
        }

        /// <summary>What the name already tells about why Blaze can't shrink a photo.</summary>
        public static string? NotYet(string name) =>
            name.EndsWith(AppName.COPY_ENDING, StringComparison.OrdinalIgnoreCase) ? "Already a smaller copy"
            : IsOneOf(name, JPEG) ? null : $"{Path.GetExtension(name).TrimStart('.').ToUpperInvariant()} coming soon";

        /// <summary>The name with an ending that fits, when Google's has none.</summary>
        public static string NameFor(string? name, string? mimeType)
        {
            name = string.IsNullOrWhiteSpace(name) ? "photo" : name;
            string type = mimeType?.Split('/')[^1].ToLowerInvariant() ?? "";
            return KindOf(name) == MediaKind.Photo ? name : name + "." + (type is "jpeg" or "" ? "jpg" : type);
        }

        private static IReadOnlyList<PhotoFile> Read(List<Entry> files, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            HashSet<string> clips = files.Where(f => IsOneOf(f.Name, VIDEOS)).Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, PhotoFile> found = new();
            int done = 0;
            object gate = new();
            // Opening a .zip reads its whole list of files, so every thread keeps them open.
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = cancellationToken },
                () => new Dictionary<string, ZipArchive>(), (file, _, zips) =>
            {
                PhotoFile photo = file.FromGoogle ? ReadDownloaded(file, zips, clips) : Read(file.Name, file.Path, clips);
                lock (gate)
                {
                    found.TryAdd(photo.Hash, photo);
                    progress?.Report(new ScanProgress(found.Count, (double)++done / files.Count));
                }

                return zips;
            }, zips =>
            {
                foreach (ZipArchive zip in zips.Values)
                {
                    zip.Dispose();
                }
            });
            return found.Values.OrderByDescending(p => p.Size).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        }

        /// <param name="Path">Of the photo, or of the .zip it is in.</param>
        /// <param name="Number">Which file in the .zip: names can repeat, or point outside a folder.</param>
        /// <param name="FromGoogle">Downloaded from the Google Photos website, so it may have lost something on the way.</param>
        private sealed record Entry(string Name, string Path, int? Number, bool FromGoogle);

        private static List<Entry> Entries(string zipPath)
        {
            try
            {
                using ZipArchive zip = ZipFile.OpenRead(zipPath);
                return zip.Entries.Select((e, i) => new Entry(e.Name, zipPath, i, true)).Where(e => KindOf(e.Name) != null).ToList();
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException($"{Path.GetFileName(zipPath)} is not a complete .zip file. Download it again.");
            }
        }

        /// <summary>
        /// An album can have thousands of photos, so this reads each one once, in memory, and guesses the savings from its
        /// pixels. The picture is made when it is shown.
        /// </summary>
        private static PhotoFile ReadDownloaded(Entry entry, Dictionary<string, ZipArchive> zips, HashSet<string> clips)
        {
            ZipArchiveEntry? packed = null;
            if (entry.Number is int number)
            {
                if (zips.TryGetValue(entry.Path, out ZipArchive? zip) == false)
                {
                    zips[entry.Path] = zip = ZipFile.OpenRead(entry.Path);
                }

                packed = zip.Entries[number];
            }

            bool video = KindOf(entry.Name) == MediaKind.Video;
            string? notYet = video ? VIDEOS_LATER : NotYet(entry.Name) ?? (clips.Contains(Path.GetFileNameWithoutExtension(entry.Name)) ? CLIP_LOST : null);
            PhotoFile photo = new(entry.Name, packed == null ? entry.Path : "", packed?.Length ?? new FileInfo(entry.Path).Length, video ? MediaKind.Video : MediaKind.Photo) { NotYet = notYet };
            if (video || IsOneOf(entry.Name, JPEG) == false)
            {
                return photo with
                {
                    Hash = packed == null ? "file:" + entry.Path : $"zip:{packed.Crc32:X8}{packed.Length}",
                    FetchThumbnail = video ? null : _ => Task.Run(() => PictureOf(entry)),
                };
            }

            byte[] bytes = Bytes(entry, packed);
            photo = photo with { Hash = Convert.ToHexString(SHA256.HashData(bytes)), FetchThumbnail = _ => Task.Run(() => PictureOf(entry)) };
            try
            {
                using MagickImage image = new();
                image.Ping(bytes);
                IExifProfile? exif = image.GetExifProfile();
                photo = photo with
                {
                    Taken = TakenTime(image), LocationRemoved = exif?.GetValue(ExifTag.GPSLatitude) == null,
                    NotYet = notYet ?? (image.Format is not (MagickFormat.Jpeg or MagickFormat.Jpg) ? NOT_JPEG : TakenTime(image) == null ? DATE_LOST : null),
                    Estimates = QualityPreset.All.Select(p => PhotoShrinker.RoughEstimate(photo.Size, (double)image.Width * image.Height, p)).ToList(),
                };
            }
            catch (MagickException)
            {
                photo = photo with { NotYet = notYet ?? DAMAGED };
            }

            return packed == null ? photo with { Thumbnail = Picture(bytes) } : photo with { Fetch = (to, token) => Task.Run(() => Unpack(entry, photo, to), token) };
        }

        private static byte[] Bytes(Entry entry, ZipArchiveEntry? packed)
        {
            if (packed == null)
            {
                return File.ReadAllBytes(entry.Path);
            }

            using MemoryStream bytes = new((int)packed.Length);
            using Stream stream = packed.Open();
            stream.CopyTo(bytes);
            return bytes.ToArray();
        }

        private static byte[]? PictureOf(Entry entry)
        {
            using ZipArchive? zip = entry.Number == null ? null : ZipFile.OpenRead(entry.Path);
            return Picture(Bytes(entry, zip?.Entries[entry.Number!.Value]));
        }

        private static byte[]? Picture(byte[] photo)
        {
            try
            {
                using MagickImage image = new(photo);
                return ScreenPicture.Thumbnail(image);
            }
            catch (MagickException)
            {
                return null;
            }
        }

        private static PhotoFile Unpack(Entry entry, PhotoFile photo, string to)
        {
            using (ZipArchive zip = ZipFile.OpenRead(entry.Path))
            {
                zip.Entries[entry.Number!.Value].ExtractToFile(to + ".part", true);
            }

            if (Disk.Settle(to + ".part") != photo.Hash)
            {
                throw new IOException($"{Path.GetFileName(entry.Path)} has changed");
            }

            File.Move(to + ".part", to, true);
            return photo with { Path = to, Thumbnail = Picture(File.ReadAllBytes(to)) };
        }

        private static PhotoFile Read(string name, string path, HashSet<string> clips, bool estimate = true)
        {
            using FileStream stream = File.OpenRead(path);
            PhotoFile file = new(name, path, stream.Length, KindOf(name) ?? MediaKind.Photo) { Hash = Convert.ToHexString(SHA256.HashData(stream)) };
            if (file.Kind == MediaKind.Video)
            {
                return file with { NotYet = VIDEOS_LATER };
            }

            bool jpeg = IsOneOf(name, JPEG);
            string? notYet = NotYet(name) ?? (clips.Contains(Path.GetFileNameWithoutExtension(name)) ? CLIP_LOST : null);
            try
            {
                using MagickImage image = new(path);
                if (jpeg && image.Format is not (MagickFormat.Jpeg or MagickFormat.Jpg))
                {
                    notYet = NOT_JPEG;
                }

                return file with
                {
                    NotYet = notYet,
                    Taken = TakenTime(image),
                    Estimates = notYet == null && estimate ? QualityPreset.All.Select(p => PhotoShrinker.Estimate(image, file.Size, p)).ToList() : Array.Empty<long>(),
                    Thumbnail = ScreenPicture.Thumbnail(image),
                };
            }
            catch (MagickException)
            {
                return file with { NotYet = notYet ?? DAMAGED };
            }
        }

        private static DateTime? TakenTime(MagickImage image) =>
            DateTime.TryParseExact(image.GetExifProfile()?.GetValue(ExifTag.DateTimeOriginal)?.Value, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime taken)
                ? taken : null;

        public static bool IsMedia(string name) => KindOf(name) != null;

        public static bool HasPhotos(string folder)
        {
            try
            {
                return Directory.EnumerateFiles(folder).Any(IsMedia);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        private static MediaKind? KindOf(string path) =>
            IsOneOf(path, JPEG) || IsOneOf(path, OTHER_PHOTOS) ? MediaKind.Photo : IsOneOf(path, VIDEOS) ? MediaKind.Video : null;

        private static bool IsOneOf(string path, params string[] extensions) => extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Pictures for the window, which draws sRGB; phones save wider colours with a profile.</summary>
    internal static class ScreenPicture
    {
        private const uint THUMBNAIL = 360;

        public static byte[] Thumbnail(MagickImage photo)
        {
            using IMagickImage<byte> image = photo.Clone();
            image.AutoOrient();
            image.Thumbnail(new MagickGeometry(THUMBNAIL, THUMBNAIL) { FillArea = true });
            return ToScreen(image, MagickFormat.Jpeg);
        }

        /// <summary>The middle of both photos, as they look at the original's full size.</summary>
        public static (byte[] Before, byte[] After) SamePart(string originalPath, string copyPath, uint size)
        {
            using MagickImage original = new(originalPath);
            using MagickImage copy = new(copyPath);
            original.AutoOrient();
            copy.AutoOrient();
            double scale = (double)original.Width / copy.Width;
            uint width = Math.Min(original.Width, size), height = Math.Min(original.Height, size);
            return (Cut(original, width, height), Cut(copy, (uint)Math.Max(1, width / scale), (uint)Math.Max(1, height / scale)));

            byte[] Cut(MagickImage image, uint w, uint h)
            {
                image.Crop(w, h, Gravity.Center);
                image.ResetPage();
                image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
                return ToScreen(image, MagickFormat.Png);
            }
        }

        private static byte[] ToScreen(IMagickImage<byte> image, MagickFormat format)
        {
            if (image.GetColorProfile() != null)
            {
                image.TransformColorSpace(ColorProfiles.SRGB);
            }

            image.Strip();
            image.Quality = 85;
            return image.ToByteArray(format);
        }
    }
}
