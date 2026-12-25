using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Blaze.Google;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageMagick;

namespace Blaze.App;

/// <summary>The four steps, and what they share.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int TOP = 10;
    private const int MORE = 50;
    private const uint COMPARE_SIZE = 900;
    private readonly AppServices _services;
    private string? _temp;
    private readonly List<PhotoTile> _photos = new();
    private GoogleAccount _account = GoogleAccount.Unknown;
    private CancellationTokenSource? _signIn;
    private CancellationTokenSource? _scan;
    private ChosenPhotos? _chosen;
    private IReadOnlyList<string> _paths = Array.Empty<string>();
    private SavedRun? _saved;
    private bool _isClosing;
    private bool _isOffline;
    private bool _toldHidden;

    /// <summary>Title and text for someone who may not be looking at the window.</summary>
    internal event Action<string, string>? Notify;

    public MainViewModel() : this(AppServices.Default())
    {
    }

    internal MainViewModel(AppServices services)
    {
        _services = services;
        _hasFolder = services.Settings.Folder is string folder && Directory.Exists(folder);
        _folderText = _hasFolder ? services.Settings.Folder! : services.DefaultFolder;
        Qualities = new QualityOption[]
        {
            new(QualityPreset.Optimal, "Optimal Savings (Recommended)", "up to 12 MP, good quality"),
            new(QualityPreset.Maximum, "Maximum Savings", "up to 8 MP, high compression"),
            new(QualityPreset.Balanced, "Balanced", "up to 16 MP, light compression"),
        };
        _quality = Qualities.FirstOrDefault(q => q.Preset.Name == services.Settings.Quality) ?? Qualities[0];
        _quality.IsSelected = true;
        _batchSize = BatchSizes.Contains(services.Settings.BatchSize) ? services.Settings.BatchSize : BatchSizes[0];
        _guide = Guides[0];
        _guide.IsSelected = true;
        ShowStep();
        ShowOriginals();
    }

    public void Dispose()
    {
        _isClosing = true;
        _signIn?.Cancel();
        _scan?.Cancel();
        _stop?.Cancel();
        if (_chosen != null && _saved == null) // an unfinished run needs it next time
        {
            Task.Run(_chosen.CloseAsync).Wait(TimeSpan.FromSeconds(2));
        }

        DeleteWork();
    }

    /// <summary>Continues with the account of last time.</summary>
    internal async Task StartAsync()
    {
        if (_services.Login?.IsSignedIn == true)
        {
            await ConnectAsync(signIn: false);
            // Right after a restart the internet is often not there yet.
            while (_services.LoadRun() != null && IsSignedIn == false && _services.Login.IsSignedIn && _isClosing == false)
            {
                (Error, ScanTitle) = ("", "Waiting for the internet to continue with your photos...");
                await Task.Delay(_services.Waits?.Internet ?? TimeSpan.FromSeconds(15));
                await ConnectAsync(signIn: false);
            }
        }

        await ResumeAsync();
    }

    /// <summary>Goes on with a run that the end of the app, or of the connection to Google, interrupted.</summary>
    private async Task ResumeAsync()
    {
        if (_services.LoadRun() is not SavedRun run || IsRunning || IsScanning || HasFolder == false || (run.Uploads && IsSignedIn == false))
        {
            return;
        }

        ChosenPhotos? chosen = null;
        bool loaded;
        do
        {
            loaded = await LoadAsync("Continuing where you left off...", async (progress, token) =>
            {
                if (run.Session == null)
                {
                    return await Task.Run(() => PhotoSource.Open(run.Paths, WorkFolder, progress, token), token);
                }

                chosen = await _services.Picker().ReopenAsync(run.Session, Path.Combine(WorkFolder, Guid.NewGuid().ToString("N")), progress, token);
                return chosen.Files;
            });
            if (loaded == false && _isOffline)
            {
                await Task.Delay(_services.Waits?.Internet ?? TimeSpan.FromSeconds(15));
            }
        }
        while (loaded == false && _isOffline && _isClosing == false);

        if (loaded == false)
        {
            if (IsSignedIn || run.Uploads == false)
            {
                EndSavedRun(); // the photos can't be reached any more; the message says why
            }

            return;
        }

        (_chosen, _paths) = (chosen, run.Paths);
        if (Qualities.FirstOrDefault(q => q.Preset.Name == run.Quality) is QualityOption quality)
        {
            ChooseQuality(quality);
        }

        List<PhotoFile> files = _photos.Where(p => p.CanShrink && run.Pending.Contains(p.File.Key)).Select(p => p.File).ToList();
        if (files.Count == 0)
        {
            EndSavedRun();
            return;
        }

        await RunAsync(files, run.AlbumId);
    }

    private void EndSavedRun()
    {
        _saved = null;
        _services.SaveRun(null);
        Desktop.OpenAfterRestart(false);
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
        if (value == 4 && IsRunning)
        {
            ShowOriginals();
        }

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
        bool open = IsRunning ? step.Number is 3 or 4 : step.Number switch { 1 => true, 2 => _photos.Count > 0, 3 => HasRun, _ => true };
        if (open)
        {
            Step = step.Number;
        }
    }

    [RelayCommand]
    private void ClearError() => Error = "";

    // ---- 01 Welcome: the folder on this computer

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanChoose), nameof(CanConnect))] private bool _hasFolder;
    [ObservableProperty] private string _folderText;

    private string WorkFolder => _temp ??= _services.NewWorkFolder();

    private void DeleteWork()
    {
        try
        {
            if (_temp != null)
            {
                Directory.Delete(_temp, true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A photo is still being read; the next start clears it.
        }

        _temp = null;
    }

    [RelayCommand]
    private void AcceptFolder() => UseFolder(FolderText);

    [RelayCommand]
    private void OpenFolder() => _services.Open(FolderText);

    internal void UseFolder(string folder)
    {
        if (IsRunning || IsScanning)
        {
            Error = "The folder can't be changed while photos are being worked on.";
            return;
        }

        try
        {
            _services.UseFolder(folder);
            // Photos from a .zip were unpacked into the old folder.
            if (_temp != null)
            {
                _photos.Clear();
                (CanContinue, CanRetry, ScanPercent, ScanTitle, ScanDetail) = (false, false, 0, "No photos yet", "");
                ShowPhotos();
                ShowTotals();
                DeleteWork();
            }

            (FolderText, HasFolder, Error) = (_services.Settings.Folder!, true, "");
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Error = e is InvalidDataException ? e.Message : $"This folder can't be used: {e.Message}";
        }
    }

    // ---- 01 Welcome: the account

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanChoose), nameof(CanConnect))] private bool _isSignedIn;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SignInText))] private bool _isSigningIn;
    [ObservableProperty] private string _email = "Not connected";
    [ObservableProperty] private string _storageText = "";
    [ObservableProperty] private string _storageNote = "";
    [ObservableProperty] private double _storagePercent;
    [ObservableProperty] private bool _hasStorage;

    public bool CanConnect => HasFolder && IsSignedIn == false;
    public bool CanChoose => HasFolder && IsSignedIn && IsScanning == false;
    public string SignInText => IsSigningIn ? "Waiting for your browser..." : "Connect Google Photos";

    [RelayCommand]
    private async Task SignInAsync()
    {
        if (_services.Login == null)
        {
            Error = $"This copy of {AppName.NAME} has no Google login key built in yet, so it can't connect to Google Photos. You can still use photos from this PC.";
            return;
        }

        await ConnectAsync(signIn: true);
        Returned?.Invoke();
        await ResumeAsync();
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
            Error = "Google can't be reached. Check your internet connection and connect again.";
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
        Email = signedIn ? account.Email ?? "Google account" : "Not connected";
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

    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CanChoose))] private bool _isScanning;
    /// <summary>Google's page is open in the browser.</summary>
    [ObservableProperty] private bool _isChoosing;
    /// <summary>The chosen photos came through Google, which removes the location.</summary>
    [ObservableProperty] private bool _locationRemoved;
    [ObservableProperty] private double _scanPercent;
    [ObservableProperty] private string _scanTitle = "No photos yet";
    [ObservableProperty] private string _scanDetail = "";
    [ObservableProperty] private bool _canContinue;

    /// <summary>Asks for the window to come back to the front, after the person has been in their browser.</summary>
    internal event Action? Returned;

    internal async Task AddPhotosAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0 && await LoadAsync("Opening your photos...", (progress, token) => Task.Run(() => PhotoSource.Open(paths, WorkFolder, progress, token), token)))
        {
            ChosenPhotos? old = _chosen;
            (_paths, _chosen) = (paths, null);
            if (old != null)
            {
                await old.CloseAsync();
            }
        }
    }

    /// <summary>Puts text on the clipboard; the window sets it.</summary>
    internal Func<string, Task>? CopyText;

    public GuideOption[] Guides { get; } =
    {
        new("As much as possible", $"Up to {PhotosPicker.MAX_PHOTOS:N0} photos at a time, newest first"),
        new("One album", "Find an album by its name", "Album name, for example: Summer in Italy"),
        new("A year or a place", "Such as old photos you rarely open", "For example: 2019, or Paris"),
    };

    [ObservableProperty] private GuideOption _guide;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _guideSteps = "";

    [RelayCommand]
    private void ChooseGuide(GuideOption option)
    {
        Guide = option;
        SearchText = "";
        foreach (GuideOption g in Guides)
        {
            g.IsSelected = g == option;
        }
    }

    /// <summary>Opens Google's page to choose photos, and goes on to the dashboard with them.</summary>
    [RelayCommand]
    private async Task ChooseFromGoogleAsync()
    {
        if (IsSignedIn == false || IsScanning || IsRunning)
        {
            return;
        }

        string search = Guide.HasSearch ? SearchText.Trim() : "";
        List<string> steps = new() { "Click every photo you want to shrink.", "Press Done. This window then comes back by itself." };
        if (search != "" && CopyText != null)
        {
            await CopyText(search);
            steps.Insert(0, $"Click the search box, press Ctrl + V to paste \u201c{search}\u201d, then press Enter.");
        }
        else if (Guide.HasSearch)
        {
            steps.Insert(0, "Use the search box to find what you want.");
        }

        GuideSteps = string.Join("\n", steps.Select((step, i) => $"{i + 1}.  {step}"));
        ChosenPhotos? chosen = null;
        IsChoosing = true;
        bool loaded = await LoadAsync("Waiting for you to choose photos in your browser...", async (progress, token) =>
        {
            chosen = await _services.Picker().PickAsync(Path.Combine(WorkFolder, Guid.NewGuid().ToString("N")), () =>
            {
                (IsChoosing, ScanTitle) = (false, "Reading the sizes of your photos...");
                Returned?.Invoke();
            }, progress, token);
            return chosen.Files.Count > 0 ? chosen.Files : throw new InvalidDataException("You didn't choose any photos.");
        });
        IsChoosing = false;
        ChosenPhotos? old = loaded ? _chosen : chosen;
        if (loaded)
        {
            (_chosen, _paths) = (chosen, Array.Empty<string>());
            CanRetry = false; // the photos of the last run can't be downloaded any more
            Step = 2;
        }

        if (old != null)
        {
            await old.CloseAsync();
        }
    }

    [RelayCommand]
    private void CancelChoosing() => _scan?.Cancel();

    /// <summary>Replaces the photos. False when that failed; the earlier ones then stay.</summary>
    private async Task<bool> LoadAsync(string title, Func<IProgress<ScanProgress>, CancellationToken, Task<IReadOnlyList<PhotoFile>>> load)
    {
        if (IsScanning || IsRunning || HasFolder == false)
        {
            return false;
        }

        _isOffline = false;
        using CancellationTokenSource cancel = _scan = new();
        (IsScanning, CanContinue, Error, ScanPercent, ScanTitle, ScanDetail) = (true, false, "", 0, title, "");
        Progress<ScanProgress> progress = new(p =>
        {
            if (IsScanning)
            {
                ScanPercent = p.Fraction * 100;
                ScanDetail = $"{Text.Photos(p.Found)}  •  {ScanPercent:0}%";
            }
        });
        try
        {
            IReadOnlyList<PhotoFile> files = await load(progress, cancel.Token);
            HashSet<string> finished = _services.History.Keys;
            _photos.Clear();
            _photos.AddRange(files.Select(f => new PhotoTile(finished.Contains(f.Key) ? f with { NotYet = "Already shrunk: see step 04" } : f, ShowTotals)));
            int ready = _photos.Count(p => p.CanShrink);
            (ScanPercent, ScanTitle) = (100, $"{Text.Photos(ready)} ready");
            ScanDetail = _photos.Count > ready ? $"Can't be shrunk yet: {_photos.Count - ready:N0}" : Text.Bytes(files.Sum(f => f.Size));
            LocationRemoved = files.Any(f => f.LocationRemoved);
            CanContinue = true;
            _shownCount = TOP;
            ShowPhotos();
            ShowTotals();
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException
            or GoogleLoginException or PhotosApiException or ChoiceEndedException or HttpRequestException)
        {
            _isOffline = e is HttpRequestException or PhotosApiException { IsBusy: true };
            if (e is GoogleLoginException)
            {
                ShowAccount(false, GoogleAccount.Unknown);
            }

            Error = e switch
            {
                OperationCanceledException => cancel.IsCancellationRequested ? "" : "Google took too long to answer. Try again.",
                HttpRequestException => "Google can't be reached. Check your internet connection and try again.",
                _ => e.Message,
            };
            CanContinue = _photos.Count > 0;
            (ScanPercent, ScanTitle, ScanDetail) = (0, CanContinue ? "Your earlier photos are still here" : "No photos yet", "");
            return false;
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
    private bool _isSelecting;
    [ObservableProperty] private int _batchSize;
    /// <summary>0 = photos, 1 = videos, 2 = both.</summary>
    [ObservableProperty] private int _filter;
    private int _shownCount = TOP;
    [ObservableProperty] private string _listTitle = "";
    [ObservableProperty] private string _showMoreText = "";
    [ObservableProperty] private bool _canShowMore;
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

    partial void OnFilterChanged(int value)
    {
        _shownCount = TOP;
        ShowPhotos();
    }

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
    private void ShowMore()
    {
        _shownCount += MORE;
        ShowPhotos();
    }

    [RelayCommand]
    private void SelectAll() => Select(true);

    [RelayCommand]
    private void SelectNone() => Select(false);

    private void Select(bool selected)
    {
        _isSelecting = true;
        foreach (PhotoTile tile in _photos.Where(p => p.CanShrink))
        {
            tile.IsSelected = selected;
        }

        _isSelecting = false;
        ShowTotals();
    }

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
        foreach (PhotoTile tile in matching.Take(_shownCount))
        {
            Shown.Add(tile);
            _ = tile.LoadThumbnailAsync();
        }

        string what = Filter switch { 0 => "PHOTOS", 1 => "VIDEOS", _ => "FILES" };
        ListTitle = matching.Count == 0 ? $"NO {what} IN THIS BATCH" : _shownCount > TOP || matching.Count <= TOP ? $"YOUR {what}, LARGEST FIRST" : $"TOP {TOP} LARGEST {what}";
        CanShowMore = matching.Count > _shownCount;
        ShowMoreText = $"Show {Math.Min(MORE, matching.Count - _shownCount)} more of {matching.Count:N0}";
    }

    private List<PhotoTile> Selected => _photos.Where(p => p.IsSelected && p.CanShrink).ToList();

    private void ShowTotals()
    {
        if (_isSelecting)
        {
            return;
        }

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
        List<PhotoTile> videos = _photos.Where(p => p.File.Kind == MediaKind.Video).ToList();
        VideosText = $"Videos: {(videos.Any(v => v.File.Size == 0) ? $"{videos.Count:N0} chosen" : Text.Bytes(videos.Sum(v => v.File.Size)))}";
        VideosNote = " (Videos coming soon)";
        CountText = selected.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        Destination = IsSignedIn ? $"New '{AppName.ALBUM}' album in Google Photos" : "Folder on this PC";
        StartNote = IsSignedIn && _account.Limit - _account.Used is long free && free < after
            ? $"Google has {Text.Bytes(Math.Max(0, free))} free and the copies need ~{Text.Bytes(after)}. When it is full, {AppName.NAME} asks you to delete finished originals, then goes on by itself."
            : IsSignedIn ? "Safe & verified: Originals are untouched until you review and delete them in Step 04."
            : "Google Photos isn't connected, so the smaller copies stay on this PC and nothing is uploaded.";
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
        string copy = Path.Combine(WorkFolder, "compare.jpg");
        try
        {
            PhotoFile file = tile.File.Fetch == null ? tile.File : await tile.File.Fetch(CancellationToken.None);
            if (file.NotYet != null)
            {
                Error = $"{tile.Name}: {file.NotYet}";
                return;
            }

            ShrinkResult result = await Task.Run(() => PhotoShrinker.Shrink(file.Path, copy, preset));
            if (result.Status != ShrinkStatus.Shrunk)
            {
                Error = $"{tile.Name}: {result.Note}";
                return;
            }

            (byte[] before, byte[] after) = await Task.Run(() => ScreenPicture.SamePart(file.Path, copy, COMPARE_SIZE));
            if (file.Fetch != null)
            {
                File.Delete(file.Path);
            }

            Comparison = new ComparisonView(tile.Name, $"Original, {Text.Bytes(result.Before)}",
                $"{preset.Name}, {Text.Bytes(result.After)} (-{Text.Percent(result.Before, result.After)}), made by {result.Note}", Text.Picture(before)!, Text.Picture(after)!);
        }
        catch (Exception e) when (e is MagickException or IOException or HttpRequestException or OperationCanceledException or PhotosApiException or ChoiceEndedException or GoogleLoginException)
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
    private Task Retry() => RunAsync(_tiles.Keys.Where(i => i.State is PhotoState.Failed or PhotoState.Stopped).Select(i => i.File).ToList(), _uploader?.AlbumId);

    [RelayCommand]
    private void Pause()
    {
        if (_runner != null && IsRunning)
        {
            _runner.IsPaused = IsPaused = !IsPaused;
            ShowRunTitle();
        }
    }

    [RelayCommand]
    private void Stop() => _stop?.Cancel();

    [RelayCommand]
    private void Review() => Step = 4;

    [RelayCommand]
    private void OpenCopies() => _services.Open(_copies);

    private async Task RunAsync(IReadOnlyList<PhotoFile> files, string? albumId = null)
    {
        if (files.Count == 0 || IsRunning)
        {
            return;
        }

        IsRunning = true;
        using CancellationTokenSource stop = _stop = new();
        await RefreshAccountAsync();
        _uploads = IsSignedIn;
        // Copies to upload are deleted after it, so they belong to the work; the others are the result.
        _copies = _uploads ? Path.Combine(WorkFolder, "copies")
            : Path.Combine(_services.CopiesFolder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture));
        _uploader = _uploads ? _services.Uploader(_account, albumId) : null;
        _saved = new SavedRun { Session = _chosen?.Session, Paths = _paths.ToList(), Uploads = _uploads, AlbumId = albumId, Quality = _quality.Preset.Name, Pending = files.Select(f => f.Key).ToHashSet() };
        _services.SaveRun(_saved);
        Desktop.OpenAfterRestart(true);
        Desktop.StayAwake(true);
        BatchRunner runner = _runner = new BatchRunner(files, BatchSize, _quality.Preset, _copies, _services.History, _uploader, _services.Waits);
        runner.Waiting += reason => Dispatcher.UIThread.Post(() => ShowWaiting(runner, reason));
        _tiles = runner.Batches.SelectMany(b => b).ToDictionary(i => i, i => new RunTile(i));
        runner.Changed += item => Dispatcher.UIThread.Post(() => ShowItem(runner, item));
        runner.BatchStarted += index => Dispatcher.UIThread.Post(() => ShowBatch(runner, index));

        (IsRunning, IsPaused, HasRun, CanRetry, CanReview, CanOpenCopies, RunTitle) = (true, false, true, false, false, false, "SHRINKING YOUR PHOTOS...");
        SavedLabel = _uploads ? "READY TO RECLAIM" : "SMALLER ON THIS PC";
        RunFooter = _uploads ? $"You can close this window: {AppName.NAME} goes on by itself, also after a restart. It only pauses while this computer sleeps or is off, for example with the lid closed." : $"Google Photos isn't connected: the copies are saved in {_copies}";
        Step = 3;
        ShowBatch(runner, 0);
        ShowRun();
        _clock.Restart();
        string title = "FINISHED", problem = "";
        bool ended = true;
        try
        {
            await Task.Run(() => runner.RunAsync(stop.Token));
        }
        catch (OperationCanceledException)
        {
            title = "STOPPED";
        }
        catch (Exception e) when (e is StorageFullException or ChoiceEndedException or GoogleLoginException or PhotosApiException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            (title, problem) = ("STOPPED", e is GoogleLoginException ? "The connection to Google Photos has expired. Connect again in step 01, and the rest continues by itself." : e.Message);
            ended = e is ChoiceEndedException;
        }

        if (_isClosing)
        {
            return; // goes on next time
        }

        // Changes reported by the last photos are still on their way here.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (ended)
        {
            EndSavedRun();
        }

        Desktop.StayAwake(false);
        _wait = WaitReason.None;
        IsStorageFull = false;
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

        if (Directory.Exists(_copies) && Directory.EnumerateFileSystemEntries(_copies).Any() == false)
        {
            Directory.Delete(_copies);
        }

        CanRetry &= _uploads == false || IsSignedIn;
        ShowRun();
        ShowOriginals();
        ShowTotals();
        int shrunk = _tiles.Keys.Count(i => i.State is PhotoState.Confirmed or PhotoState.SavedOnPc);
        if (problem != "")
        {
            Notify?.Invoke($"{AppName.NAME} needs you", problem);
        }
        else if (title == "FINISHED")
        {
            Notify?.Invoke("Your photos are done", $"{Text.Photos(shrunk)} shrunk." + (_uploads && shrunk > 0 ? $" Delete the originals to free {SavedText}." : ""));
        }
    }

    /// <summary>The window was closed during a run.</summary>
    internal void OnHidden()
    {
        if (_toldHidden == false)
        {
            _toldHidden = true;
            Notify?.Invoke($"{AppName.NAME} goes on in the background", "You find it next to the clock. It tells you when your photos are done.");
        }
    }

    private WaitReason _wait;
    private AlbumUploader? _uploader;
    [ObservableProperty] private bool _isStorageFull;

    private void ShowWaiting(BatchRunner runner, WaitReason reason)
    {
        if (runner != _runner || IsRunning == false)
        {
            return;
        }

        _wait = reason;
        IsStorageFull = reason == WaitReason.Storage;
        ShowRunTitle();
        ShowRun();
        if (IsStorageFull)
        {
            Notify?.Invoke("Your Google storage is full", $"Delete the finished originals in step 04 and empty the bin. {AppName.NAME} then continues by itself.");
        }
    }

    private void ShowRunTitle()
    {
        Desktop.StayAwake(IsPaused == false && _wait is (WaitReason.None or WaitReason.Internet));
        RunTitle = IsPaused ? "PAUSED" : _wait switch
        {
            WaitReason.Internet => "WAITING FOR THE INTERNET...",
            WaitReason.GoogleLimit => "WAITING FOR GOOGLE...",
            WaitReason.Storage => "GOOGLE STORAGE IS FULL",
            _ => "SHRINKING YOUR PHOTOS...",
        };
    }

    /// <summary>The person may have deleted originals since the last time.</summary>
    private async Task RefreshAccountAsync()
    {
        if (IsSignedIn == false)
        {
            return;
        }

        try
        {
            GoogleAccount account = await _services.AccountAsync(await _services.Login!.AccessTokenAsync(CancellationToken.None), CancellationToken.None);
            if (account != GoogleAccount.Unknown)
            {
                ShowAccount(true, account);
            }
        }
        catch (Exception e) when (e is GoogleLoginException or HttpRequestException or OperationCanceledException)
        {
            // The run itself finds out and says so.
        }
    }

    private void ShowBatch(BatchRunner runner, int index)
    {
        if (runner != _runner)
        {
            return;
        }

        foreach (RunTile tile in Batch)
        {
            tile.Thumbnail = null;
        }

        Batch.Clear();
        foreach (RunItem item in runner.Batches[index])
        {
            Batch.Add(_tiles[item]);
            _ = _tiles[item].ShowPictureAsync();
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
            // What failed is tried again after a restart.
            if (_saved != null && item.State is not (PhotoState.Failed or PhotoState.Stopped) && _saved.Pending.Remove(item.File.Key))
            {
                _saved.AlbumId = _uploader?.AlbumId;
                _services.SaveRun(_saved);
            }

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
        TimeText = IsRunning && _wait != WaitReason.None
            ? _wait switch
            {
                WaitReason.Internet => "Continues by itself when the connection is back",
                WaitReason.GoogleLimit => "Google's limit for now is reached. Continues by itself, at the latest tomorrow.",
                _ => "Delete finished originals and empty the bin. The rest then continues by itself.",
            }
            : IsRunning
            ? worked == 0 ? "Estimating the time..." : "Estimated time remaining: " + Text.Duration(_clock.Elapsed * (left / worked))
            : $"{shrunk.Count:N0} shrunk" + (alone > 0 ? $", {alone:N0} left alone" : "") + (failed > 0 ? $", {failed:N0} failed" : "");
    }

    // ---- 04 Reclaim storage

    public ObservableCollection<OriginalRow> Originals { get; } = new();
    public ObservableCollection<OriginalRow> Finished { get; } = new();
    [ObservableProperty] private bool _hasOriginals;
    [ObservableProperty] private bool _originalsHaveLocation;
    [ObservableProperty] private string _reclaimText = "0 MB";
    [ObservableProperty] private string _reclaimDetail = "";
    [ObservableProperty] private double _reclaimPercent;
    [ObservableProperty] private string _reclaimCount = "";
    [ObservableProperty] private bool _isHistoryOpen;
    [ObservableProperty] private string _historyText = "";

    private void ShowOriginals()
    {
        Originals.Clear();
        foreach (FinishedPhoto photo in _services.History.Photos.Where(p => p.OriginalDeleted == false).OrderByDescending(p => p.Before))
        {
            Originals.Add(new OriginalRow(photo, () => Text.Picture(_services.LoadThumbnail(photo.Hash)), OnOriginalTicked));
        }

        HasOriginals = Originals.Count > 0;
        OriginalsHaveLocation = Originals.Any(o => o.LocationRemoved);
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
            Finished.Add(new OriginalRow(photo, () => null, _ => { }));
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

    public string EngineText => PowerToys.Find() is string path ? $"PowerToys found: {path}" : $"PowerToys Image Resizer was not found. {AppName.NAME} uses its own compressor.";

    [RelayCommand]
    private void OpenSettings() => IsSettingsOpen = true;

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;
}
