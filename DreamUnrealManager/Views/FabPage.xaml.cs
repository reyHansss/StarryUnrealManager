using DreamUnrealManager.Helpers;
using DreamUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.Windows.Storage.Pickers;
using Windows.Storage;

namespace DreamUnrealManager.Views;

public sealed partial class FabPage : Page
{
    // Downloads and the one-click claim keep running on other pages; the shell marks the Fab item meanwhile.
    public static event Action<bool>? ActivityChanged;
    private Task? _webReady;
    private bool _openHome = true;

    public FabPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += Page_Loaded;
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateFolderNotice();
        UpdateAccount();
        // The folder may have been chosen in Settings meanwhile.
        if (_pending.Count > 0 && DownloadFolder() is not null)
            ResumePendingDownloads();
        await LoadLibraryAsync();
    }

    private void Page_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var compact = e.NewSize.Width < 640;
        LibraryTab.Content = compact ? null : "资产库";
        WebTab.Content = compact ? null : "网页";
        // The claim's buttons move under its text, so the counts keep the full width.
        Grid.SetRow(ClaimActions, compact ? 1 : 0);
        Grid.SetColumn(ClaimActions, compact ? 1 : 2);
        ClaimActions.Margin = new Thickness(0, compact ? 8 : 0, 0, 0);
    }

    private void SectionSwitch_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // The switch reports its first selection while the page is still being built.
        if (WebSection is not null)
            ShowSection(SectionSwitch.SelectedIndex == 1, _openHome);
    }

    // A caller that opens its own address next skips loading the Fab home first.
    private void ShowSection(bool web, bool openHome = true)
    {
        if (SectionSwitch.SelectedIndex != (web ? 1 : 0))
        {
            // The switch calls back into this method with the new selection.
            _openHome = openHome;
            SectionSwitch.SelectedIndex = web ? 1 : 0;
            _openHome = true;
            return;
        }
        LibraryToolbar.Visibility = web ? Visibility.Collapsed : Visibility.Visible;
        WebSection.Visibility = web ? Visibility.Visible : Visibility.Collapsed;
        UpdateFolderNotice();
        UpdateLibraryView();
        if (web && openHome)
            _ = OpenWebAsync(null);
    }

    private Task EnsureWebAsync() => _webReady ??= InitWebAsync();

    private async Task InitWebAsync()
    {
        await FabWebView.EnsureCoreWebView2Async(await FabWebSession.EnvironmentAsync());
        FabWebView.CoreWebView2.NavigationCompleted += FabWeb_NavigationCompleted;
    }

    private async Task OpenWebAsync(Uri? address)
    {
        try
        {
            await EnsureWebAsync();
            if (address is not null)
                FabWebView.CoreWebView2.Navigate(address.AbsoluteUri);
            else if (FabWebView.Source is null || FabWebView.Source.AbsoluteUri == "about:blank")
                FabWebView.CoreWebView2.Navigate(FabWebSession.FabHome);
        }
        catch (Exception ex)
        {
            _webReady = null;
            AppLogService.Error("打开 Fab 网页失败", ex, "Fab");
            ShowError("无法打开 Fab 网页", "请确认已安装 Microsoft Edge WebView2 运行时。");
        }
    }

    private static string? DownloadFolder()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        return !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) ? folder : null;
    }

    // The folder is asked for in the page instead of a dialog; downloads waiting for it start once it is chosen.
    private void UpdateFolderNotice()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        var missing = string.IsNullOrWhiteSpace(folder);
        FolderNotice.Title = missing ? "还没有设置下载目录" : "下载目录不存在";
        FolderNotice.Message = missing ? "资产会下载到这个目录下的独立文件夹，之后可以在设置中更改。" : folder;
        FolderNotice.IsOpen = SectionSwitch.SelectedIndex == 0 && DownloadFolder() is null;
        OpenFolderItem.IsEnabled = !FolderNotice.IsOpen;
    }

    private async void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(App.MainWindow.AppWindow.Id) { CommitButtonText = "Fab_ChooseFolder".GetLocalized() };
            if (await picker.PickSingleFolderAsync() is not { } folder || string.IsNullOrWhiteSpace(folder.Path))
                return;
            SettingsService.Set(SettingsService.FabDownloadDirectoryKey, folder.Path);
        }
        catch (Exception ex)
        {
            ShowError("Fab_SaveFolderError".GetLocalized(), ex.Message);
            return;
        }
        UpdateFolderNotice();
        ResumePendingDownloads();
    }

    private async void OpenDownloadFolder_Click(object sender, RoutedEventArgs e)
    {
        if (DownloadFolder() is { } folder)
            await OpenFolderAsync(folder);
    }

    private async Task OpenFolderAsync(string path)
    {
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(path);
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder))
                throw new IOException();
        }
        catch (Exception)
        {
            ShowError("无法打开文件夹", path);
        }
    }

    private void ShowError(string title, string message)
    {
        PageError.Title = title;
        PageError.Message = message;
        PageError.IsOpen = true;
    }

    private static string Describe(Exception ex) => ex switch
    {
        FabFailure => ex.Message,
        IOException or UnauthorizedAccessException => "无法保存 Fab 文件，请检查下载目录权限和剩余空间。",
        _ => "Fab 操作没有完成，请检查网络后重试。"
    };

    private void UpdateActivity() => ActivityChanged?.Invoke(_jobs.Count > 0 || _claimCancel is not null);
}
