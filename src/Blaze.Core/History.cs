using System.Text;
using Newtonsoft.Json;

namespace Blaze
{
    /// <summary>A photo whose copy Google Photos has confirmed. Its original can be deleted.</summary>
    internal sealed record FinishedPhoto(string Name, string Hash, long Before, long After, DateTime? Taken, DateTime FinishedUtc, string? CopyLink)
    {
        /// <summary>The copy has no location, because Google removed it from the photo before Blaze got it.</summary>
        public bool LocationRemoved { get; init; }
        /// <summary><see cref="PhotoFile.Source"/></summary>
        public string? Source { get; init; }
        /// <summary>Ticked by the person: Blaze can't see or delete originals itself.</summary>
        public bool OriginalDeleted { get; set; }
    }

    /// <summary>Every finished photo, kept on this PC so the list of originals to delete survives closing the app.</summary>
    internal sealed class History
    {
        private readonly string _path;
        private readonly object _gate = new();
        private readonly List<FinishedPhoto> _photos;

        public History(string path)
        {
            _path = path;
            _photos = File.Exists(path) ? JsonConvert.DeserializeObject<List<FinishedPhoto>>(File.ReadAllText(path, Encoding.UTF8)) ?? new() : new();
        }

        public IReadOnlyList<FinishedPhoto> Photos
        {
            get
            {
                lock (_gate)
                {
                    return _photos.ToList();
                }
            }
        }

        public FinishedPhoto? Find(string hash) => Photos.FirstOrDefault(p => p.Hash == hash);

        /// <summary>The <see cref="PhotoFile.Key"/> of every finished photo.</summary>
        public HashSet<string> Keys => Photos.SelectMany(p => new[] { p.Hash, p.Source }).OfType<string>().ToHashSet();

        public void Add(FinishedPhoto photo)
        {
            lock (_gate)
            {
                _photos.Add(photo);
                Save();
            }
        }

        public void SetDeleted(FinishedPhoto photo, bool deleted)
        {
            lock (_gate)
            {
                photo.OriginalDeleted = deleted;
                Save();
            }
        }

        private void Save() => DurableFile.WriteAllText(_path, JsonConvert.SerializeObject(_photos, Formatting.Indented));
    }
}
