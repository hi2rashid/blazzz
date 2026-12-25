using Avalonia.Controls;

namespace Blaze.App.Views;

/// <summary>Comparison, settings and history, on top of the steps.</summary>
public partial class Dialogs : UserControl
{
    public Dialogs()
    {
        InitializeComponent();
        ChooseKey.Click += async (_, _) =>
        {
            if ((await Pick.FilesAsync(this, "Choose the JSON file from Google Cloud", false, "Google login key", "*.json")).FirstOrDefault() is string path)
            {
                ((MainViewModel)DataContext!).UseKey(path);
            }
        };
    }
}
