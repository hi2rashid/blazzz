using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace Blaze.App.Views;

public partial class WelcomeView : UserControl
{
    public WelcomeView()
    {
        InitializeComponent();
        Browse.Click += async (_, _) => await AddAsync(await Pick.FilesAsync(this, "Choose a .zip file or photos", true, "Photos", "*.zip", "*.jpg", "*.jpeg", "*.heic", "*.png", "*.mp4", "*.mov"));
        foreach (Button button in new[] { OtherFolder, ChangeFolder })
        {
            button.Click += async (_, _) =>
            {
                if (await Pick.FolderAsync(this, "Choose a folder on this computer") is string path)
                {
                    ((MainViewModel)DataContext!).UseFolder(path);
                }
            };
        }

        Drop.AddHandler(DragDrop.DragOverEvent, (_, e) =>
        {
            bool files = e.DataTransfer.Contains(DataFormat.File);
            e.DragEffects = files ? DragDropEffects.Copy : DragDropEffects.None;
            Drop.IsHot = files;
        });
        Drop.AddHandler(DragDrop.DragLeaveEvent, (_, _) => Drop.IsHot = false);
        Drop.AddHandler(DragDrop.DropEvent, async (_, e) =>
        {
            Drop.IsHot = false;
            await AddAsync(Pick.Paths(e.DataTransfer.TryGetFiles() ?? Array.Empty<IStorageItem>()));
        });
    }

    private Task AddAsync(IReadOnlyList<string> paths) => ((MainViewModel)DataContext!).AddPhotosAsync(paths);
}

internal static class Pick
{
    public static async Task<IReadOnlyList<string>> FilesAsync(Control owner, string title, bool several, string kind, params string[] patterns) =>
        Paths(await TopLevel.GetTopLevel(owner)!.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = several, FileTypeFilter = new[] { new FilePickerFileType(kind) { Patterns = patterns } },
        }));

    public static async Task<string?> FolderAsync(Control owner, string title) =>
        (await TopLevel.GetTopLevel(owner)!.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title })).FirstOrDefault()?.TryGetLocalPath();

    /// <summary>A dropped folder stands for the files in it.</summary>
    public static IReadOnlyList<string> Paths(IEnumerable<IStorageItem> items) =>
        items.Select(i => i.TryGetLocalPath()).OfType<string>().SelectMany(p => Directory.Exists(p) ? Directory.GetFiles(p) : new[] { p }).ToList();
}
