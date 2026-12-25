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
        /// <summary>Downloads the photo; null when it is already on this PC. The result has a path that can be deleted after use.</summary>
        public Func<CancellationToken, Task<PhotoFile>>? Fetch { get; init; }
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
        public const int MAX_FILES = 500;
        public const string VIDEOS_LATER = "Videos coming soon";
        private const string CLIP_LOST = "Live Photo: its clip would be lost";

        private static readonly string[] JPEG = { ".jpg", ".jpeg" };
        private static readonly string[] OTHER_PHOTOS = { ".heic", ".heif", ".png", ".webp", ".gif", ".avif", ".tif", ".tiff", ".bmp", ".dng" };
        private static readonly string[] VIDEOS = { ".mp4", ".mov", ".m4v", ".3gp", ".avi", ".mkv", ".webm", ".mts", ".wmv", ".mpg" };

        /// <summary>Largest first, every photo once. Files from a .zip are unpacked into <paramref name="unpackTo"/>.</summary>
        public static IReadOnlyList<PhotoFile> Open(IEnumerable<string> paths, string unpackTo, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            List<(string Name, string Path)> files = new();
            foreach (string path in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (IsOneOf(path, ".zip"))
                {
                    files.AddRange(Unpack(path, unpackTo, cancellationToken));
                }
                else if (KindOf(path) != null)
                {
                    files.Add((Path.GetFileName(path), path));
                }

                if (files.Count > MAX_FILES)
                {
                    throw new InvalidDataException($"That is more than {MAX_FILES} files. Choose fewer at a time.");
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

        private static IReadOnlyList<PhotoFile> Read(List<(string Name, string Path)> files, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            HashSet<string> clips = files.Where(f => IsOneOf(f.Name, VIDEOS)).Select(f => Path.GetFileNameWithoutExtension(f.Name)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, PhotoFile> found = new();
            int done = 0;
            object gate = new();
            Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 4), CancellationToken = cancellationToken }, file =>
            {
                PhotoFile photo = Read(file.Name, file.Path, clips);
                lock (gate)
                {
                    found.TryAdd(photo.Hash, photo);
                    progress?.Report(new ScanProgress(found.Count, (double)++done / files.Count));
                }
            });
            return found.Values.OrderByDescending(p => p.Size).ThenBy(p => p.Name, StringComparer.Ordinal).ToList();
        }

        private static IEnumerable<(string, string)> Unpack(string zipPath, string unpackTo, CancellationToken cancellationToken)
        {
            ZipArchive zip;
            try
            {
                zip = ZipFile.OpenRead(zipPath);
            }
            catch (InvalidDataException)
            {
                throw new InvalidDataException($"{Path.GetFileName(zipPath)} is not a complete .zip file. Download it again.");
            }

            using (zip)
            {
                List<ZipArchiveEntry> entries = zip.Entries.Where(e => KindOf(e.Name) != null).ToList();
                if (entries.Count > MAX_FILES)
                {
                    throw new InvalidDataException($"{Path.GetFileName(zipPath)} has {entries.Count} files. {AppName.NAME} takes up to {MAX_FILES} at a time.");
                }

                string folder = Directory.CreateDirectory(Path.Combine(unpackTo, Guid.NewGuid().ToString("N"))).FullName;
                List<(string, string)> files = new();
                foreach (ZipArchiveEntry entry in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // A name of our own: names in a .zip can repeat or point outside the folder.
                    string path = Path.Combine(folder, files.Count.ToString(CultureInfo.InvariantCulture) + Path.GetExtension(entry.Name));
                    entry.ExtractToFile(path);
                    files.Add((entry.Name, path));
                }

                return files;
            }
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
                    notYet = "Not really a JPEG photo";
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
                return file with { NotYet = notYet ?? "Damaged: it can't be opened" };
            }
        }

        private static DateTime? TakenTime(MagickImage image) =>
            DateTime.TryParseExact(image.GetExifProfile()?.GetValue(ExifTag.DateTimeOriginal)?.Value, "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime taken)
                ? taken : null;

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
