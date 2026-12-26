using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Blaze.Google;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ImageMagick;
using Microsoft.Data.Sqlite;

namespace Blaze.App;

/// <summary>The four steps, and what they share.</summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private const int TOP = 10;
    private const string SOURCE_GONE = "The photos can no longer be reached";
    private const string ALREADY_DONE = "Already shrunk: see step 04";
    private static readonly TimeSpan LAST_HOUR = TimeSpan.FromHours(1);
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
    private SavedRun? _run;
    private Exception? _loadProblem;
    private bool _isClosing;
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
        if (_chosen != null && _run == null) // an unfinished run needs it next time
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
            while (_services.History.OpenRun() != null && IsSignedIn == false && _services.Login.IsSignedIn && _isClosing == false)
            {
                (Error, ScanTitle) = ("", "Waiting for the internet to continue with your photos...");
                await Task.Delay(_services.RunOptions.Waits.Internet);
                await ConnectAsync(signIn: false);
            }
        }

        _ = Task.Run(() => _services.BackUp(now: false));
        await ResumeAsync();
        Error = Error == "" ? _services.History.Problem ?? "" : Error;
    }

    /// <summary>Goes on with a run that the end of the app, a crash or an expired connection interrupted.</summary>
    private async Task ResumeAsync()
    {
        if (_services.History.OpenRun() is not SavedRun run || IsRunning || IsScanning || HasFolder == false || (run.Uploads && IsSignedIn == false))
        {
            return;
        }

        if (run.Uploads && run.Account != null && _account.Email != null && run.Account != _account.Email)
        {
            Error = $"Your unfinished photos belong to {run.Account}. Connect that account to continue with them, or choose new photos.";
            return;
        }

        _run = run;
        ChosenPhotos? chosen = null;
        while (await LoadAsync("Continuing where you left off...", async (progress, token) =>
            {
                if (run.Session == null)
                {
                    return await Task.Run(() => PhotoSource.Open(run.Paths.Where(Path.Exists), progress, token), token);
                }

                chosen = await _services.Picker().ReopenAsync(run.Session, run.SessionEndsUtc, progress, token);
                return chosen.Files;
            }) == false)
        {
            if (_isClosing || _loadProblem is GoogleLoginException)
            {
                return;
            }

            if (_loadProblem is HttpRequestException or PhotosApiException { IsBusy: true })
            {
                await Task.Delay(_services.RunOptions.Waits.Internet);
                continue;
            }

            if (_loadProblem is OperationCanceledException)
            {
                EndRun("Stopped");
                return;
            }

            // Google closed the choice, or the files are gone. What was already on this PC can still be finished.
            chosen = null;
            await LoadAsync("Continuing where you left off...", (_, _) => Task.FromResult(FilesOf(run)));
            break;
        }

        (_chosen, _paths) = (chosen, run.Paths);
        if (Qualities.FirstOrDefault(q => q.Preset.Name == run.Quality) is QualityOption quality)
        {
            ChooseQuality(quality);
        }

        HashSet<string> pending = _services.History.Pending(run.Id).Select(p => p.Key).ToHashSet();
        List<PhotoFile> files = _photos.Where(p => p.CanShrink && pending.Contains(p.File.Key)).Select(p => p.File).ToList();
        (int total, int done) = _services.History.Progress(run.Id);
        if (files.Count == 0)
        {
            EndRun(pending.Count == 0 ? "Finished" : SOURCE_GONE);
            ForgetPhotos();
            return;
        }

        string left = files.Count == 1 ? "the last photo" : $"the other {Text.Photos(files.Count)}";
        Resumed = $"Your last run was interrupted. {done:N0} of {Text.Photos(total)} {(done == 1 ? "is" : "are")} done, and no finished work was lost. Continuing with {left}.";
        await RunAsync(files, run);
    }

    /// <summary>The unfinished photos of a run whose source is gone. Only those with a file on this PC can still be done.</summary>
    private IReadOnlyList<PhotoFile> FilesOf(SavedRun run) => _services.History.Pending(run.Id).Where(p => File.Exists(p.CopyFile ?? p.OriginalFile)).Select(p => new PhotoFile(p.Name, "", p.Before, MediaKind.Photo)
    {
        Hash = p.Hash, Source = p.Source, Taken = p.Taken, LocationRemoved = p.LocationRemoved, Thumbnail = _services.History.Thumbnail(p.Id),
        Fetch = (_, _) => throw new ChoiceEndedException(),
    }).ToList();

    /// <summary>What to do about photos that Google no longer gives; "" when none are left.</summary>
    private string LeftText(SavedRun run)
    {
        (int count, DateTime? from, DateTime? to) = _services.History.Left(run.Id);
        string Day(DateTime day) => day.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);
        string taken = from == null || to == null ? "" : from.Value.Date == to.Value.Date ? $", taken on {Day(from.Value)}" : $", taken between {Day(from.Value)} and {Day(to.Value)}";
        return count == 0 ? ""
            : run.Session == null ? $"{Text.Photos(count)} can't be found on this computer any more. Add {(count == 1 ? "it" : "them")} again to continue. Finished photos are skipped."
            : $"Google closed access to the photos you chose. {Text.Photos(count)} {(count == 1 ? "is" : "are")} left{taken}. Choose them again to continue. Finished photos are skipped.";
    }

    /// <summary>They can't be opened any more, so the dashboard must not offer them.</summary>
    private void ForgetPhotos()
    {
        _photos.Clear();
        (CanContinue, ScanPercent, ScanTitle, ScanDetail) = (false, 0, "No photos yet", "");
        ShowPhotos();
        ShowTotals();
    }

    private void EndRun(string result)
    {
        if (_run is not SavedRun run)
        {
            return;
        }

        _run = null;
        _services.History.EndRun(run.Id, result);
        AppServices.Delete(run.WorkFolder);
        Desktop.OpenAfterRestart(false);
        if (result == SOURCE_GONE)
        {
            Error = LeftText(run);
        }

        Task.Run(() => _services.BackUp(now: true));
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

    private string WorkFolder => _temp ??= _services.NewWorkFolder("view");

    private void DeleteWork()
    {
        AppServices.Delete(_temp);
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
            // Work goes to the new folder from now on.
            if (_temp != null)
            {
                CanRetry = false;
                ForgetPhotos();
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
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SignInText), nameof(IsOnGooglePage))] private bool _isSigningIn;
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
        if (signIn)
        {
            ShowSteps("Connect your Google Photos", "Choose your Google account.", "If Google says it hasn't verified this app, press Continue.",
                "Tick every box, then press Continue. This window then goes on by itself.");
        }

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
            if (signIn)
            {
                GooglePage.Close();
            }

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
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsOnGooglePage))] private bool _isChoosing;
    public bool IsOnGooglePage => IsChoosing || IsSigningIn;
    internal GooglePage GooglePage => _services.GooglePage;
    /// <summary>Some photos arrived without a location.</summary>
    [ObservableProperty] private bool _locationRemoved;
    [ObservableProperty] private string _locationText = "";
    [ObservableProperty] private double _scanPercent;
    [ObservableProperty] private string _scanTitle = "No photos yet";
    [ObservableProperty] private string _scanDetail = "";
    [ObservableProperty] private bool _canContinue;

    /// <summary>Asks for the window to come back to the front, after the person has been in their browser.</summary>
    internal event Action? Returned;

    internal async Task AddPhotosAsync(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0 && await LoadAsync("Opening your photos...", (progress, token) => Task.Run(() => PhotoSource.Open(paths, progress, token), token)))
        {
            await UsePathsAsync(paths);
        }
    }

    private async Task UsePathsAsync(IReadOnlyList<string> paths)
    {
        ChosenPhotos? old = _chosen;
        (_paths, _chosen) = (paths, null);
        if (old != null)
        {
            await old.CloseAsync();
        }
    }

    // ---- A whole album, which the person downloads on the Google Photos website

    [ObservableProperty] private bool _isWaitingForAlbum;
    [ObservableProperty] private string _albumStatus = "";
    [ObservableProperty] private string _albumSpace = "";
    private TaskCompletionSource<IReadOnlyList<string>>? _albumElsewhere;

    /// <summary>The person saved the album outside the downloads folder.</summary>
    internal void UseAlbum(IReadOnlyList<string> paths)
    {
        if (paths.Count > 0)
        {
            _albumElsewhere?.TrySetResult(paths);
        }
    }

    /// <summary>
    /// Opens the person's albums on the Google Photos website and waits for the download of one. Everything on that page
    /// is done by the person: Google has no way for apps to see or download albums.
    /// </summary>
    private async Task ChooseAlbumAsync()
    {
        AlbumDownload download = new(_services.DownloadsFolder, _services.DownloadsPause);
        TaskCompletionSource<IReadOnlyList<string>> elsewhere = _albumElsewhere = new();
        ShowSteps("Download your album", "Click the album you want to shrink.", "Click the three dots at the top right, then \u201cDownload all\u201d.",
            $"Leave Google's page open. {AppName.NAME} notices when the album has arrived and goes on by itself.");
        ShowAlbumProgress(0);
        (HasCopied, IsWaitingForAlbum, IsChoosing) = (false, true, true);
        IReadOnlyList<string> paths = Array.Empty<string>();
        bool loaded = await LoadAsync("Waiting for your album...", async (progress, token) =>
        {
            GooglePage.Open("https://photos.google.com/albums" + (_account.Email == null ? "" : "?authuser=" + Uri.EscapeDataString(_account.Email)));
            using CancellationTokenSource stop = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task<IReadOnlyList<string>> arrived = download.WaitAsync(new Progress<DownloadProgress>(p => ShowAlbumProgress(p.Bytes)), stop.Token);
            try
            {
                paths = await await Task.WhenAny(arrived, elsewhere.Task);
            }
            finally
            {
                stop.Cancel();
            }

            GooglePage.Close();
            (IsWaitingForAlbum, IsChoosing, ScanTitle) = (false, false, "Opening your album...");
            Returned?.Invoke();
            return await Task.Run(() => PhotoSource.Open(paths, progress, token), token);
        });
        GooglePage.Close();
        (IsWaitingForAlbum, IsChoosing, _albumElsewhere) = (false, false, null);
        if (loaded == false)
        {
            return;
        }

        await UsePathsAsync(paths);
        CanRetry = false;
        Step = 2;
        int dateless = _photos.Count(p => p.File.NotYet == PhotoSource.DATE_LOST);
        if (dateless > 0)
        {
            Error = $"{Text.Photos(dateless)} arrived without the date, so {AppName.NAME} leaves {(dateless == 1 ? "it" : "them")} alone: the copy would lose it too. Choosing {(dateless == 1 ? "it" : "them")} with \u201c{Guides[1].Title}\u201d in step 01 usually keeps the date.";
        }
    }

    private void ShowAlbumProgress(long bytes)
    {
        AlbumStatus = bytes > 0 ? $"Downloading: {Text.Bytes(bytes)} so far" : "Waiting for the download to begin. Google can need a few minutes to prepare a large album.";
        long? free = _services.RunOptions.FreeSpace(_services.DownloadsFolder);
        AlbumSpace = free is not long space ? "" : space < _services.RunOptions.LeaveFree
            ? $"Only {Text.Bytes(space)} is free on this computer. Make space, or the download can fail."
            : $"The whole album has to fit on this computer. {Text.Bytes(space)} is free.";
    }

    [ObservableProperty] private bool _hasAlbumFile;
    [ObservableProperty] private string _albumFileText = "";

    /// <summary>The download is the person's own file, and can be the only full copy once they delete the originals.</summary>
    private void ShowAlbumFile()
    {
        List<FileInfo> files = _paths.Where(p => p.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && File.Exists(p)).Select(p => new FileInfo(p)).ToList();
        HasAlbumFile = files.Count > 0;
        AlbumFileText = files.Count == 0 ? "" : $"The download \u201c{files[0].Name}\u201d{(files.Count > 1 ? $" and {files.Count - 1} more" : "")} still takes {Text.Bytes(files.Sum(f => f.Length))} on this computer. It has your originals. Delete it yourself once you have checked the copies.";
    }

    [RelayCommand]
    private void ShowAlbumFileInFolder()
    {
        if (_paths.FirstOrDefault(File.Exists) is string file)
        {
            _services.Open(Path.GetDirectoryName(file)!);
        }
    }

    /// <summary>Puts text on the clipboard; the window sets it.</summary>
    internal Func<string, Task>? CopyText;

    private const string LOCATION = "Google removes the location from photos that are picked this way, so the smaller copies won't have it. Your originals keep it until you delete them.";

    public GuideOption[] Guides { get; } =
    {
        new("A whole album", "One click downloads all its photos", $"{AppName.NAME} checks every photo of the album. One that arrives without its date is left alone, and it tells you when the location is missing."),
        new("Photos I pick", $"Click them one by one, up to {PhotosPicker.MAX_PHOTOS:N0}", LOCATION),
        new("A year or a place", "Search first, then click the photos", LOCATION, "For example: 2019, or Paris"),
    };

    [ObservableProperty] private GuideOption _guide;
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _googlePageTitle = "";
    [ObservableProperty] private IReadOnlyList<GuideStep> _guideSteps = Array.Empty<GuideStep>();
    /// <summary>What to search for is ready to paste on Google's page.</summary>
    [ObservableProperty] private bool _hasCopied;

    private void ShowSteps(string title, params string[] steps) => (GooglePageTitle, GuideSteps) = (title, steps.Select((s, i) => new GuideStep(i + 1, s)).ToList());

    [RelayCommand]
    private void ShowGooglePage() => GooglePage.ShowAgain();

    [RelayCommand]
    private void CancelGooglePage()
    {
        _signIn?.Cancel();
        if (IsChoosing)
        {
            _scan?.Cancel();
        }
    }

    [RelayCommand]
    private Task CopySearch() => CopyText?.Invoke(SearchText.Trim()) ?? Task.CompletedTask;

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

        for (bool download = Guide == Guides[0]; ; download = download == false)
        {
            (_switchWay, SelectStatus) = (false, "");
            await (download ? ChooseAlbumAsync() : PickOnGoogleAsync());
            IsExplainingSelectAll = false;
            if (_switchWay == false)
            {
                return;
            }
        }
    }

    private async Task PickOnGoogleAsync()
    {
        string search = Guide.HasSearch ? SearchText.Trim() : "";
        List<string> steps = new() { "Click every photo you want to shrink.", "Press Done. This window then goes on by itself." };
        if (search != "" && CopyText != null)
        {
            await CopyText(search);
            steps.Insert(0, $"Click the search box, press Ctrl + V to paste \u201c{search}\u201d, then press Enter.");
        }
        else if (Guide == Guides[0])
        {
            steps = new() { "Search for the name of your album, press Enter, and open the album.", "Press \u201cSelect all for me\u201d above the page, and wait.", "Check the number on Google's page, then press Done there." };
        }
        else if (Guide.HasSearch)
        {
            steps.Insert(0, "Use the search box to find what you want.");
        }

        HasCopied = search != "" && CopyText != null;
        ShowSteps("Choose your photos", steps.ToArray());
        ChosenPhotos? chosen = null;
        IsPicking = IsChoosing = true;
        bool loaded = await LoadAsync("Waiting for you to choose photos in your browser...", async (progress, token) =>
        {
            chosen = await _services.Picker().PickAsync(() =>
            {
                _selecting?.Cancel();
                GooglePage.Close();
                (IsPicking, IsChoosing, ScanTitle) = (false, false, "Reading the sizes of your photos...");
                Returned?.Invoke();
            }, progress, token);
            return chosen.Files.Count > 0 ? chosen.Files : throw new InvalidDataException("You didn't choose any photos.");
        });
        _selecting?.Cancel();
        GooglePage.Close();
        IsPicking = IsChoosing = false;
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

    /// <summary>Replaces the photos. False when that failed; the earlier ones then stay.</summary>
    private async Task<bool> LoadAsync(string title, Func<IProgress<ScanProgress>, CancellationToken, Task<IReadOnlyList<PhotoFile>>> load)
    {
        if (IsScanning || IsRunning || HasFolder == false)
        {
            return false;
        }

        _loadProblem = null;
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
            _photos.AddRange(files.Select(f => new PhotoTile(finished.Contains(f.Key) ? f with { NotYet = ALREADY_DONE } : f, ShowTotals)));
            int ready = _photos.Count(p => p.CanShrink);
            (ScanPercent, ScanTitle) = (100, $"{Text.Photos(ready)} ready");
            ScanDetail = _photos.Count > ready ? $"Can't be shrunk yet: {_photos.Count - ready:N0}" : Text.Bytes(files.Sum(f => f.Size));
            int noPlace = files.Count(f => f.LocationRemoved && f.NotYet == null);
            LocationRemoved = noPlace > 0;
            LocationText = files.Any(f => f.Source != null) ? "Google removed the location from these photos, so the copies have none."
                : $"{Text.Photos(noPlace)} arrived without a location. If Google Photos shows one, the copies won't have it.";
            CanContinue = true;
            _shownCount = TOP;
            ShowPhotos();
            ShowTotals();
            return true;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or OperationCanceledException
            or GoogleLoginException or PhotosApiException or ChoiceEndedException or HttpRequestException)
        {
            _loadProblem = e is OperationCanceledException && cancel.IsCancellationRequested == false ? new HttpRequestException(e.Message) : e;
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
            PhotoFile file = tile.File.Fetch == null ? tile.File : await tile.File.Fetch(Path.Combine(WorkFolder, "compare.original"), CancellationToken.None);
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
    private Task Retry() => RunAsync(_tiles.Keys.Where(i => i.State is PhotoState.Failed or PhotoState.Stopped).Select(i => i.File).ToList(), albumId: _uploader?.AlbumId);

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

    /// <param name="saved">The run to go on with; null for a new one.</param>
    /// <param name="albumId">For a new run that belongs to an earlier one's album.</param>
    private async Task RunAsync(IReadOnlyList<PhotoFile> files, SavedRun? saved = null, string? albumId = null)
    {
        if (files.Count == 0 || IsRunning)
        {
            return;
        }

        IsRunning = true;
        using CancellationTokenSource stop = _stop = new();
        await RefreshAccountAsync();
        History history = _services.History;
        BatchRunner runner;
        try
        {
            if (saved == null)
            {
                Resumed = "";
                AppServices.Delete(history.OpenRun()?.WorkFolder);
                saved = history.StartRun(new SavedRun
                {
                    Session = _chosen?.Session, SessionEndsUtc = _chosen?.EndsUtc, Paths = _paths, Uploads = IsSignedIn, Account = IsSignedIn ? _account.Email : null, AlbumId = albumId, Quality = _quality.Preset.Name,
                    Copies = Path.Combine(_services.CopiesFolder, DateTime.Now.ToString("yyyy-MM-dd HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture)), WorkFolder = _services.NewWorkFolder("run"),
                }, files, _photos.Select(p => p.File).Where(f => f.NotYet is not (null or ALREADY_DONE) && f.Name.EndsWith(AppName.COPY_ENDING, StringComparison.OrdinalIgnoreCase) == false));
            }

            long id = saved.Id;
            _uploads = saved.Uploads;
            // Copies to upload are deleted after it, so they belong to the work; the others are the result.
            string work = saved.WorkFolder ?? _services.NewWorkFolder("run");
            _copies = _uploads ? work : saved.Copies!;
            _uploader = _uploads ? _services.Uploader(_account, AlbumDownload.NameOf(saved.Paths), saved.AlbumId, album => history.SetAlbum(id, album)) : null;
            runner = _runner = new BatchRunner(files, BatchSize, _quality.Preset, _copies, work, history, _uploader, _services.RunOptions with { KeepFolder = _services.Settings.KeepFolder });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SqliteException)
        {
            (IsRunning, _stop, Error) = (false, null, $"The run can't start: {e.Message}");
            return;
        }

        _run = saved;
        EndWarning = "";
        Desktop.OpenAfterRestart(true);
        Desktop.StayAwake(true);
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
        string? result = "Finished";
        try
        {
            await Task.Run(() => runner.RunAsync(stop.Token));
        }
        catch (OperationCanceledException)
        {
            (title, result) = ("STOPPED", "Stopped");
        }
        catch (Exception e) when (e is SqliteException or StorageFullException or ChoiceEndedException or GoogleLoginException or PhotosApiException or HttpRequestException or IOException or UnauthorizedAccessException)
        {
            (title, problem) = ("STOPPED", e is GoogleLoginException ? "The connection to Google Photos has expired. Connect again in step 01, and the rest continues by itself." : e.Message);
            result = e is ChoiceEndedException ? SOURCE_GONE : null; // null: goes on later
        }

        if (_isClosing)
        {
            return; // goes on next time
        }

        // Changes reported by the last photos are still on their way here.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        if (result == "Finished" && history.Pending(saved.Id).Any(p => p.State != PhotoState.Failed))
        {
            (title, result) = ("STOPPED", SOURCE_GONE);
        }

        if (result != null)
        {
            EndRun(result);
            problem = result == SOURCE_GONE ? LeftText(saved) : problem;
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

        if (_uploads == false && Directory.Exists(_copies) && Directory.EnumerateFileSystemEntries(_copies).Any() == false)
        {
            Directory.Delete(_copies);
        }

        CanRetry &= _uploads == false || IsSignedIn;
        if (result == SOURCE_GONE)
        {
            CanRetry = false;
            ForgetPhotos();
        }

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
        else if (reason is WaitReason.Disk or WaitReason.KeepFolder)
        {
            Notify?.Invoke($"{AppName.NAME} needs you", WaitText(reason));
        }
    }

    private string WaitText(WaitReason reason) => reason switch
    {
        WaitReason.Internet => "Continues by itself when the connection is back",
        WaitReason.GoogleLimit => "Google's limit for now is reached. Continues by itself, at the latest tomorrow.",
        WaitReason.Disk => $"{AppName.NAME} leaves {Text.Bytes(_services.RunOptions.LeaveFree)} free on every drive. Make some space, and it continues by itself.",
        WaitReason.KeepFolder => $"Connect the drive with {_services.Settings.KeepFolder}, where your originals are kept. The run then continues by itself.",
        _ => "Delete finished originals and empty the bin. The rest then continues by itself.",
    };

    private void ShowRunTitle()
    {
        Desktop.StayAwake(IsPaused == false && _wait is (WaitReason.None or WaitReason.Internet));
        RunTitle = IsPaused ? "PAUSED" : _wait switch
        {
            WaitReason.Internet => "WAITING FOR THE INTERNET...",
            WaitReason.GoogleLimit => "WAITING FOR GOOGLE...",
            WaitReason.Storage => "GOOGLE STORAGE IS FULL",
            WaitReason.Disk => "THIS COMPUTER IS FULL",
            WaitReason.KeepFolder => "WAITING FOR YOUR DRIVE...",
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

        Task.Run(() => _services.BackUp(now: false));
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
        if (item.IsFinished)
        {
            ShowRun();
        }
    }

    /// <summary>Another message than an error: how the last run ended, and what goes on now.</summary>
    [ObservableProperty] private string _resumed = "";
    [ObservableProperty] private string _endWarning = "";

    [RelayCommand]
    private void ClearResumed() => Resumed = "";

    /// <summary>Tells in time when Google closes the choice before everything is downloaded.</summary>
    private void WarnAboutEnd(int waiting, double worked, double left)
    {
        if (IsRunning == false || EndWarning != "" || waiting == 0 || _chosen?.EndsUtc is not DateTime ends)
        {
            return;
        }

        TimeSpan needed = worked > 0 ? _clock.Elapsed * (left / worked) : TimeSpan.Zero, remaining = ends - DateTime.UtcNow;
        if (needed > remaining || (_wait != WaitReason.None && remaining < LAST_HOUR))
        {
            EndWarning = $"Google keeps your choice open until {ends.ToLocalTime().ToString("d MMM, HH:mm", System.Globalization.CultureInfo.InvariantCulture)}. Some photos may not be done by then. {AppName.NAME} tells you, and you can choose those again.";
            Notify?.Invoke("Keep this computer on", EndWarning);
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
        WarnAboutEnd(items.Count(i => i.State == PhotoState.Waiting), worked, left);
        TimeText = IsRunning && _wait != WaitReason.None
            ? WaitText(_wait)
            : IsRunning
            ? worked == 0 ? "Estimating the time..." : "Estimated time remaining: " + Text.Duration(_clock.Elapsed * (left / worked))
            : $"{shrunk.Count:N0} shrunk" + (alone > 0 ? $", {alone:N0} left alone" : "") + (failed > 0 ? $", {failed:N0} failed" : "");
    }

    // ---- 04 Reclaim storage

    public ObservableCollection<OriginalRow> Originals { get; } = new();
    [ObservableProperty] private bool _hasOriginals;
    [ObservableProperty] private bool _originalsHaveLocation;
    [ObservableProperty] private string _reclaimText = "0 MB";
    [ObservableProperty] private string _reclaimDetail = "";
    [ObservableProperty] private double _reclaimPercent;
    [ObservableProperty] private string _reclaimCount = "";

    private void ShowOriginals()
    {
        Originals.Clear();
        foreach (PhotoRecord photo in _services.History.Photos.Where(p => p.OriginalDeleted == false).OrderByDescending(p => p.Before))
        {
            Originals.Add(new OriginalRow(photo, () => Text.Picture(_services.History.Thumbnail(photo.Id)), OnOriginalTicked));
        }

        HasOriginals = Originals.Count > 0;
        OriginalsHaveLocation = Originals.Any(o => o.LocationRemoved);
        ShowAlbumFile();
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
    private void OpenCopy(OriginalRow row) => OpenLink(row.Photo.CopyLink);

    private void OpenLink(string? address)
    {
        if (Uri.TryCreate(address, UriKind.Absolute, out Uri? link) && link.Scheme == Uri.UriSchemeHttps)
        {
            _services.Open(link.AbsoluteUri);
        }
    }

    [RelayCommand]
    private void OpenBin() => _services.Open("https://photos.google.com/trash");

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

    [ObservableProperty] private string _keepText = "";
    [ObservableProperty] private bool _keepsOriginals;

    [RelayCommand]
    private void OpenSettings()
    {
        ShowKeep();
        IsSettingsOpen = true;
    }

    [RelayCommand]
    private void CloseSettings() => IsSettingsOpen = false;

    [RelayCommand]
    private void StopKeeping() => KeepOriginals(null);

    /// <summary>Photos that are already being worked on still follow the earlier choice.</summary>
    internal void KeepOriginals(string? folder)
    {
        try
        {
            _services.KeepOriginals(folder);
            ShowKeep();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            KeepText = e is InvalidDataException ? e.Message : $"This folder can't be used: {e.Message}";
        }
    }

    private void ShowKeep()
    {
        KeepsOriginals = _services.Settings.KeepFolder != null;
        KeepText = _services.Settings.KeepFolder is string folder
            ? $"On, in {folder}" + (Disk.Free(folder) is long free ? $" ({Text.Bytes(free)} free)" : "") + (IsRunning ? ". A run that has started keeps its earlier setting." : "")
            : "Off";
    }
}
