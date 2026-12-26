using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using Interop.UIAutomationClient;

namespace Blaze.App;

// "Select all for me" clicks the photos on Google's choosing page, only when the person asks for it. Google may object
// to that. To remove it: delete this file, SelectAllViewModel.cs, the package Interop.UIAutomationClient, and what
// then no longer compiles. Everything else goes on working.

/// <summary>A photo on Google's choosing page, as Windows describes it to a screen reader.</summary>
/// <param name="Bottom">Where it ends, to find the last one.</param>
internal sealed record GridPhoto(string Id, string Name, bool IsSelected, double Bottom, object? Element = null);

/// <summary>What is on the page now. Google only keeps the photos near the visible part.</summary>
internal interface IPhotoGrid
{
    IReadOnlyList<GridPhoto> Read();
    void Click(GridPhoto photo);
    void ScrollTo(GridPhoto photo);
    /// <summary>What the page is made of, without any words or numbers from it, for the makers of the app.</summary>
    string Describe();
}

internal enum SelectOutcome
{
    AllSelected,
    /// <summary>Google allows no more at once.</summary>
    LimitReached,
    /// <summary>Google's page is not as Blazzz knows it, or doesn't take the clicks.</summary>
    PageChanged,
}

internal sealed record SelectResult(SelectOutcome Outcome, int Count);

internal static partial class PhotoSelector
{
    private const int IDLE = 8;

    /// <summary>Selects from the visible photos down to the last one. It never presses Done: the person checks first.</summary>
    /// <param name="step">How long to give the page after a scroll; shorter in tests.</param>
    public static async Task<SelectResult> RunAsync(IPhotoGrid grid, int limit, TimeSpan step, IProgress<int>? progress, CancellationToken cancellationToken)
    {
        HashSet<string> seen = new(), selected = new();
        for (int idle = 0; idle < IDLE;)
        {
            List<GridPhoto> photos = Photos(grid);
            foreach (GridPhoto photo in photos.Where(p => p.IsSelected))
            {
                selected.Add(photo.Id);
            }

            List<GridPhoto> open = photos.Where(p => p.IsSelected == false).ToList();
            for (int tries = 0; open.Count > 0; tries++)
            {
                if (tries == 2)
                {
                    return new SelectResult(SelectOutcome.PageChanged, selected.Count);
                }

                int room = limit - selected.Count;
                if (room <= 0)
                {
                    return new SelectResult(SelectOutcome.LimitReached, selected.Count);
                }

                List<GridPhoto> clicked = open.Take(room).ToList();
                foreach (GridPhoto photo in clicked)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    grid.Click(photo);
                }

                // A second click would undo the first, so the page gets time to show it.
                HashSet<string> waiting = clicked.Select(p => p.Id).ToHashSet();
                for (int wait = 0; wait < 6 && waiting.Count > 0; wait++)
                {
                    await Task.Delay(step, cancellationToken);
                    photos = Photos(grid);
                    foreach (GridPhoto photo in photos.Where(p => p.IsSelected))
                    {
                        waiting.Remove(photo.Id);
                        selected.Add(photo.Id);
                    }

                    waiting.IntersectWith(photos.Select(p => p.Id)); // some may have left the page
                }

                progress?.Report(selected.Count);
                open = photos.Where(p => p.IsSelected == false).ToList();
            }

            idle = photos.Count(p => seen.Add(p.Id)) > 0 ? 0 : idle + 1;
            if (photos.MaxBy(p => p.Bottom) is GridPhoto last)
            {
                grid.ScrollTo(last);
            }

            await Task.Delay(step, cancellationToken);
        }

        return new SelectResult(seen.Count == 0 ? SelectOutcome.PageChanged : SelectOutcome.AllSelected, selected.Count);
    }

    /// <summary>
    /// In every language a photo's label has the time it was taken. Labels without one are for something else, such as
    /// "Select all photos from Sat, May 9", which would count as one.
    /// </summary>
    internal static bool IsPhoto(string label) => TimeOfDay().IsMatch(label);

    private static List<GridPhoto> Photos(IPhotoGrid grid) => grid.Read().Where(p => IsPhoto(p.Name)).ToList();

    [GeneratedRegex(@"\d{1,2}[:.\u2236]\d{2}")]
    private static partial Regex TimeOfDay();
}

/// <summary>
/// The window that Blazzz opened for Google's page, through UI Automation: the part of Windows for screen readers and
/// other aids. It needs no change to the browser or its security, and only this one window is looked at.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPhotoGrid : IPhotoGrid
{
    private const int CHECK_BOX = 50002, CONTROL_TYPE = 30003, NAME = 30005, RUNTIME_ID = 30000, RECTANGLE = 30001, TOGGLE_STATE = 30086, TOGGLE = 10015, SCROLL_ITEM = 10017;

    private readonly CUIAutomation _automation = new();
    private readonly nint _window;

    public WindowsPhotoGrid(nint window)
    {
        _window = window;
    }

    public IReadOnlyList<GridPhoto> Read()
    {
        IUIAutomationCacheRequest wanted = _automation.CreateCacheRequest();
        foreach (int property in new[] { NAME, RUNTIME_ID, RECTANGLE, TOGGLE_STATE })
        {
            wanted.AddProperty(property);
        }

        IUIAutomationElementArray? found = _automation.ElementFromHandle(_window).FindAllBuildCache(TreeScope.TreeScope_Descendants, _automation.CreatePropertyCondition(CONTROL_TYPE, CHECK_BOX), wanted);
        List<GridPhoto> photos = new();
        for (int i = 0; i < (found?.Length ?? 0); i++)
        {
            IUIAutomationElement element = found!.GetElement(i);
            string id = string.Join('.', ((int[]?)element.GetRuntimeId()) ?? Array.Empty<int>());
            photos.Add(new GridPhoto(id, element.CachedName ?? "", element.GetCachedPropertyValue(TOGGLE_STATE) is 1, element.CachedBoundingRectangle.bottom, element));
        }

        return photos;
    }

    public void Click(GridPhoto photo) => (((IUIAutomationElement)photo.Element!).GetCurrentPattern(TOGGLE) as IUIAutomationTogglePattern)?.Toggle();

    public void ScrollTo(GridPhoto photo) => (((IUIAutomationElement)photo.Element!).GetCurrentPattern(SCROLL_ITEM) as IUIAutomationScrollItemPattern)?.ScrollIntoView();

    public string Describe()
    {
        StringBuilder text = new();
        IUIAutomationElementArray? all = _automation.ElementFromHandle(_window).FindAll(TreeScope.TreeScope_Descendants, _automation.CreateTrueCondition());
        int count = all?.Length ?? 0;
        text.AppendLine($"{count} elements");
        for (int i = 0; i < Math.Min(count, 400); i++)
        {
            IUIAutomationElement element = all!.GetElement(i);
            string name = string.Concat((element.CurrentName ?? "").Take(80).Select(c => char.IsLetter(c) ? 'a' : char.IsDigit(c) ? '0' : c));
            text.AppendLine($"{element.CurrentControlType} [{element.CurrentAriaRole}] \"{name}\"{(element.GetCurrentPattern(TOGGLE) == null ? "" : " toggle")}");
        }

        return text.ToString();
    }
}
