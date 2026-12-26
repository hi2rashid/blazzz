using Blaze.Google;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Blaze.App;

/// <summary>The two buttons above Google's page: Download all, and Select all for me. See SelectAll.cs.</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _selecting;
    private bool _switchWay;

    /// <summary>The page where photos are chosen one by one is open, not the albums.</summary>
    [ObservableProperty] private bool _isPicking;
    /// <summary>Asks once, before the first time.</summary>
    [ObservableProperty] private bool _isExplainingSelectAll;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(SelectAllText))] private bool _isClicking;
    [ObservableProperty] private string _selectStatus = "";

    public string SelectAllText => IsClicking ? "Stop selecting" : "Select all for me";

    [RelayCommand]
    private void DownloadAll()
    {
        if (IsPicking)
        {
            SwitchWay();
        }
    }

    [RelayCommand]
    private Task SelectAllForMe()
    {
        if (IsClicking)
        {
            _selecting?.Cancel();
            return Task.CompletedTask;
        }

        if (_services.Settings.KnowsSelectAll == false)
        {
            IsExplainingSelectAll = true;
            return Task.CompletedTask;
        }

        return GoOnSelectingAsync();
    }

    [RelayCommand]
    private Task AgreeSelectAll()
    {
        IsExplainingSelectAll = false;
        _services.Settings.KnowsSelectAll = true;
        _services.SaveSettings();
        return GoOnSelectingAsync();
    }

    [RelayCommand]
    private void DeclineSelectAll() => IsExplainingSelectAll = false;

    /// <summary>Closes one of Google's pages and opens the other.</summary>
    private void SwitchWay()
    {
        _switchWay = true;
        _scan?.Cancel();
    }

    private async Task GoOnSelectingAsync()
    {
        if (IsWaitingForAlbum)
        {
            SwitchWay(); // the person first opens the album on the other page, and then presses the button again
            return;
        }

        if (IsPicking == false || IsClicking)
        {
            return;
        }

        if (_services.PhotoGrid(GooglePage) is not IPhotoGrid grid)
        {
            SelectStatus = "This needs Chrome, Edge, Brave or Vivaldi as your default browser. Here, click the photos yourself.";
            return;
        }

        using CancellationTokenSource stop = _selecting = new();
        IsClicking = true;
        SelectStatus = "Looking for photos...";
        Progress<int> progress = new(count =>
        {
            if (IsClicking)
            {
                SelectStatus = $"Selected {Text.Photos(count)} so far. Please don't click on the page.";
            }
        });
        try
        {
            SelectResult result = await Task.Run(() => PhotoSelector.RunAsync(grid, PhotosPicker.MAX_PHOTOS, _services.SelectStep, progress, stop.Token));
            IsClicking = false;
            SelectStatus = result.Outcome switch
            {
                SelectOutcome.AllSelected => $"{Text.Photos(result.Count)} selected. Check the number on Google's page, then press Done there.",
                SelectOutcome.LimitReached => $"{Text.Photos(result.Count)} selected, the most Google allows at once. Press Done on Google's page. For a larger album, \u201cDownload all\u201d takes everything.",
                _ => $"Google's page is different from what {AppName.NAME} knows, so it stopped{(result.Count > 0 ? $" after {Text.Photos(result.Count)}" : "")}. Click the photos yourself, or use \u201cDownload all\u201d.",
            };
            if (result.Outcome == SelectOutcome.PageChanged)
            {
                Report(await Task.Run(grid.Describe));
            }
        }
        catch (OperationCanceledException)
        {
            SelectStatus = "Stopped. What is selected stays selected.";
        }
        catch (Exception e)
        {
            // Another program's window can fail in any way, and that is never a reason to end this one.
            Report(e.ToString());
            SelectStatus = "Google's page can't be reached any more. Open it again, or click the photos yourself.";
        }
        finally
        {
            IsClicking = false;
            _selecting = null;
        }
    }

    /// <summary>For the makers of the app. It stays in the work folder, and has no words or numbers from the page.</summary>
    private void Report(string text)
    {
        try
        {
            File.WriteAllText(Path.Combine(_services.Settings.Folder!, "select-all-report.txt"), text);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
