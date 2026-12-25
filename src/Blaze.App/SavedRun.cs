namespace Blaze.App;

/// <summary>A run that isn't finished, so that it goes on after the app or the PC was restarted.</summary>
internal sealed class SavedRun
{
    /// <summary>The choice made on Google's page; null for photos from this PC.</summary>
    public string? Session { get; set; }
    public List<string> Paths { get; set; } = new();
    public bool Uploads { get; set; }
    public string? AlbumId { get; set; }
    public string Quality { get; set; } = "";
    /// <summary><see cref="PhotoFile.Key"/> of every photo that is still to do.</summary>
    public HashSet<string> Pending { get; set; } = new();
}
