using System.Collections.ObjectModel;
using System.Globalization;
using System.IO.Compression;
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

/// <summary>One photo at one quality.</summary>
public sealed partial class TryCell : ObservableObject
{
    internal TryCell(QualityPreset preset) => Preset = preset;
    internal QualityPreset Preset { get; }
    internal ShrinkResult? Result { get; private set; }
    internal string Original { get; private set; } = "";
    internal string Copy { get; private set; } = "";
    public string Name => Preset.Name;
    [ObservableProperty] private string _status = "Waiting";
    [ObservableProperty] private string _detail = "";
    [ObservableProperty] private bool _isWorking;
    [ObservableProperty] private bool _isGood;

    internal void Show(ShrinkResult result, string original, string copy)
    {
        (Original, Copy) = (original, copy);
        Result = result;
        IsWorking = false;
        IsGood = result.Status == ShrinkStatus.Shrunk;
        Status = result.Status switch
        {
            ShrinkStatus.Shrunk => $"{Bytes.Text(result.After)}  (-{result.Saving:P0})".Replace(" %", "%"),
            ShrinkStatus.LeftAlone => "Left alone",
            _ => "Failed",
        };
        Detail = result.Status == ShrinkStatus.Shrunk ? $"Made by {result.Note}" : result.Note;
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

public sealed record ComparisonView(string Title, string BeforeText, string AfterText, Bitmap Before, Bitmap After);

/// <summary>The preview: tries the three qualities on a batch of photos. Nothing is uploaded or deleted.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    private const int MAX_BATCH = 50;
    private static readonly string[] JPEG = { ".jpg", ".jpeg" };
    private readonly string _outputRoot;
    private CancellationTokenSource? _stop;
    private string? _outputFolder;

    // Not in Pictures: OneDrive often backs that folder up, which would upload every copy.
    public MainViewModel() : this(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Blaze preview"))
    {
    }

    internal MainViewModel(string outputRoot) => _outputRoot = outputRoot;

    /// <summary>Set by the window: show a folder in the file manager.</summary>
    internal Action<string> OpenFolder { get; set; } = _ => { };

    public string EngineText => PowerToys.Find() is string path
        ? $"PowerToys found: {path}"
        : "PowerToys Image Resizer was not found, so Blaze's own compressor does all the work.";

    public ObservableCollection<TryRow> Tries { get; } = new();
    public PresetTotal[] Totals { get; } = QualityPreset.All.Select(p => new PresetTotal(p)).ToArray();

    [ObservableProperty] private string _error = "";
    [ObservableProperty] private string _message = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsIdle))] private bool _isBusy;
    [ObservableProperty] private bool _hasTries;
    [ObservableProperty] private ComparisonView? _comparison;

    public bool IsIdle => IsBusy == false;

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

    [RelayCommand]
    private void CloseComparison() => Comparison = null;

    [RelayCommand]
    private async Task CompareAsync(TryCell cell)
    {
        if (cell.Result is not { Status: ShrinkStatus.Shrunk } result)
        {
            return;
        }

        try
        {
            (Bitmap before, Bitmap after) = await Task.Run(() => SamePart(cell.Original, cell.Copy));
            Comparison = new ComparisonView($"{Path.GetFileName(cell.Original)}, {cell.Name}", $"Original, {Bytes.Text(result.Before)}", $"{cell.Name}, {Bytes.Text(result.After)}", before, after);
        }
        catch (Exception e) when (e is MagickException or IOException)
        {
            Error = $"The two photos can't be opened any more: {e.Message}";
        }
    }

    /// <summary>JPEG photos, or .zip files that contain them.</summary>
    internal Task TryPhotosAsync(IReadOnlyList<string> paths) => RunAsync(async cancel =>
    {
        (List<TryRow> rows, int skipped) = await Task.Run(() => Open(paths), cancel);
        if (rows.Count == 0)
        {
            throw new InvalidDataException("There are no JPEG photos in what you chose.");
        }

        if (rows.Count > MAX_BATCH)
        {
            throw new InvalidDataException($"That is {rows.Count} photos. Choose at most {MAX_BATCH} at a time.");
        }

        Comparison = null;
        Tries.Clear();
        rows.ForEach(Tries.Add);
        HasTries = true;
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
            cancel.ThrowIfCancellationRequested();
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
                string copy = Path.Combine(_outputFolder, cell.Name, name);
                cell.Show(await Task.Run(() => PhotoShrinker.Shrink(original, copy, cell.Preset)), original, copy);
                Progress = 100.0 * ++done / (rows.Count * row.Cells.Length);
                ShowTotals();
            }
        }

        return $"Done. The copies are in {_outputFolder}" + (skipped > 0 ? $". Skipped because they are not JPEG photos: {skipped}." : "");
    });

    /// <summary>Largest first, so the photos that matter most show their result first.</summary>
    private static (List<TryRow> Rows, int Skipped) Open(IReadOnlyList<string> paths)
    {
        List<(string Name, long Size, Action<string> CopyTo)> photos = new();
        int skipped = 0;
        foreach (string path in paths)
        {
            if (IsJpeg(path))
            {
                photos.Add((Path.GetFileName(path), new FileInfo(path).Length, to => File.Copy(path, to, true)));
            }
            else if (Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                ZipArchive zip;
                try
                {
                    zip = ZipFile.OpenRead(path);
                }
                catch (InvalidDataException)
                {
                    throw new InvalidDataException($"{Path.GetFileName(path)} is not a complete .zip file. Download it again.");
                }

                using (zip)
                {
                    foreach (ZipArchiveEntry entry in zip.Entries.Where(e => e.Name != ""))
                    {
                        if (IsJpeg(entry.Name) == false)
                        {
                            skipped++;
                            continue;
                        }

                        string inside = entry.FullName;
                        photos.Add((entry.Name, entry.Length, to =>
                        {
                            using ZipArchive again = ZipFile.OpenRead(path);
                            (again.GetEntry(inside) ?? throw new InvalidDataException($"{inside} is no longer in {path}")).ExtractToFile(to, true);
                        }));
                    }
                }
            }
            else
            {
                skipped++;
            }
        }

        return (photos.OrderByDescending(p => p.Size).Select(p => new TryRow(p.Name, p.Size, p.CopyTo)).ToList(), skipped);
    }

    private static bool IsJpeg(string path) => JPEG.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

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

    private async Task RunAsync(Func<CancellationToken, Task<string>> work)
    {
        if (IsBusy)
        {
            return;
        }

        using CancellationTokenSource stop = _stop = new();
        (IsBusy, Error, Progress, Message) = (true, "", 0, "Opening the photos");
        try
        {
            Message = await work(stop.Token);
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

    /// <summary>The middle of both photos as they look at the original's full size.</summary>
    private static (Bitmap Before, Bitmap After) SamePart(string originalPath, string copyPath)
    {
        using MagickImage original = new(originalPath);
        using MagickImage copy = new(copyPath);
        original.AutoOrient();
        copy.AutoOrient();
        double scale = (double)original.Width / copy.Width;
        uint width = Math.Min(original.Width, 900), height = Math.Min(original.Height, 900);
        Bitmap before = Cut(original, width, height);
        Bitmap after = Cut(copy, (uint)Math.Max(1, width / scale), (uint)Math.Max(1, height / scale));
        return (before, after);

        Bitmap Cut(MagickImage image, uint w, uint h)
        {
            image.Crop(w, h, Gravity.Center);
            image.ResetPage();
            image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
            ToScreen(image);
            return new Bitmap(new MemoryStream(image.ToByteArray(MagickFormat.Png)));
        }
    }

    /// <summary>The window draws sRGB; phones save wider colours with a profile.</summary>
    private static void ToScreen(MagickImage image)
    {
        if (image.GetColorProfile() != null)
        {
            image.TransformColorSpace(ColorProfiles.SRGB);
        }

        image.Strip();
    }

    private static string Safe(string name) => string.Concat(name.Select(c => c < ' ' || "<>:\"/\\|?*".Contains(c) ? '_' : c));

    private static Bitmap? Thumbnail(string path)
    {
        try
        {
            MagickReadSettings fast = new();
            fast.SetDefine(MagickFormat.Jpeg, "size", "400x400");
            using MagickImage image = new(path, fast);
            image.AutoOrient();
            image.Thumbnail(200, 200);
            ToScreen(image);
            return new Bitmap(new MemoryStream(image.ToByteArray(MagickFormat.Png)));
        }
        catch (Exception e) when (e is MagickException or IOException)
        {
            return null;
        }
    }
}
