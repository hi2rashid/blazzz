using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Blaze.App.Views;

/// <summary>Comparison, settings and history, on top of the steps.</summary>
public partial class Dialogs : UserControl
{
    public Dialogs()
    {
        InitializeComponent();
        KeepFolder.Click += async (_, _) =>
        {
            if (await Pick.FolderAsync(this, "Choose a folder for your originals") is string path)
            {
                ((MainViewModel)DataContext!).KeepOriginals(path);
            }
        };
        Export.Click += async (_, _) =>
        {
            IStorageFile? file = await TopLevel.GetTopLevel(this)!.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = "Save the history", SuggestedFileName = $"{AppName.NAME} history", DefaultExtension = "csv", FileTypeChoices = new[] { new FilePickerFileType("Excel list") { Patterns = new[] { "*.csv" } } },
            });
            if (file?.TryGetLocalPath() is string path)
            {
                ((MainViewModel)DataContext!).ExportHistory(path);
            }
        };
    }
}
