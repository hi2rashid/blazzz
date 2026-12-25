using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace Blaze.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddPhotos.Click += async (_, _) =>
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose up to 50 photos", AllowMultiple = true,
                FileTypeFilter = new[] { new FilePickerFileType("Photos") { Patterns = new[] { "*.jpg", "*.jpeg", "*.zip" } } },
            });
            await TryAsync(files);
        };
        AddHandler(DragDrop.DragOverEvent, (_, e) => e.DragEffects = Model.IsIdle && e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, async (_, e) => await TryAsync(e.DataTransfer.TryGetFiles() ?? Array.Empty<IStorageItem>()));
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel model)
            {
                model.OpenFolder = path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            }
        };
    }

    private MainViewModel Model => (MainViewModel)DataContext!;

    private async Task TryAsync(IEnumerable<IStorageItem> files)
    {
        List<string> paths = files.Select(f => f.TryGetLocalPath()).OfType<string>().Where(File.Exists).ToList();
        if (paths.Count > 0)
        {
            await Model.TryPhotosAsync(paths);
        }
    }
}
