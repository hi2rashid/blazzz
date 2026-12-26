using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Blaze.App;

public sealed record HistoryStep(string When, string What);

/// <summary>One photo in the history, with everything that happened to it.</summary>
public sealed partial class HistoryRow : ObservableObject
{
    private readonly History _history;
    private readonly Lazy<Bitmap?> _thumbnail;

    internal HistoryRow(PhotoRecord photo, History history)
    {
        Photo = photo;
        _history = history;
        _thumbnail = new Lazy<Bitmap?>(() => Text.Picture(history.Thumbnail(photo.Id)));
    }

    internal PhotoRecord Photo { get; }
    public Bitmap? Thumbnail => _thumbnail.Value;
    public string Name => Photo.Name;
    public string TakenText => Photo.Taken is DateTime taken ? "Taken " + taken.ToString("d MMM yyyy", CultureInfo.InvariantCulture) : "";
    public string SizeText => IsDone && Photo.After is long after ? $"{Text.Bytes(Photo.Before)} → {Text.Bytes(after)} (-{Text.Percent(Photo.Before, after)})" : Photo.Before == 0 ? "" : Text.Bytes(Photo.Before);
    private bool IsDone => Photo.State is PhotoState.Confirmed or PhotoState.SavedOnPc;
    public bool HasProblem => Photo.State == PhotoState.Failed;
    public string StateText => Photo.State switch
    {
        PhotoState.Confirmed when Photo.OriginalDeleted => "Done, original deleted",
        PhotoState.Confirmed => "Done, original not deleted yet",
        PhotoState.SavedOnPc => "Done, copy on this computer",
        PhotoState.LeftAlone => "Skipped",
        PhotoState.Failed => "Failed",
        PhotoState.Stopped => "Still to do: choose it again",
        _ => "Still to do",
    };
    public string DetailText => Photo.Note ?? (IsDone && Photo.LocationRemoved ? Photo.Source == null ? "Arrived without a location" : "Google removed the location, if it had one" : IsDone ? "All details kept" : "");
    public bool LostSomething => IsDone && Photo.LocationRemoved;
    public bool HasCopy => Photo.CopyLink != null;
    public string KeptText => Photo.KeptFile == null ? "" : $"Your original is kept in {Photo.KeptFile}";
    public string CopyText => Photo.Width == null ? "" : $"The copy has {Photo.Width} x {Photo.Height} pixels ({Photo.Quality}).";
    [ObservableProperty] private bool _isOpen;
    [ObservableProperty] private IReadOnlyList<HistoryStep> _steps = Array.Empty<HistoryStep>();

    [RelayCommand]
    private void Toggle()
    {
        IsOpen = !IsOpen;
        if (IsOpen)
        {
            Steps = _history.Events(Photo.Id).Select(e => new HistoryStep(e.Utc.ToLocalTime().ToString("d MMM yyyy, HH:mm:ss", CultureInfo.InvariantCulture), Name(e.What) + (e.Note == null ? "" : $": {e.Note}"))).ToList();
        }

        static string Name(string what) => what switch
        {
            "Chosen" => "Chosen",
            "Downloading" => "Download started",
            "Downloaded" => "Original saved on this computer",
            "Compressing" => "Shrinking started",
            "Shrunk" => "Copy made and checked",
            "Uploading" => "Upload started",
            "Confirmed" => "Google Photos confirmed the copy",
            "SavedOnPc" => "Copy saved on this computer",
            "LeftAlone" => "Skipped",
            "OriginalDeleted" => "You marked the original as deleted",
            "OriginalNotDeleted" => "You marked the original as not deleted",
            _ => what,
        };
    }
}

public sealed partial class HistoryTab : ObservableObject
{
    internal HistoryTab(HistoryFilter filter, string title)
    {
        Filter = filter;
        _name = title;
        _title = title;
    }

    private readonly string _name;
    internal HistoryFilter Filter { get; }
    [ObservableProperty] private string _title;
    [ObservableProperty] private bool _isSelected;

    internal void Show(int? count) => Title = count == null ? _name : $"{_name} ({count:N0})";
}

/// <summary>The history of every photo, on top of the steps.</summary>
public sealed partial class MainViewModel
{
    private const int HISTORY_PAGE = 200;
    private int _historyCount = HISTORY_PAGE;

    public HistoryTab[] HistoryTabs { get; } =
    {
        new(HistoryFilter.All, "All") { IsSelected = true }, new(HistoryFilter.Done, "Done"), new(HistoryFilter.ToResume, "To resume"), new(HistoryFilter.Skipped, "Skipped"),
        new(HistoryFilter.Failed, "Failed"), new(HistoryFilter.Lost, "Something lost"), new(HistoryFilter.NotDeleted, "Original not deleted"),
    };
    public ObservableCollection<HistoryRow> HistoryRows { get; } = new();
    [ObservableProperty] private bool _isHistoryOpen;
    [ObservableProperty] private string _historyText = "";
    [ObservableProperty] private string _historyNote = "";
    [ObservableProperty] private bool _hasMoreHistory;

    [RelayCommand]
    private void OpenHistory()
    {
        HistoryNote = "";
        ShowHistory(HistoryTabs[0]);
        IsHistoryOpen = true;
    }

    [RelayCommand]
    private void CloseHistory()
    {
        IsHistoryOpen = false;
        HistoryRows.Clear();
    }

    [RelayCommand]
    private void ShowHistory(HistoryTab tab)
    {
        _historyCount = HISTORY_PAGE;
        foreach (HistoryTab t in HistoryTabs)
        {
            t.IsSelected = t == tab;
        }

        FillHistory();
    }

    [RelayCommand]
    private void ShowMoreHistory()
    {
        _historyCount += HISTORY_PAGE;
        FillHistory();
    }

    private void FillHistory()
    {
        HistoryTotals totals = _services.History.Totals();
        HistoryTab tab = HistoryTabs.First(t => t.IsSelected);
        foreach (HistoryTab t in HistoryTabs)
        {
            t.Show(t.Filter switch
            {
                HistoryFilter.Done => totals.Done, HistoryFilter.ToResume => totals.ToResume, HistoryFilter.Skipped => totals.Skipped, HistoryFilter.Failed => totals.Failed,
                HistoryFilter.Lost => totals.Lost, HistoryFilter.NotDeleted => totals.NotDeleted, _ => null,
            });
        }

        // One more than fits tells whether there are more.
        IReadOnlyList<PhotoRecord> photos = _services.History.List(tab.Filter, _historyCount + 1);
        HistoryRows.Clear();
        foreach (PhotoRecord photo in photos.Take(_historyCount))
        {
            HistoryRows.Add(new HistoryRow(photo, _services.History));
        }

        HasMoreHistory = photos.Count > _historyCount;
        HistoryText = photos.Count == 0 && tab.Filter == HistoryFilter.All ? "Nothing yet. Every photo you shrink is written down here for good."
            : $"{Text.Photos(totals.Done)} done: {Text.Bytes(totals.Before)} → {Text.Bytes(totals.After)}, {Text.Bytes(totals.Before - totals.After)} smaller. The history stays on this computer.";
    }

    [RelayCommand]
    private void OpenHistoryCopy(HistoryRow row) => OpenLink(row.Photo.CopyLink);

    internal void ExportHistory(string path)
    {
        try
        {
            _services.History.Export(path);
            HistoryNote = $"Saved as {path}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            HistoryNote = $"The list can't be saved: {e.Message}";
        }
    }
}
