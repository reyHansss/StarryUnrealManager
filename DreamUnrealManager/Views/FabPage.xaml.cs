using DreamUnrealManager.Helpers;
using DreamUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;

namespace DreamUnrealManager.Views;

public sealed partial class FabPage : Page
{
    public FabPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += (_, _) => UpdateDownloadFolder();
        Unloaded += (_, _) => _promotionOperation?.Cancel();
    }

    private void Tab_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(((Pivot)sender).SelectedItem, WebTab))
        {
            if (FabWebView is { Source: null })
                FabWebView.Source = new Uri("https://fab.com/");
        }
        else
        {
            _promotionOperation?.Cancel();
        }
    }

    private async void OpenLibrary_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            LibraryError.IsOpen = !await Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.fab.com/library"));
        }
        catch
        {
            LibraryError.IsOpen = true;
        }
    }

    private string? UpdateDownloadFolder()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        var exists = Directory.Exists(folder);
        FolderLabel.Text = string.IsNullOrWhiteSpace(folder) ? "Fab_FolderNotSet".GetLocalized()
            : exists ? folder : $"{folder}（目录不存在）";
        FolderOpenButton.IsEnabled = exists;
        return exists ? folder : null;
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        FolderError.IsOpen = false;
        if (UpdateDownloadFolder() is not { } path)
            return;
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(path);
            FolderError.IsOpen = !await Windows.System.Launcher.LaunchFolderAsync(folder);
        }
        catch
        {
            FolderError.IsOpen = true;
        }
    }
}
