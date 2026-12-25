using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Blaze.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        AddExport.Click += async (_, _) =>
        {
            IReadOnlyList<string> zips = await PickAsync("Choose every .zip file of the export", "Takeout export", "*.zip");
            if (zips.Count > 0)
            {
                await Model.ReadExportAsync(zips);
            }
        };
        AddPhotos.Click += async (_, _) =>
        {
            IReadOnlyList<string> photos = await PickAsync("Choose 20 to 30 JPEG photos", "JPEG photos", "*.jpg", "*.jpeg");
            if (photos.Count > 0)
            {
                await Model.TryPhotosAsync(photos);
            }
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is MainViewModel model)
            {
                model.OpenFolder = path => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            }
        };
    }

    private MainViewModel Model => (MainViewModel)DataContext!;

    private async Task<IReadOnlyList<string>> PickAsync(string title, string kind, params string[] patterns)
    {
        IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title, AllowMultiple = true, FileTypeFilter = new[] { new FilePickerFileType(kind) { Patterns = patterns } },
        });
        return files.Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
    }
}
