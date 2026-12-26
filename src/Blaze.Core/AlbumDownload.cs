using System.IO.Compression;
using System.Text.RegularExpressions;

namespace Blaze
{
    /// <param name="Bytes">Of downloads that are still going on; 0 before one has begun.</param>
    internal sealed record DownloadProgress(long Bytes);

    /// <summary>
    /// Waits for the album that the person downloads with "Download all" on the Google Photos website. It only looks at
    /// names and sizes of files that are new in the downloads folder, and inside new .zip files.
    /// </summary>
    internal sealed class AlbumDownload
    {
        private const int STEADY = 3;
        private static readonly string[] UNFINISHED = { ".crdownload", ".part", ".partial", ".download", ".opdownload" };

        private readonly string _folder;
        private readonly TimeSpan _pause;
        private readonly Dictionary<string, DateTime> _before;

        /// <summary>Remembers what is already there, so create it before the person can start the download.</summary>
        public AlbumDownload(string folder, TimeSpan pause)
        {
            _folder = folder;
            _pause = pause;
            _before = Everything().ToDictionary(e => e.FullName, e => e.LastWriteTimeUtc);
        }

        /// <summary>The .zip files (large albums can come in parts), or the folder of a browser that unpacks them itself.</summary>
        public async Task<IReadOnlyList<string>> WaitAsync(IProgress<DownloadProgress>? progress, CancellationToken cancellationToken)
        {
            Dictionary<string, bool> albums = new();
            string last = "";
            for (int steady = 0; ;)
            {
                await Task.Delay(_pause, cancellationToken);
                List<FileSystemInfo> found = Everything().Where(e => _before.TryGetValue(e.FullName, out DateTime time) == false || (e is FileInfo && time != e.LastWriteTimeUtc)).ToList();
                List<FileSystemInfo> unfinished = found.Where(e => UNFINISHED.Contains(e.Extension, StringComparer.OrdinalIgnoreCase)).ToList();
                progress?.Report(new DownloadProgress(unfinished.Sum(e => Size(e.FullName))));
                if (unfinished.Count > 0)
                {
                    (steady, last) = (0, "");
                    continue;
                }

                List<string> ready = found.Where(e => e is DirectoryInfo ? PhotoSource.HasPhotos(e.FullName) : IsAlbum((FileInfo)e, albums)).Select(e => e.FullName).Order(StringComparer.Ordinal).ToList();
                string now = string.Join('|', ready.Select(p => $"{p}:{(Directory.Exists(p) ? Directory.GetFiles(p).Length : 0)}"));
                steady = ready.Count > 0 && now == last ? steady + 1 : 0;
                last = now;
                if (steady >= STEADY)
                {
                    return ready;
                }
            }
        }

        /// <summary>The album's name from what Google calls the download; null when it only says "Photos".</summary>
        public static string? NameOf(IReadOnlyList<string> paths)
        {
            List<string> names = paths.Where(p => Directory.Exists(p) || p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)).Select(p =>
            {
                string name = Directory.Exists(p) ? Path.GetFileName(p.TrimEnd(Path.DirectorySeparatorChar)) : Path.GetFileNameWithoutExtension(p);
                name = Regex.Replace(name, @"\s*\(\d{1,3}\)$", "");
                name = Regex.Replace(name, @"-\d{8}T\d{6}Z", "");
                return Regex.Replace(name, @"(-\d{1,3})?-\d{3}$", "").Trim();
            }).Distinct().ToList();
            return names.Count == 1 && paths.All(p => File.Exists(p) == false || p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                && names[0] != "" && names[0].Equals("Photos", StringComparison.OrdinalIgnoreCase) == false ? names[0] : null;
        }

        private List<FileSystemInfo> Everything()
        {
            try
            {
                return new DirectoryInfo(_folder).EnumerateFileSystemInfos().ToList();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return new();
            }
        }

        private static bool IsAlbum(FileInfo file, Dictionary<string, bool> known)
        {
            if (file.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase) == false)
            {
                return false;
            }

            if (known.TryGetValue(file.FullName, out bool album))
            {
                return album;
            }

            try
            {
                using ZipArchive zip = ZipFile.OpenRead(file.FullName);
                return known[file.FullName] = zip.Entries.Any(e => PhotoSource.IsMedia(e.Name));
            }
            catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
            {
                return false; // Not complete yet, or being checked for viruses.
            }
        }

        /// <summary>Windows tells the size of a file that is being written only to who opens it.</summary>
        private static long Size(string path)
        {
            try
            {
                using FileStream file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return file.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }
    }
}
