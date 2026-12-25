using System.Collections.ObjectModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageMagick;

namespace Blaze.App;

internal static class Bytes
{
    /// <summary>Counted like Google does: 1 GB = 1,000 MB.</summary>
    public static string Text(long bytes) => bytes switch
    {
        >= 1_000_000_000 => (bytes / 1e9).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1_000_000 => (bytes / 1e6).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1e3).ToString("0", CultureInfo.InvariantCulture) + " KB",
    };
}

/// <summary>A file in the "10 largest" list.</summary>
public sealed partial class FileRow : ObservableObject
{
    internal FileRow(LibraryItem item)
    {
        Item = item;
        IsSelected = CanShrink;
    }

    internal LibraryItem Item { get; }
    public string Name => Item.Name;
    public string SizeText => Bytes.Text(Item.Size);
    public string AlbumText => Item.Albums.Count == 0 ? "Not in an album" : string.Join(", ", Item.Albums);
    public bool CanShrink => Item.NotYet == null;
    public string NotYetText => Item.NotYet ?? "";
    public string Placeholder => Item.Kind == MediaKind.Video ? "VIDEO" : Path.GetExtension(Item.Name).TrimStart('.').ToUpperInvariant();
    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private Bitmap? _thumbnail;
}

public sealed class AlbumRow
{
    internal AlbumRow(LibraryAlbum album, long largest)
    {
        Album = album;
        Share = largest == 0 ? 0 : 100.0 * album.Size / largest;
    }

    internal LibraryAlbum Album { get; }
    public string Title => Album.Title;
    public string SizeText => Bytes.Text(Album.Size);
    public double Share { get; }
    public string CountText => $"{Album.Items.Count(i => i.Kind == MediaKind.Photo):N0} photos, {Album.Items.Count(i => i.Kind == MediaKind.Video):N0} videos, {Album.Items.Count(i => i.NotYet == null):N0} can be shrunk now";
    public bool CanShrink => Album.Items.Any(i => i.NotYet == null);
}

/// <summary>One photo at one quality.</summary>
public sealed partial class TryCell : ObservableObject
{
    internal TryCell(QualityPreset preset) => Preset = preset;
    internal QualityPreset Preset { get; }
    internal ShrinkResult? Result { get; private set; }
    public string Name => Preset.Name;
    [ObservableProperty] private string _status = "Waiting";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isGood;

    internal void Show(ShrinkResult result)
    {
        Result = result;
        IsWorking = false;
        IsGood = result.Status == ShrinkStatus.Shrunk;
        Status = result.Status switch
        {
            ShrinkStatus.Shrunk => $"{Bytes.Text(result.After)}  (-{result.Saving:P0})".Replace(" %", "%"),
            ShrinkStatus.LeftAlone => "Left alone",
            _ => "Failed",
        };
        Detail = result.Status == ShrinkStatus.Shrunk ? $"{result.Similarity * 100:0.0}% alike on screen · {result.Note}" : result.Note;
    }
}

public sealed partial class TryRow : ObservableObject
{
    internal TryRow(string name, long size, Action<string> copyTo)
    {
        Name = name;
        SizeText = Bytes.Text(size);
        CopyTo = copyTo;
    }

    internal Action<string> CopyTo { get; }
    public string Name { get; }
    public string SizeText { get; }
    public TryCell[] Cells { get; } = QualityPreset.All.Select(p => new TryCell(p)).ToArray();
    [ObservableProperty] private Bitmap? _thumbnail;
}

public sealed partial class PresetTotal : ObservableObject
{
    internal PresetTotal(QualityPreset preset)
    {
        Name = preset.Name;
        Description = preset.Description;
    }

    public string Name { get; }
    public string Description { get; }
    [ObservableProperty] private string _saving = "–";
    [ObservableProperty] private string _detail = "";
}

/// <summary>The preview: reads an export and tries the three qualities on photos. Nothing is uploaded or deleted.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int TOP = 10;
    private readonly string _outputRoot;
    private TakeoutLibrary? _library;
    private CancellationTokenSource? _stop;

    public MainViewModel() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Blaze preview"))
    {
    }

    internal MainViewModel(string outputRoot) => _outputRoot = outputRoot;

    /// <summary>Set by the window: show a folder in the file manager.</summary>
    internal Action<string> OpenFolder { get; set; } = _ => { };

    public string EngineText => PowerToys.Find() is string path ? $"PowerToys found: {path}" : "PowerToys Image Resizer was not found, so Blaze's own compressor does all the work.";

    public ObservableCollection<FileRow> Files { get; } = new();
    public ObservableCollection<AlbumRow> Albums { get; } = new();
    public ObservableCollection<TryRow> Tries { get; } = new();
    public PresetTotal[] Totals { get; } = QualityPreset.All.Select(p => new PresetTotal(p)).ToArray();

    [ObservableProperty] private int _tab;
    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] private bool _isBusy;
    [ObservableProperty] private bool _hasLibrary;
    [ObservableProperty] private bool _hasTries;
    [ObservableProperty] private string _photosText = "";
    [ObservableProperty] private string _videosText = "";
    [ObservableProperty] private string _albumsText = "";
    [ObservableProperty] private string _noteText = "";
    /// <summary>0 = photos, 1 = videos, 2 = both.</summary>
    [ObservableProperty] private int _filter;
    private string? _outputFolder;

    public bool IsIdle => IsBusy == false;

    partial void OnFilterChanged(int value) => _ = ShowFilesAsync();

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private void ShowResults()
    {
        if (_outputFolder != null)
        {
            OpenFolder(_outputFolder);
        }
    }

    internal Task ReadExportAsync(IReadOnlyList<string> zips) => RunAsync("Reading the export", async cancel =>
    {
        Progress<ScanProgress> progress = new(p =>
        {
            Progress = p.Fraction * 100;
            Message = $"Reading the export: {p.Files:N0} photos and videos found";
        });
        _library = await Task.Run(() => TakeoutLibrary.Read(zips, progress, cancel), cancel);
        PhotosText = Bytes.Text(_library.TotalSize(MediaKind.Photo));
        VideosText = Bytes.Text(_library.TotalSize(MediaKind.Video));
        AlbumsText = $"{_library.Albums.Count:N0}";
        int jpeg = _library.Items.Count(i => i.NotYet == null);
        NoteText = $"{_library.Items.Count:N0} files. {jpeg:N0} photos can be shrunk now." +
                   (_library.FromOthers > 0 ? $" {_library.FromOthers:N0} from other people's shared albums are left out, because they use their storage." : "");
        Albums.Clear();
        long largest = _library.Albums.FirstOrDefault()?.Size ?? 0;
        foreach (LibraryAlbum album in _library.Albums)
        {
            Albums.Add(new AlbumRow(album, largest));
        }

        HasLibrary = true;
        Tab = 0;
        await ShowFilesAsync();
        return "Export read. Your .zip files were not changed.";
    });

    internal async Task ShowFilesAsync()
    {
        if (_library == null)
        {
            return;
        }

        MediaKind? kind = Filter switch { 0 => MediaKind.Photo, 1 => MediaKind.Video, _ => null };
        Files.Clear();
        List<FileRow> rows = _library.Largest(kind).Take(TOP).Select(i => new FileRow(i)).ToList();
        rows.ForEach(Files.Add);
        foreach (FileRow row in rows.Where(r => r.Item.Kind == MediaKind.Photo))
        {
            row.Thumbnail = await Task.Run(() => Thumbnail(row.Item.ExtractTo));
        }
    }

    [RelayCommand]
    private Task TrySelected() => TryAsync(Files.Where(f => f.IsSelected && f.CanShrink).Select(f => f.Item));

    [RelayCommand]
    private Task TryAlbum(AlbumRow row) => TryAsync(row.Album.Items.Where(i => i.NotYet == null).OrderByDescending(i => i.Size).Take(TOP));

    private Task TryAsync(IEnumerable<LibraryItem> items) => TryAsync(items.Select(i => new TryRow(i.Name, i.Size, i.ExtractTo)).ToList());

    internal Task TryPhotosAsync(IEnumerable<string> paths) =>
        TryAsync(paths.Select(p => new TryRow(Path.GetFileName(p), new FileInfo(p).Length, to => File.Copy(p, to, true))).ToList());

    private Task TryAsync(List<TryRow> rows)
    {
        if (rows.Count == 0)
        {
            Error = "Tick at least one photo that can be shrunk.";
            return Task.CompletedTask;
        }

        return RunAsync("Shrinking", async cancel =>
        {
            Tries.Clear();
            rows.ForEach(Tries.Add);
            HasTries = true;
            Tab = 2;
            foreach (PresetTotal total in Totals)
            {
                (total.Saving, total.Detail) = ("–", "");
            }

            _outputFolder = Path.Combine(_outputRoot, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", CultureInfo.InvariantCulture));
            string originals = Directory.CreateDirectory(Path.Combine(_outputFolder, "Original")).FullName;
            foreach (QualityPreset preset in QualityPreset.All)
            {
                Directory.CreateDirectory(Path.Combine(_outputFolder, preset.Name));
            }

            int done = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                TryRow row = rows[i];
                // Numbered: names repeat within a library.
                string name = $"{i + 1:00} {Safe(row.Name)}";
                string original = Path.Combine(originals, name);
                await Task.Run(() => row.CopyTo(original), cancel);
                row.Thumbnail = await Task.Run(() => Thumbnail(original));
                foreach (TryCell cell in row.Cells)
                {
                    cancel.ThrowIfCancellationRequested();
                    Message = $"Shrinking photo {i + 1} of {rows.Count}: {row.Name}, {cell.Name}";
                    (cell.IsWorking, cell.Status) = (true, "Shrinking");
                    cell.Show(await Task.Run(() => PhotoShrinker.Shrink(original, Path.Combine(_outputFolder, cell.Name, name), cell.Preset)));
                    Progress = 100.0 * ++done / (rows.Count * row.Cells.Length);
                    ShowTotals();
                }
            }

            return $"Done. The copies are in {_outputFolder}";
        });
    }

    private void ShowTotals()
    {
        for (int i = 0; i < Totals.Length; i++)
        {
            List<ShrinkResult> results = Tries.Select(t => t.Cells[i].Result).OfType<ShrinkResult>().ToList();
            long before = results.Sum(r => r.Before), after = results.Sum(r => r.After);
            Totals[i].Saving = before == 0 ? "–" : $"{100.0 * (before - after) / before:0}% smaller";
            Totals[i].Detail = $"{Bytes.Text(before)} → {Bytes.Text(after)}, {results.Count(r => r.Status == ShrinkStatus.Shrunk)} of {results.Count} photos shrunk";
        }
    }

    private async Task RunAsync(string what, Func<CancellationToken, Task<string>> work)
    {
        if (IsBusy)
        {
            return;
        }

        using CancellationTokenSource stop = _stop = new();
        (IsBusy, Error, Progress, Message) = (true, "", 0, what);
        try
        {
            string result = await work(stop.Token);
            // Progress reports still queued must not replace it.
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            Message = result;
        }
        catch (OperationCanceledException)
        {
            foreach (TryCell cell in Tries.SelectMany(t => t.Cells).Where(c => c.Result == null))
            {
                (cell.IsWorking, cell.Status) = (false, "Not done");
            }

            Message = "Stopped.";
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            (Error, Message) = (e.Message, "");
        }
        finally
        {
            _stop = null;
            IsBusy = false;
        }
    }

    private static string Safe(string name) => string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c));

    private static Bitmap? Thumbnail(Action<string> copyTo)
    {
        string temp = Path.Combine(Path.GetTempPath(), $"blaze-{Guid.NewGuid():N}");
        try
        {
            copyTo(temp);
            return Thumbnail(temp);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private static Bitmap? Thumbnail(string path)
    {
        try
        {
            MagickReadSettings fast = new();
            fast.SetDefine(MagickFormat.Jpeg, "size", "400x400");
            using MagickImage image = new(path, fast);
            image.AutoOrient();
            image.Thumbnail(200, 200);
            image.Strip();
            return new Bitmap(new MemoryStream(image.ToByteArray(MagickFormat.Png)));
        }
        catch (Exception e) when (e is MagickException or IOException)
        {
            return null;
        }
    }
}
