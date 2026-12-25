using System.Security.Cryptography;

namespace Blaze
{
    internal static class Disk
    {
        /// <summary>Null when unknown, such as for a network folder.</summary>
        public static long? Free(string folder)
        {
            try
            {
                return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))!).AvailableFreeSpace;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return null;
            }
        }

        /// <summary>Windows calls it "disk full" or "handle disk full"; Linux and macOS ENOSPC.</summary>
        public static bool IsFull(IOException e) => e is DiskFullException || (OperatingSystem.IsWindows() ? (e.HResult & 0xFFFF) is 0x70 or 0x27 : e.HResult == 28);

        /// <summary>Makes sure that a finished file survives a power cut, and returns its SHA-256.</summary>
        public static string Settle(string path)
        {
            using FileStream file = new(path, FileMode.Open, FileAccess.ReadWrite);
            file.Flush(flushToDisk: true);
            return Convert.ToHexString(SHA256.HashData(file));
        }

        public static bool IsIntact(string? path, string? hash)
        {
            if (string.IsNullOrEmpty(hash) || File.Exists(path) == false)
            {
                return false;
            }

            try
            {
                using FileStream file = File.OpenRead(path);
                return Convert.ToHexString(SHA256.HashData(file)) == hash;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    internal sealed class DiskFullException : IOException
    {
        public DiskFullException() : base("There is too little free space on this computer")
        {
        }
    }

    /// <summary>The drive that the person keeps their originals on isn't connected.</summary>
    internal sealed class KeepFolderException : Exception
    {
        public KeepFolderException() : base("The folder for your originals can't be reached")
        {
        }
    }

    /// <summary>The person's own backup of originals, in a folder they picked, by year.</summary>
    internal static class Originals
    {
        /// <summary>Returns where it is. Doing it twice keeps one file.</summary>
        public static string Keep(PhotoFile photo, string folder)
        {
            if (Directory.Exists(folder) == false)
            {
                throw new KeepFolderException();
            }

            try
            {
                string year = Directory.CreateDirectory(Path.Combine(folder, photo.Taken?.Year.ToString("0000", System.Globalization.CultureInfo.InvariantCulture) ?? "No date")).FullName;
                string name = SafeName(photo.Name);
                for (int i = 1; ; i++)
                {
                    string path = Path.Combine(year, i == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                    if (File.Exists(path))
                    {
                        if (Disk.IsIntact(path, photo.Hash))
                        {
                            return path;
                        }

                        continue; // another photo with this name
                    }

                    string part = path + ".part";
                    File.Copy(photo.Path, part, true);
                    if (Disk.Settle(part) != photo.Hash)
                    {
                        throw new IOException("The original could not be kept without errors");
                    }

                    File.Move(part, path);
                    return path;
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && Directory.Exists(folder) == false)
            {
                throw new KeepFolderException(); // unplugged meanwhile
            }
        }

        /// <summary>A name that every drive takes.</summary>
        public static string SafeName(string name) => string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c));
    }
}
