using System.Globalization;
using Avalonia.Media.Imaging;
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
        Thumbnail = Text.Picture(file.Thumbnail);
    }

    internal PhotoFile File { get; }
    public Bitmap? Thumbnail { get; }
    public string Name => File.Name;
    public bool CanShrink => File.NotYet == null;
    public string Placeholder => Path.GetExtension(File.Name).TrimStart('.').ToUpperInvariant();
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private string _badge = "";
    [ObservableProperty] private bool _isWorthIt;

    internal long After { get; private set; }

    internal void Show(QualityPreset preset)
    {
        After = File.Estimate(preset);
        IsWorthIt = CanShrink && After < File.Size;
        SizeText = IsWorthIt ? $"{Text.Bytes(File.Size)} → ~{Text.Bytes(After)}" : Text.Bytes(File.Size);
        Badge = IsWorthIt ? $"Save ~{Text.Bytes(File.Size - After)}" : File.NotYet ?? "Already small";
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
    internal RunTile(RunItem item, Bitmap? thumbnail)
    {
        Item = item;
        Thumbnail = thumbnail;
        Refresh();
    }

    internal RunItem Item { get; }
    public Bitmap? Thumbnail { get; }
    public string Name => Item.File.Name;
    [ObservableProperty] private string _badge = "";
    [ObservableProperty] private string _sizeText = "";
    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _isWaiting;
    [ObservableProperty] private bool _isDone;
    [ObservableProperty] private bool _isUploading;
    [ObservableProperty] private bool _isCompressing;
    [ObservableProperty] private bool _isProblem;
    [ObservableProperty] private string? _note;

    internal void Refresh()
    {
        PhotoState state = Item.State;
        long before = Item.File.Size;
        IsWaiting = state is PhotoState.Waiting or PhotoState.Stopped or PhotoState.LeftAlone;
        IsCompressing = state == PhotoState.Compressing;
        IsUploading = state == PhotoState.Uploading;
        IsDone = state is PhotoState.Confirmed or PhotoState.SavedOnPc;
        IsProblem = state == PhotoState.Failed;
        IsActive = IsCompressing || IsUploading || IsDone;
        Note = Item.Note;
        Badge = state switch
        {
            PhotoState.Waiting => "WAITING IN BATCH",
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

    internal OriginalRow(FinishedPhoto photo, Bitmap? thumbnail, Action<OriginalRow> changed)
    {
        Photo = photo;
        Thumbnail = thumbnail;
        _changed = changed;
        _isDeleted = photo.OriginalDeleted;
    }

    internal FinishedPhoto Photo { get; }
    public Bitmap? Thumbnail { get; }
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
