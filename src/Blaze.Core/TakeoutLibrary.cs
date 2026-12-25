using System.Globalization;
using System.IO.Compression;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Blaze
{
    internal enum MediaKind
    {
        Photo,
        Video,
    }

    /// <summary>One photo or video of the library, however many album folders of the export repeat it.</summary>
    internal sealed class LibraryItem
    {
        public required string Name { get; init; }
        public required MediaKind Kind { get; init; }
        /// <summary>Bytes in the export, with the clip of a Live Photo.</summary>
        public long Size { get; set; }
        public required string ZipPath { get; init; }
        public required string EntryName { get; init; }
        public List<string> Albums { get; } = new();
        public string? Description { get; set; }
        /// <summary>Opens the original in Google Photos.</summary>
        public string? Link { get; set; }
        public DateTime? TakenUtc { get; set; }
        public bool Favorite { get; set; }
        /// <summary>Why Blaze can't shrink it yet; null when it can.</summary>
        public string? NotYet { get; set; }

        public void ExtractTo(string path)
        {
            using ZipArchive zip = ZipFile.OpenRead(ZipPath);
            (zip.GetEntry(EntryName) ?? throw new InvalidDataException($"{Name} is no longer in {Path.GetFileName(ZipPath)}")).ExtractToFile(path, true);
        }
    }

    internal sealed record LibraryAlbum(string Title, IReadOnlyList<LibraryItem> Items)
    {
        public long Size { get; } = Items.Sum(i => i.Size);
    }

    internal sealed record ScanProgress(int Files, double Fraction);

    /// <summary>
    /// What a Google Takeout export says about the library: every photo and video with its size, albums, caption and
    /// link. Reads the .zip files as they are, without unpacking or changing them. An export in several files must be
    /// read in one go, because Google can put a photo and its details into different files.
    /// </summary>
    internal sealed class TakeoutLibrary
    {
        private static readonly HashSet<string> PHOTOS = new(StringComparer.OrdinalIgnoreCase)
            { ".jpg", ".jpeg", ".heic", ".heif", ".png", ".gif", ".webp", ".avif", ".bmp", ".tif", ".tiff", ".dng", ".cr2", ".cr3", ".nef", ".arw", ".raf", ".orf", ".rw2" };
        private static readonly HashSet<string> VIDEOS = new(StringComparer.OrdinalIgnoreCase)
            { ".mp4", ".mov", ".m4v", ".3gp", ".avi", ".mkv", ".mts", ".m2ts", ".webm", ".wmv", ".mpg", ".mpeg" };
        /// <summary>The clip of a Pixel motion photo, also stored inside the photo itself.</summary>
        private static readonly HashSet<string> CLIPS = new(StringComparer.OrdinalIgnoreCase) { ".mp", ".mv" };

        private const string SIDECAR = ".supplemental-metadata";
        /// <summary>Google cuts the names of details files; shorter ones are complete.</summary>
        private const int CUT_LENGTH = 45;

        public required IReadOnlyList<LibraryItem> Items { get; init; }
        /// <summary>Largest first.</summary>
        public required IReadOnlyList<LibraryAlbum> Albums { get; init; }
        /// <summary>Photos other people added to shared albums: they use their storage, not this account's.</summary>
        public required int FromOthers { get; init; }

        public long TotalSize(MediaKind? kind = null) => Items.Where(i => kind == null || i.Kind == kind).Sum(i => i.Size);

        /// <summary>Largest first. Null = photos and videos.</summary>
        public IEnumerable<LibraryItem> Largest(MediaKind? kind) =>
            Items.Where(i => kind == null || i.Kind == kind).OrderByDescending(i => i.Size).ThenBy(i => i.Name, StringComparer.Ordinal);

        private sealed record Media(string Name, long Size, uint Crc, string Zip, string Entry);

        private sealed class Folder
        {
            public Dictionary<string, Media> Media { get; } = new(StringComparer.Ordinal);
            /// <summary>Details files by name without ".json", and without the number of a repeated name.</summary>
            public Dictionary<(string Name, int Number), JObject> Details { get; } = new();
            public string? Title { get; set; }
        }

        public static TakeoutLibrary Read(IReadOnlyList<string> zipPaths, IProgress<ScanProgress>? progress = null, CancellationToken cancellationToken = default)
        {
            Dictionary<string, Folder> folders = ReadFolders(zipPaths, progress, cancellationToken);
            if (folders.Values.All(f => f.Media.Count == 0))
            {
                throw new InvalidDataException("No Google Photos files were found. Choose the .zip files of a Google Takeout export that includes Google Photos.");
            }

            Dictionary<(uint, long), LibraryItem> items = new();
            Dictionary<string, List<LibraryItem>> albums = new();
            HashSet<(uint, long)> others = new(), trashed = new();
            foreach ((string path, Folder folder) in folders.OrderBy(f => f.Key, StringComparer.Ordinal))
            {
                string? album = AlbumTitle(path, folder);
                foreach ((Media media, long extra, JObject? details, string? notYet) in Join(folder))
                {
                    (uint, long) key = (media.Crc, media.Size);
                    if ((bool?)details?["trashed"] == true)
                    {
                        trashed.Add(key);
                        continue;
                    }

                    if (details?["googlePhotosOrigin"]?["fromSharedAlbum"] != null)
                    {
                        others.Add(key);
                        continue;
                    }

                    if (items.TryGetValue(key, out LibraryItem? item) == false)
                    {
                        item = new LibraryItem
                        {
                            Name = (string?)details?["title"] is { Length: > 0 } title ? title : media.Name,
                            Kind = VIDEOS.Contains(Path.GetExtension(media.Name)) ? MediaKind.Video : MediaKind.Photo,
                            Size = media.Size + extra, ZipPath = media.Zip, EntryName = media.Entry,
                        };
                        items.Add(key, item);
                    }

                    item.Size = Math.Max(item.Size, media.Size + extra);
                    item.NotYet ??= notYet;
                    item.Description ??= (string?)details?["description"] is { Length: > 0 } text ? text : null;
                    item.Link ??= (string?)details?["url"];
                    item.Favorite |= (bool?)details?["favorited"] == true;
                    item.TakenUtc ??= Time(details?["photoTakenTime"]?["timestamp"]);
                    if (album != null && item.Albums.Contains(album) == false)
                    {
                        item.Albums.Add(album);
                        (albums.TryGetValue(album, out List<LibraryItem>? list) ? list : albums[album] = new()).Add(item);
                    }
                }
            }

            others.ExceptWith(items.Keys);
            return new TakeoutLibrary
            {
                Items = items.Values.ToList(),
                Albums = albums.Select(a => new LibraryAlbum(a.Key, a.Value)).OrderByDescending(a => a.Size).ToList(),
                FromOthers = others.Count,
            };
        }

        private static Dictionary<string, Folder> ReadFolders(IReadOnlyList<string> zipPaths, IProgress<ScanProgress>? progress, CancellationToken cancellationToken)
        {
            Dictionary<string, Folder> folders = new(StringComparer.Ordinal);
            List<ZipArchive> zips = new();
            try
            {
                foreach (string path in zipPaths)
                {
                    try
                    {
                        zips.Add(ZipFile.OpenRead(path));
                    }
                    catch (InvalidDataException)
                    {
                        throw new InvalidDataException($"{Path.GetFileName(path)} is not a complete .zip file. Download it from Google again.");
                    }
                }

                int total = Math.Max(1, zips.Sum(z => z.Entries.Count)), done = 0, media = 0;
                foreach ((ZipArchive zip, string zipPath) in zips.Zip(zipPaths))
                {
                    foreach (ZipArchiveEntry entry in zip.Entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (++done % 200 == 0 || done == total)
                        {
                            progress?.Report(new ScanProgress(media, (double)done / total));
                        }

                        // Takeout/Google Photos/<folder>/<file>; the folder names depend on the account's language.
                        string[] parts = entry.FullName.Split('/');
                        if (parts.Length < 4 || entry.Name == "")
                        {
                            continue;
                        }

                        string key = string.Join('/', parts[..^1]);
                        Folder folder = folders.TryGetValue(key, out Folder? known) ? known : folders[key] = new Folder();
                        string extension = Path.GetExtension(entry.Name);
                        if (extension.Equals(".json", StringComparison.OrdinalIgnoreCase))
                        {
                            AddDetails(folder, entry);
                        }
                        else if (PHOTOS.Contains(extension) || VIDEOS.Contains(extension) || CLIPS.Contains(extension))
                        {
                            media++;
                            folder.Media[entry.Name] = new Media(entry.Name, entry.Length, entry.Crc32, zipPath, entry.FullName);
                        }
                    }
                }
            }
            finally
            {
                zips.ForEach(z => z.Dispose());
            }

            return folders;
        }

        private static void AddDetails(Folder folder, ZipArchiveEntry entry)
        {
            JObject json;
            try
            {
                using StreamReader reader = new(entry.Open());
                json = JObject.Parse(reader.ReadToEnd());
            }
            catch (JsonException)
            {
                return;
            }

            if (json["photoTakenTime"] == null)
            {
                // The folder's own details, called metadata.json in English exports.
                if (json["title"] is JValue { Type: JTokenType.String } title)
                {
                    folder.Title = (string?)title;
                }

                return;
            }

            folder.Details[SplitNumber(Path.GetFileNameWithoutExtension(entry.Name))] = json;
        }

        /// <summary>
        /// Null for Google's folders by year, which only repeat the library. "Photos from 2024" says so in English
        /// exports; in other languages it is a name that ends in a year, without a title of its own (albums have one).
        /// </summary>
        private static string? AlbumTitle(string path, Folder folder)
        {
            string name = path[(path.LastIndexOf('/') + 1)..];
            bool byYear = Regex.IsMatch(name, @"^Photos from \d{4}$")
                          || (string.IsNullOrEmpty(folder.Title) && Regex.IsMatch(name, @"\D(19|20)\d{2}$"));
            return byYear ? null : string.IsNullOrEmpty(folder.Title) ? name : folder.Title;
        }

        /// <summary>Puts each photo or video together with its details, its Live Photo clip and its edited version.</summary>
        private static IEnumerable<(Media Media, long Extra, JObject? Details, string? NotYet)> Join(Folder folder)
        {
            Dictionary<string, JObject?> details = folder.Media.Keys.ToDictionary(n => n, n => FindDetails(folder, n));
            HashSet<string> attached = new();
            Dictionary<string, (long Extra, string? NotYet)> notes = new();

            // Files without details of their own belong to another file of the folder.
            Dictionary<string, List<string>> byStem = folder.Media.Keys.Where(n => details[n] != null)
                .GroupBy(Stem, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase);
            foreach (string name in folder.Media.Keys.Where(n => details[n] == null))
            {
                string extension = Path.GetExtension(name);
                if (VIDEOS.Contains(extension) || CLIPS.Contains(extension))
                {
                    string stem = Stem(name);
                    string? photo = (byStem.GetValueOrDefault(stem) ?? byStem.GetValueOrDefault(stem + extension))?.FirstOrDefault(n => PHOTOS.Contains(Path.GetExtension(n)));
                    if (photo != null)
                    {
                        attached.Add(name);
                        // A Pixel clip is a second copy of what is inside the photo.
                        bool live = VIDEOS.Contains(extension);
                        Note(photo, live ? folder.Media[name].Size : 0, live ? "Live Photo" : null);
                        continue;
                    }
                }

                // "IMG_1-edited.jpg": the word depends on the language.
                (string plain, int number) = SplitNumber(Stem(name));
                int dash = plain.LastIndexOf('-');
                string? original = dash <= 0 ? null : byStem.GetValueOrDefault(plain[..dash] + (number > 0 ? $"({number})" : ""))?
                    .FirstOrDefault(n => Path.GetExtension(n).Equals(extension, StringComparison.OrdinalIgnoreCase));
                if (original != null)
                {
                    attached.Add(name);
                    Note(original, 0, "Edited in Google Photos");
                }
            }

            void Note(string name, long extra, string? notYet)
            {
                (long e, string? n) = notes.GetValueOrDefault(name);
                notes[name] = (e + extra, n ?? notYet);
            }

            foreach ((string name, Media media) in folder.Media)
            {
                if (attached.Contains(name) || CLIPS.Contains(Path.GetExtension(name)))
                {
                    continue;
                }

                (long extra, string? notYet) = notes.GetValueOrDefault(name);
                yield return (media, extra, details[name], notYet ?? FormatNotYet(Path.GetExtension(name)));
            }
        }

        private static string? FormatNotYet(string extension) => extension.ToLowerInvariant() switch
        {
            ".jpg" or ".jpeg" => null,
            _ when VIDEOS.Contains(extension) => "Videos come later",
            ".heif" => "HEIC comes later",
            _ => $"{extension[1..].ToUpperInvariant()} comes later",
        };

        /// <summary>
        /// The details of IMG_1.jpg are in IMG_1.jpg.supplemental-metadata.json, IMG_1.jpg.json in older exports, or
        /// any shorter cut of a long name. The second IMG_1.jpg of a folder is called IMG_1(1).jpg, and its details
        /// IMG_1.jpg.supplemental-metadata(1).json.
        /// </summary>
        private static JObject? FindDetails(Folder folder, string mediaName)
        {
            (string stem, int number) = SplitNumber(Stem(mediaName));
            return Find(mediaName, 0) ?? (number > 0 ? Find(stem + Path.GetExtension(mediaName), number) : null);

            JObject? Find(string name, int n)
            {
                string full = name + SIDECAR;
                for (int length = full.Length; length >= Math.Min(name.Length, CUT_LENGTH); length--)
                {
                    if (folder.Details.TryGetValue((full[..length], n), out JObject? found))
                    {
                        return found;
                    }
                }

                return null;
            }
        }

        private static string Stem(string name) => Path.GetFileNameWithoutExtension(name);

        /// <summary>"IMG_1.jpg(2)" is "IMG_1.jpg" number 2.</summary>
        private static (string Name, int Number) SplitNumber(string name)
        {
            Match m = Regex.Match(name, @"^(.+)\((\d{1,4})\)$");
            return m.Success ? (m.Groups[1].Value, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture)) : (name, 0);
        }

        private static DateTime? Time(JToken? seconds) =>
            long.TryParse((string?)seconds, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long s) && Math.Abs(s) < 10_000_000_000
                ? DateTimeOffset.FromUnixTimeSeconds(s).UtcDateTime : null;
    }
}
