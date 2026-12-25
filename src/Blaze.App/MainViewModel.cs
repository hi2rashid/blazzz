using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Blaze.Google;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageMagick;
using Newtonsoft.Json;

namespace Blaze.App;

/// <summary>The four steps, and what they share.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int TOP = 10;
    private const uint COMPARE_SIZE = 900;
    private readonly AppServices _services;
    private readonly string _temp;
    private readonly List<PhotoTile> _photos = new();
    private GoogleAccount _account = GoogleAccount.Unknown;
    private CancellationTokenSource? _signIn;
    private CancellationTokenSource? _scan;

    public MainViewModel() : this(AppServices.Default())
    {
    }

    internal MainViewModel(AppServices services)
    {
        _services = services;
        _temp = services.NewTempFolder();
        Qualities = new QualityOption[]
        {
            new(QualityPreset.Optimal, "Optimal Savings (Recommended)", "up to 12 megapixels, good quality"),
            new(QualityPreset.Maximum, "Maximum Savings", "up to 8 megapixels, high compression"),
            new(QualityPreset.Balanced, "Balanced", "up to 16 megapixels, light compression"),
        };
        _quality = Qualities.FirstOrDefault(q => q.Preset.Name == services.Settings.Quality) ?? Qualities[0];
        _quality.IsSelected = true;
        _batchSize = BatchSizes.Contains(services.Settings.BatchSize) ? services.Settings.BatchSize : BatchSizes[0];
        ShowStep();
        ShowOriginals();
    }

    public void Dispose()
    {
        _signIn?.Cancel();
        _scan?.Cancel();
        _stop?.Cancel();
        try
        {
            Directory.Delete(_temp, true);
        }
        catch (IOException)
        {
            // A photo is still being read; Windows clears its temp folder itself.
        }
    }

    /// <summary>Continues with the account of last time.</summary>
    internal async Task StartAsync()
    {
        if (_services.Login?.IsSignedIn == true)
        {
            await ConnectAsync(signIn: false);
        }
    }

    // ---- The bar at the top

    public StepItem[] Steps { get; } = { new(1, "WELCOME & IMPORT"), new(2, "DASHBOARD & OPTIONS"), new(3, "SHRINKING PROGRESS"), new(4, "RECLAIM STORAGE") };

    [ObservableProperty] private int _step = 1;
    [ObservableProperty] private string _error = "";

    public bool IsWelcome => Step == 1;
    public bool IsDashboard => Step == 2;
    public bool IsShrinking => Step == 3;
    public bool IsReclaim => Step == 4;

    partial void OnStepChanged(int value)
    {
        Error = "";
        ShowStep();
        foreach (string name in new[] { nameof(IsWelcome), nameof(IsDashboard), nameof(IsShrinking), nameof(IsReclaim) })
        {
            OnPropertyChanged(name);
        }
    }

    private void ShowStep()
    {
        foreach (StepItem step in Steps)
        {
            step.IsCurrent = step.Number == Step;
            step.IsDone = step.Number < Step;
        }
    }

    [RelayCommand]
    private void GoTo(StepItem step)
    {
        bool open = IsRunning ? step.Number == 3 : step.Number switch { 1 => true, 2 => _photos.Count > 0, 3 => HasRun, _ => true };
        if (open)
        {
            Step = step.Number;
        }
    }

    [RelayCommand]
    private void ClearError() => Error = "";

    // ---- 01 Welcome: the account

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SignInText))] private bool _isSignedIn;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SignInText))] private bool _isSigningIn;
    [ObservableProperty] private string _email = "Not signed in";
    [ObservableProperty] private string _storageText = "";
    [ObservableProperty] private string _storageNote = "";
    [ObservableProperty] private double _storagePercent;
    [ObservableProperty] private bool _hasStorage;

    public string SignInText => IsSigningIn ? "Waiting for your browser..." : "Sign in with Google";

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (_services.Login == null)
        {
            IsSettingsOpen = true;
            return;
        }

        await ConnectAsync(signIn: true);
    }

    [RelayCommand]
    private void CancelSignIn() => _signIn?.Cancel();

    [RelayCommand]
    private void SignOut()
    {
        if (IsRunning == false)
        {
            _services.Login?.SignOut();
            ShowAccount(false, GoogleAccount.Unknown);
        }
    }

    private async Task ConnectAsync(bool signIn)
    {
        if (IsSigningIn)
        {
            return;
        }

        using CancellationTokenSource cancel = _signIn = new();
        IsSigningIn = signIn;
        Error = "";
        try
        {
            GoogleLogin login = _services.Login!;
            if (signIn)
            {
                await login.SignInAsync(cancel.Token);
            }

            ShowAccount(true, await _services.AccountAsync(await login.AccessTokenAsync(cancel.Token), cancel.Token));
        }
        catch (OperationCanceledException)
        {
            ShowAccount(false, GoogleAccount.Unknown);
        }
        catch (GoogleLoginException e)
        {
            Error = e.Message;
            ShowAccount(false, GoogleAccount.Unknown);
        }
        catch (HttpRequestException)
        {
            Error = "Google can't be reached. Check your internet connection and sign in again.";
            ShowAccount(false, GoogleAccount.Unknown);
        }
        finally
        {
            _signIn = null;
            IsSigningIn = false;
        }
    }

    private void ShowAccount(bool signedIn, GoogleAccount account)
    {
        _account = account;
        IsSignedIn = signedIn;
        Email = signedIn ? account.Email ?? "Google account" : "Not signed in";
        HasStorage = signedIn && account is { Used: not null, Limit: > 0 };
        if (HasStorage)
        {
            StoragePercent = 100.0 * account.Used!.Value / account.Limit!.Value;
            StorageText = $"  •  {Text.Bytes(account.Used.Value)} of {Text.Bytes(account.Limit.Value)} used ";
            StorageNote = $"({StoragePercent:0}% full{(StoragePercent >= 95 ? " • Storage critical" : "")})";
        }

        ShowTotals();
    }

    // ---- 01 Welcome: the photos

    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private double _scanPercent;
    [ObservableProperty] private string _scanTitle = "No photos yet";
    [ObservableProperty] private string _scanDetail = "Add a .zip file or some photos to continue";
    [ObservableProperty] private bool _canContinue;

    [RelayCommand]
    private void OpenGooglePhotos() => _services.Open("https://photos.google.com/");

    internal async Task AddPhotosAsync(IReadOnlyList<string> paths)
    {
        if (IsScanning || IsRunning || paths.Count == 0)
        {
            return;
        }

        using CancellationTokenSource cancel = _scan = new();
        (IsScanning, CanContinue, Error, ScanPercent, ScanTitle, ScanDetail) = (true, false, "", 0, "Opening your photos...", "");
        Progress<ScanProgress> progress = new(p =>
        {
            if (IsScanning)
            {
                ScanPercent = p.Fraction * 100;
                ScanDetail = $"Found {p.Found:N0} files  •  {ScanPercent:0}% scanned";
            }
        });
        try
        {
            IReadOnlyList<PhotoFile> files = await Task.Run(() => PhotoSource.Open(paths, _temp, progress, cancel.Token), cancel.Token);
            _photos.Clear();
            _photos.AddRange(files.Select(f => new PhotoTile(f, ShowTotals)));
            int ready = _photos.Count(p => p.CanShrink);
            (ScanPercent, ScanTitle) = (100, $"{Text.Photos(ready)} ready");
            ScanDetail = _photos.Count > ready ? $"Can't be shrunk yet: {_photos.Count - ready:N0}" : Text.Bytes(files.Sum(f => f.Size));
            CanContinue = true;
            ShowAll = false;
            ShowPhotos();
            ShowTotals();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException)
        {
            Error = e is OperationCanceledException ? "" : e.Message;
            CanContinue = _photos.Count > 0;
            (ScanPercent, ScanTitle, ScanDetail) = (0, CanContinue ? "Your earlier photos are still here" : "No photos yet", "");
        }
        finally
        {
            _scan = null;
            IsScanning = false;
        }
    }

    [RelayCommand]
    private void Continue() => Step = 2;

    // ---- 02 Dashboard

    public QualityOption[] Qualities { get; }
    public int[] BatchSizes { get; } = { 10, 25, 50 };
    public ObservableCollection<PhotoTile> Shown { get; } = new();

    private QualityOption _quality;
    [ObservableProperty] private int _batchSize;
    /// <summary>0 = photos, 1 = videos, 2 = both.</summary>
    [ObservableProperty] private int _filter;
    [ObservableProperty] private bool _showAll;
    [ObservableProperty] private string _listTitle = "";
    [ObservableProperty] private string _showAllText = "";
    [ObservableProperty] private bool _canShowAll;
    [ObservableProperty] private string _savingText = "0 MB";
    [ObservableProperty] private string _savingDetail = "";
    [ObservableProperty] private string _photosText = "";
    [ObservableProperty] private string _photosNote = "";
    [ObservableProperty] private double _photosPercent;
    [ObservableProperty] private string _videosText = "";
    [ObservableProperty] private string _videosNote = "";
    [ObservableProperty] private string _countText = "";
    [ObservableProperty] private string _destination = "";
    [ObservableProperty] private string _startNote = "";
    [ObservableProperty] private bool _canStart;

    public bool Is10 => BatchSize == 10;
    public bool Is25 => BatchSize == 25;
    public bool Is50 => BatchSize == 50;

    partial void OnFilterChanged(int value) => ShowPhotos();

    partial void OnShowAllChanged(bool value) => ShowPhotos();

    partial void OnBatchSizeChanged(int value)
    {
        foreach (string name in new[] { nameof(Is10), nameof(Is25), nameof(Is50) })
        {
            OnPropertyChanged(name);
        }

        _services.Settings.BatchSize = value;
        _services.SaveSettings();
    }

    [RelayCommand]
    private void SetBatchSize(string size) => BatchSize = int.Parse(size, System.Globalization.CultureInfo.InvariantCulture);

    [RelayCommand]
    private void ToggleShowAll() => ShowAll = !ShowAll;

    [RelayCommand]
    private void ChooseQuality(QualityOption option)
    {
        _quality = option;
        foreach (QualityOption q in Qualities)
        {
            q.IsSelected = q == option;
        }

        _services.Settings.Quality = option.Preset.Name;
        _services.SaveSettings();
        ShowTotals();
    }

    private void ShowPhotos()
    {
        List<PhotoTile> matching = _photos.Where(p => Filter == 2 || (p.File.Kind == MediaKind.Video) == (Filter == 1)).ToList();
        Shown.Clear();
        foreach (PhotoTile tile in ShowAll ? matching : matching.Take(TOP))
        {
            Shown.Add(tile);
        }

        string what = Filter switch { 0 => "PHOTOS", 1 => "VIDEOS", _ => "FILES" };
        ListTitle = matching.Count == 0 ? $"NO {what} IN THIS BATCH" : ShowAll || matching.Count <= TOP ? $"YOUR {what}, LARGEST FIRST" : $"TOP {TOP} LARGEST {what}";
        CanShowAll = matching.Count > TOP;
        ShowAllText = ShowAll ? $"Show only the {TOP} largest" : $"View all ({matching.Count:N0})...";
    }

    private List<PhotoTile> Selected => _photos.Where(p => p.IsSelected && p.CanShrink).ToList();

    private void ShowTotals()
    {
        foreach (PhotoTile tile in _photos)
        {
            tile.Show(_quality.Preset);
        }

        List<PhotoTile> selected = Selected;
        long before = selected.Sum(p => p.File.Size), after = selected.Sum(p => p.After);
        foreach (QualityOption option in Qualities)
        {
            option.Detail = before == 0 ? option.About : $"~{Text.Percent(before, selected.Sum(p => p.File.Estimate(option.Preset)))} smaller, {option.About}";
        }

        SavingText = Text.Bytes(before - after);
        SavingDetail = before == 0 ? "Tick at least one photo" : $"These {Text.Photos(selected.Count)} would take ~{Text.Percent(before, after)} less space";
        PhotosText = $"Photos: {Text.Bytes(before)} → ~{Text.Bytes(after)}";
        PhotosNote = $" ({Text.Bytes(before - after)} potential savings)";
        PhotosPercent = before == 0 ? 0 : 100.0 * (before - after) / before;
        long videos = _photos.Where(p => p.File.Kind == MediaKind.Video).Sum(p => p.File.Size);
        VideosText = $"Videos: {Text.Bytes(videos)}";
        VideosNote = " (Videos coming soon)";
        CountText = selected.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        Destination = IsSignedIn ? "New 'Blaze_Shrunk' album in Google Photos" : "Folder on this PC";
        StartNote = IsSignedIn
            ? "Safe & verified: Originals are untouched until you review and delete them in Step 04."
            : "You're not signed in, so the smaller copies stay on this PC and nothing is uploaded.";
        CanStart = selected.Count > 0 && IsRunning == false;
    }

    // ---- Comparing one photo at the chosen quality

    [ObservableProperty] private ComparisonView? _comparison;
    [ObservableProperty] private bool _isComparing;

    [RelayCommand]
    private void CloseComparison() => Comparison = null;

    [RelayCommand]
    private async Task CompareAsync(PhotoTile tile)
    {
        if (tile.CanShrink == false || IsComparing)
        {
            return;
        }

        IsComparing = true;
        Error = "";
        QualityPreset preset = _quality.Preset;
        string copy = Path.Combine(_temp, "compare.jpg");
        try
        {
            ShrinkResult result = await Task.Run(() => PhotoShrinker.Shrink(tile.File.Path, copy, preset));
            if (result.Status != ShrinkStatus.Shrunk)
            {
                Error = $"{tile.Name}: {result.Note}";
                return;
            }

            (byte[] before, byte[] after) = await Task.Run(() => ScreenPicture.SamePart(tile.File.Path, copy, COMPARE_SIZE));
            Comparison = new ComparisonView(tile.Name, $"Original, {Text.Bytes(result.Before)}",
                $"{preset.Name}, {Text.Bytes(result.After)} (-{Text.Percent(result.Before, result.After)}), made by {result.Note}", Text.Picture(before)!, Text.Picture(after)!);
        }
        catch (Exception e) when (e is MagickException or IOException)
        {
            Error = $"{tile.Name} can't be compared: {e.Message}";
        }
        finally
        {
            IsComparing = false;
        }
    }

    // ---- 03 Shrinking

    private BatchRunner? _runner;
    private CancellationTokenSource? _stop;
    private readonly Stopwatch _clock = new();
    private Dictionary<RunItem, RunTile> _tiles = new();
    private bool _uploads;
    private string _copies = "";

    public ObservableCollection<RunTile> Batch { get; } = new();
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _isPaused;
    [ObservableProperty] private bool _hasRun;
    [ObservableProperty] private string _runTitle = "";
    [ObservableProperty] private string _runDetail = "";
    [ObservableProperty] private string _timeText = "";
    [ObservableProperty] private string _batchTitle = "";
    [ObservableProperty] private string _savedText = "0 MB";
    [ObservableProperty] private string _savedLabel = "";
    [ObservableProperty] private string _savedDetail = "";
    [ObservableProperty] private double _runPercent;
    [ObservableProperty] private string _runPercentText = "";
    [ObservableProperty] private string _runFooter = "";
    [ObservableProperty] private bool _canRetry;
    [ObservableProperty] private bool _canReview;
    [ObservableProperty] private bool _canOpenCopies;

    public string PauseText => IsPaused ? "RESUME" : "PAUSE";

    partial void OnIsPausedChanged(bool value) => OnPropertyChanged(nameof(PauseText));

    [RelayCommand]
    private Task StartShrinking() => RunAsync(Selected.Select(p => p.File).ToList());

    /// <summary>Everything that failed or was stopped.</summary>
    [RelayCommand]
    private Task Retry() => RunAsync(_tiles.Keys.Where(i => i.State is PhotoState.Failed or PhotoState.Stopped).Select(i => i.File).ToList());

    [RelayCommand]
    private void Pause()
    {
        if (_runner != null && IsRunning)
        {
            _runner.IsPaused = IsPaused = !IsPaused;
            RunTitle = IsPaused ? "PAUSED" : "SHRINKING YOUR PHOTOS...";
        }
    }

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private void Review() => Step = 4;

    [RelayCommand]
    private void OpenCopies() => _services.Open(_copies);

    private async Task RunAsync(IReadOnlyList<PhotoFile> files)
    {
        if (files.Count == 0 || IsRunning)
        {
            return;
        }

        using CancellationTokenSource stop = _stop = new();
        _uploads = IsSignedIn;
        _copies = Path.Combine(_services.CopiesFolder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture));
        BatchRunner runner = _runner = new BatchRunner(files, BatchSize, _quality.Preset, _copies, _services.History, _uploads ? _services.Uploader(_account) : null);
        Dictionary<string, Bitmap?> pictures = _photos.ToDictionary(p => p.File.Hash, p => p.Thumbnail);
        _tiles = runner.Batches.SelectMany(b => b).ToDictionary(i => i, i => new RunTile(i, pictures.GetValueOrDefault(i.File.Hash)));
        runner.Changed += item => Dispatcher.UIThread.Post(() => ShowItem(runner, item));
        runner.BatchStarted += index => Dispatcher.UIThread.Post(() => ShowBatch(runner, index));

        (IsRunning, IsPaused, HasRun, CanRetry, CanReview, CanOpenCopies, RunTitle) = (true, false, true, false, false, false, "SHRINKING YOUR PHOTOS...");
        SavedLabel = _uploads ? "READY TO RECLAIM" : "SMALLER ON THIS PC";
        RunFooter = _uploads ? "Safe & verified: Originals on Google Photos are untouched until you delete them in Step 04." : $"Not signed in: the copies are saved in {_copies}";
        Step = 3;
        ShowBatch(runner, 0);
        ShowRun();
        _clock.Restart();
        string title = "FINISHED", problem = "";
        try
        {
            await Task.Run(() => runner.RunAsync(stop.Token));
        }
        catch (OperationCanceledException)
        {
            title = "STOPPED";
        }
        catch (Exception e) when (e is StorageFullException or GoogleLoginException or PhotosApiException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            (title, problem) = ("STOPPED", e is HttpRequestException ? "The connection to Google was lost. Try again when you're online." : e.Message);
        }

        // Changes reported by the last photos are still on their way here.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        _clock.Stop();
        _stop = null;
        (IsRunning, IsPaused, RunTitle, Error) = (false, false, title, problem);
        foreach (RunTile tile in _tiles.Values)
        {
            tile.Refresh();
        }

        CanRetry = _tiles.Keys.Any(i => i.State is PhotoState.Failed or PhotoState.Stopped);
        CanReview = _uploads;
        CanOpenCopies = _uploads == false && _tiles.Keys.Any(i => i.State == PhotoState.SavedOnPc);
        if (_uploads)
        {
            if (_services.Login?.IsSignedIn != true)
            {
                ShowAccount(false, GoogleAccount.Unknown);
            }
            else if (_account is { Used: long used })
            {
                ShowAccount(true, _account with { Used = used + _tiles.Keys.Where(i => i.State == PhotoState.Confirmed).Sum(i => i.After ?? 0) });
            }
        }

        ShowRun();
        ShowOriginals();
        ShowTotals();
    }

    private void ShowBatch(BatchRunner runner, int index)
    {
        if (runner != _runner)
        {
            return;
        }

        Batch.Clear();
        foreach (RunItem item in runner.Batches[index])
        {
            Batch.Add(_tiles[item]);
        }

        BatchTitle = $"CURRENT BATCH: {Text.Photos(Batch.Count).ToUpperInvariant()}" + (runner.Batches.Count > 1 ? $"  (BATCH {index + 1} OF {runner.Batches.Count})" : "");
        ShowRun();
    }

    private void ShowItem(BatchRunner runner, RunItem item)
    {
        if (runner != _runner)
        {
            return;
        }

        _tiles[item].Refresh();
        if (item.State == PhotoState.Confirmed)
        {
            _services.SaveThumbnail(item.File);
        }

        if (item.IsFinished)
        {
            ShowRun();
        }
    }

    private void ShowRun()
    {
        List<RunItem> items = _tiles.Keys.ToList();
        List<RunItem> done = items.Where(i => i.IsFinished && i.State != PhotoState.Stopped).ToList();
        List<RunItem> shrunk = items.Where(i => i.State is PhotoState.Confirmed or PhotoState.SavedOnPc).ToList();
        int failed = items.Count(i => i.State == PhotoState.Failed), alone = items.Count(i => i.State == PhotoState.LeftAlone);
        long before = shrunk.Sum(i => i.File.Size), after = shrunk.Sum(i => i.After ?? 0);
        RunPercent = items.Count == 0 ? 0 : 100.0 * done.Count / items.Count;
        RunPercentText = $"{RunPercent:0}% complete";
        RunDetail = $"{done.Count:N0} of {Text.Photos(items.Count)}  •  {RunPercentText}";
        SavedText = Text.Bytes(before - after);
        SavedDetail = _uploads ? "Freed once you delete the originals in step 04" : $"{Text.Bytes(before)} → {Text.Bytes(after)}";
        double left = items.Where(i => i.IsFinished == false).Sum(i => (double)i.File.Size), worked = done.Sum(i => (double)i.File.Size);
        TimeText = IsRunning
            ? worked == 0 ? "Estimating the time..." : "Estimated time remaining: " + Text.Duration(_clock.Elapsed * (left / worked))
            : $"{shrunk.Count:N0} shrunk" + (alone > 0 ? $", {alone:N0} left alone" : "") + (failed > 0 ? $", {failed:N0} failed" : "");
    }

    // ---- 04 Reclaim storage

    public ObservableCollection<OriginalRow> Originals { get; } = new();
    public ObservableCollection<OriginalRow> Finished { get; } = new();
    [ObservableProperty] private bool _hasOriginals;
    [ObservableProperty] private string _reclaimText = "0 MB";
    [ObservableProperty] private string _reclaimDetail = "";
    [ObservableProperty] private double _reclaimPercent;
    [ObservableProperty] private string _reclaimCount = "";
    [ObservableProperty] private bool _isHistoryOpen;
    [ObservableProperty] private string _historyText = "";

    private void ShowOriginals()
    {
        Dictionary<string, Bitmap?> pictures = _photos.ToDictionary(p => p.File.Hash, p => p.Thumbnail);
        Originals.Clear();
        foreach (FinishedPhoto photo in _services.History.Photos.Where(p => p.OriginalDeleted == false).OrderByDescending(p => p.Before))
        {
            Originals.Add(new OriginalRow(photo, pictures.GetValueOrDefault(photo.Hash) ?? Text.Picture(_services.LoadThumbnail(photo.Hash)), OnOriginalTicked));
        }

        HasOriginals = Originals.Count > 0;
        ShowReclaim();
    }

    private void OnOriginalTicked(OriginalRow row)
    {
        _services.History.SetDeleted(row.Photo, row.IsDeleted);
        ShowReclaim();
    }

    private void ShowReclaim()
    {
        long all = Originals.Sum(o => o.Photo.Before), gone = Originals.Where(o => o.IsDeleted).Sum(o => o.Photo.Before);
        ReclaimText = Text.Bytes(all - gone);
        ReclaimPercent = all == 0 ? 0 : 100.0 * gone / all;
        ReclaimDetail = $"{Text.Bytes(gone)} of {Text.Bytes(all)} deleted by you";
        ReclaimCount = $"ORIGINALS TO DELETE: {Originals.Count(o => o.IsDeleted == false):N0}";
    }

    /// <summary>Google gives apps no link to an original, so this searches for its name; the date helps when that finds nothing.</summary>
    [RelayCommand]
    private void FindOriginal(OriginalRow row) => _services.Open("https://photos.google.com/search/" + Uri.EscapeDataString(row.Name));

    [RelayCommand]
    private void OpenCopy(OriginalRow row)
    {
        if (Uri.TryCreate(row.Photo.CopyLink, UriKind.Absolute, out Uri? link) && link.Scheme == Uri.UriSchemeHttps)
        {
            _services.Open(link.AbsoluteUri);
        }
    }

    [RelayCommand]
    private void OpenBin() => _services.Open("https://photos.google.com/trash");

    [RelayCommand]
    private void OpenHistory()
    {
        Finished.Clear();
        foreach (FinishedPhoto photo in _services.History.Photos.OrderByDescending(p => p.FinishedUtc))
        {
            Finished.Add(new OriginalRow(photo, null, _ => { }));
        }

        long before = Finished.Sum(f => f.Photo.Before), after = Finished.Sum(f => f.Photo.After);
        HistoryText = Finished.Count == 0 ? "Nothing yet. Photos appear here once Google Photos has confirmed their copy."
            : $"{Text.Photos(Finished.Count)}: {Text.Bytes(before)} → {Text.Bytes(after)}";
        IsHistoryOpen = true;
    }

    [RelayCommand]
    private void CloseHistory() => IsHistoryOpen = false;

    /// <summary>Hides what has been deleted, and starts over.</summary>
    [RelayCommand]
    private void Finish()
    {
        ShowOriginals();
        OpenHistory();
    }

    // ---- Settings

    [ObservableProperty] private bool _isSettingsOpen;
    [ObservableProperty] private string _keyError = "";

    public string KeyText => _services.Login == null ? "No login key yet" : "Login key added";
    public string EngineText => PowerToys.Find() is string path ? $"PowerToys found: {path}" : "PowerToys Image Resizer was not found. Blaze uses its own compressor.";

    [RelayCommand]
    private void OpenSettings()
    {
        KeyError = "";
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private void OpenGoogleCloud() => _services.Open("https://console.cloud.google.com/apis/credentials");

    internal void UseKey(string path)
    {
        if (IsRunning)
        {
            return;
        }

        try
        {
            _services.UseKey(path);
            KeyError = "";
            ShowAccount(false, GoogleAccount.Unknown);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            KeyError = e is JsonException ? "This is not the JSON file from Google Cloud." : e.Message;
        }

        OnPropertyChanged(nameof(KeyText));
    }
}
