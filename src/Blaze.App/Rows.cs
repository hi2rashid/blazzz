using System.Globalization;
using Avalonia.Media.Imaging;
using Blaze.Google;
using CommunityToolkit.Mvvm.ComponentModel;

namespace Blaze.App;

internal static class Text
{
    /// <summary>Counted like Google does: 1 GB = 1,000 MB.</summary>
    public static string Bytes(long bytes) => bytes switch
    {
        >= 1_000_000_000 => (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1_000_000 => (bytes / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1e3).ToString("0", CultureInfo.InvariantCulture) + " KB",
    };

    public static string Percent(long before, long after) => before == 0 ? "0%" : (100.0 * (before - after) / before).ToString("0", CultureInfo.InvariantCulture) + "%";

    public static string Photos(int count) => count == 1 ? "1 photo" : count.ToString("N0", CultureInfo.InvariantCulture) + " photos";

    public static string Duration(TimeSpan time) => time.TotalMinutes < 1 ? "less than a minute" : time.TotalMinutes < 1.5 ? "about 1 minute"
        : time.TotalMinutes < 90 ? $"about {time.TotalMinutes:0} minutes" : $"about {time.TotalHours:0.0} hours";

    /// <summary>Null when it doesn't arrive: a picture is never a reason to stop.</summary>
    public static async Task<Bitmap?> FetchPictureAsync(PhotoFile file)
    {
        if (file.FetchThumbnail == null)
        {
            return null;
        }

        try
        {
            return Picture(await file.FetchThumbnail(CancellationToken.None));
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or PhotosApiException or ChoiceEndedException or GoogleLoginException or IOException or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    public static Bitmap? Picture(byte[]? bytes) => bytes == null ? null : new Bitmap(new MemoryStream(bytes));
}

/// <summary>One of the four steps in the bar at the top.</summary>
public sealed partial class StepItem : ObservableObject
{
    public StepItem(int number, string title)
    {
        Number = number;
        Title = $"0{number}  {title}";
    }

    public int Number { get; }
    public string Title { get; }
    public bool HasArrow => Number < 4;
    [ObservableProperty] private bool _isCurrent;
    [ObservableProperty] private bool _isDone;
}

/// <summary>A chosen photo on the dashboard.</summary>
public sealed partial class PhotoTile : ObservableObject
{
    private readonly Action _changed;

    internal PhotoTile(PhotoFile file, Action changed)
    {
        File = file;
        _changed = changed;
        _isSelected = CanShrink;
        _thumbnail = Text.Picture(file.Thumbnail);
    }

    internal PhotoFile File { get; }
    [ObservableProperty] private Bitmap? _thumbnail;
    public string Name => File.Name;
    public bool CanShrink => File.NotYet == null;
    public string Placeholder => Path.GetExtension(File.Name).TrimStart('.').ToUpperInvariant();
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private string _badge = "";
    [ObservableProperty] private bool _isWorthIt;

    internal long After { get; private set; }

    /// <summary>For photos that are still at Google.</summary>
    internal async Task LoadThumbnailAsync() => Thumbnail ??= await Text.FetchPictureAsync(File);

    internal void Show(QualityPreset preset)
    {
        After = File.Estimate(preset);
        IsWorthIt = CanShrink && After < File.Size;
        SizeText = IsWorthIt ? $"{Text.Bytes(File.Size)} → ~{Text.Bytes(After)}" : File.Size == 0 ? "" : Text.Bytes(File.Size);
        Badge = IsWorthIt ? $"Save ~{Text.Bytes(File.Size - After)}" : File.NotYet ?? (File.Size == 0 ? "Size unknown" : "Already small");
    }

    partial void OnIsSelectedChanged(bool value) => _changed();
}

public sealed partial class QualityOption : ObservableObject
{
    internal QualityOption(QualityPreset preset, string title, string about)
    {
        Preset = preset;
        Title = title;
        About = about;
        _detail = about;
    }

    internal QualityPreset Preset { get; }
    internal string About { get; }
    public string Title { get; }
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _detail;
}

/// <summary>A photo while it is being shrunk.</summary>
public sealed partial class RunTile : ObservableObject
{
    internal RunTile(RunItem item)
    {
        Item = item;
        Refresh();
    }

    internal RunItem Item { get; }
    /// <summary>Only while the tile is on screen: a run can have thousands.</summary>
    [ObservableProperty] private Bitmap? _thumbnail;
    public string Name => Item.File.Name;
    [ObservableProperty] private string _badge = "";
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private bool _isUploading;
    [ObservableProperty] private bool _isCompressing;
    [ObservableProperty] private bool _isProblem;
    [ObservableProperty] private string? _note;

    internal async Task ShowPictureAsync() => Thumbnail ??= Text.Picture(Item.File.Thumbnail) ?? await Text.FetchPictureAsync(Item.File);

    internal void Refresh()
    {
        PhotoState state = Item.State;
        long before = Item.File.Size;
        IsWaiting = state is PhotoState.Waiting or PhotoState.Stopped or PhotoState.LeftAlone;
        IsCompressing = state == PhotoState.Compressing;
        IsDownloading = state == PhotoState.Downloading;
        IsUploading = state == PhotoState.Uploading;
        IsDone = state is PhotoState.Confirmed or PhotoState.SavedOnPc;
        IsProblem = state == PhotoState.Failed;
        IsActive = IsDownloading || IsCompressing || IsUploading || IsDone;
        Note = Item.Note;
        Badge = state switch
        {
            PhotoState.Waiting => "WAITING IN BATCH",
            PhotoState.Downloading => "DOWNLOADING...",
            PhotoState.Compressing => $"COMPRESSING... {Item.Progress:0}%",
            PhotoState.Uploading when Item.Progress >= 100 => "CONFIRMING...",
            PhotoState.Uploading => $"UPLOADING... {Item.Progress:0}%",
            PhotoState.Confirmed => "CONFIRMED",
            PhotoState.SavedOnPc => "SAVED ON THIS PC",
            PhotoState.LeftAlone => "LEFT ALONE",
            PhotoState.Failed => "FAILED",
            _ => "STOPPED",
        };
        SizeText = Item.Note ?? (Item.After is long after ? $"{Text.Bytes(before)} → {Text.Bytes(after)} (-{Text.Percent(before, after)})" : Text.Bytes(before));
    }
}

/// <summary>An original that can be deleted, because its copy is confirmed.</summary>
public sealed partial class OriginalRow : ObservableObject
{
    private readonly Action<OriginalRow> _changed;
    private readonly Lazy<Bitmap?> _thumbnail;

    internal OriginalRow(FinishedPhoto photo, Func<Bitmap?> thumbnail, Action<OriginalRow> changed)
    {
        Photo = photo;
        _thumbnail = new Lazy<Bitmap?>(thumbnail);
        _changed = changed;
        _isDeleted = photo.OriginalDeleted;
    }

    internal FinishedPhoto Photo { get; }
    public Bitmap? Thumbnail => _thumbnail.Value;
    public string Name => Photo.Name;
    public string TakenText => Photo.Taken is DateTime taken ? "Taken " + taken.ToString("d MMM yyyy, HH:mm", CultureInfo.InvariantCulture) : "No date in the photo";
    public string SizeText => $"{Text.Bytes(Photo.Before)} → {Text.Bytes(Photo.After)}";
    public string SavingText => "Frees " + Text.Bytes(Photo.Before);
    public string FinishedText => Photo.FinishedUtc.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture);
    public string StateText => IsDeleted ? "Original deleted" : "Original still in Google Photos";
    public bool LocationRemoved => Photo.LocationRemoved;
    public bool HasCopy => Photo.CopyLink != null;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(StateText))] private bool _isDeleted;

    partial void OnIsDeletedChanged(bool value) => _changed(this);
}

public sealed record ComparisonView(string Title, string BeforeText, string AfterText, Bitmap Before, Bitmap After);

/// <summary>A way to choose on Google's page, which apps can't choose on or fill in themselves.</summary>
public sealed partial class GuideOption : ObservableObject
{
    internal GuideOption(string title, string about, string? example = null)
    {
        Title = title;
        About = about;
        Example = example;
    }

    public string Title { get; }
    public string About { get; }
    /// <summary>For the box with what to search for; null when there is nothing to search.</summary>
    public string? Example { get; }
    public bool HasSearch => Example != null;
    [ObservableProperty] private bool _isSelected;
}
