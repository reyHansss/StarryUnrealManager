using StarryUnrealManager.Helpers;
using StarryUnrealManager.Services;
using StarryUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Foundation;
using Windows.Storage;

namespace StarryUnrealManager.Views;

public sealed partial class FabPage : Page
{
    // Downloads and the one-click claim keep running on other pages; the shell marks the Fab item meanwhile.
    public static event Action<bool>? ActivityChanged;
    // An app update waits for these before restarting and names them next to its button.
    public static int DownloadCount { get; private set; }
    public static bool IsClaiming { get; private set; }
    private Task? _webReady;
    private bool _openHome = true;

    public FabPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        ShowClaimChoice();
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
        // The toolkit's item asks for state "IconLeft" while its template names it "IconOnLeft", so the text would stay
        // hidden after the window was narrow once.
        if (!compact)
        {
            VisualStateManager.GoToState(LibraryTab, "IconOnLeft", false);
            VisualStateManager.GoToState(WebTab, "IconOnLeft", false);
        }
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
        UpdateClaim();
        if (web && openHome)
            _ = OpenWebAsync(null);
    }

    private Task EnsureWebAsync() => _webReady ??= InitWebAsync();

    private async Task InitWebAsync()
    {
        try
        {
            await FabWebView.EnsureCoreWebView2Async(await FabWebSession.EnvironmentAsync());
            FabWebView.CoreWebView2.NavigationCompleted += FabWeb_NavigationCompleted;
        }
        catch (Exception ex)
        {
            throw FabWebSession.InitializationFailure(ex);
        }
    }

    void IFabCardHost.OpenListing(Guid id) => OpenListing(id);

    private void OpenListing(Guid id)
    {
        if (id == Guid.Empty)
            return;
        ShowSection(web: true, openHome: false);
        _ = OpenWebAsync(new Uri($"{FabWebSession.FabHome}listings/{id:D}"));
    }

    private async Task OpenWebAsync(Uri? address)
    {
        var ready = EnsureWebAsync();
        try
        {
            await ready;
            if (address is not null)
                FabWebView.CoreWebView2.Navigate(address.AbsoluteUri);
            else if (FabWebView.Source is null || FabWebView.Source.AbsoluteUri == "about:blank")
                FabWebView.CoreWebView2.Navigate(FabWebSession.FabHome);
        }
        catch (Exception ex)
        {
            if (ex is FabFailure)
            {
                if (ReferenceEquals(_webReady, ready))
                    _webReady = null;
                ShowWebError("Fab_WebOpenError".GetLocalized(), ex.Message);
                return;
            }
            AppLogService.Error("打开 Fab 网页失败", ex, "Fab");
            ShowWebError("Fab_WebOpenError".GetLocalized(), "Fab_WebNavigationFailed".GetLocalized());
        }
    }

    private static string? DownloadFolder()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        return !string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder) ? folder : null;
    }

    // The folder is asked for in the page instead of a dialog, once a download needs it; the waiting downloads start as
    // soon as it is chosen.
    private void UpdateFolderNotice()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        var missing = string.IsNullOrWhiteSpace(folder);
        FolderNotice.Title = missing ? "还没有设置下载目录" : "下载目录不存在";
        FolderNotice.Message = missing ? "资产会下载到这个目录下的独立文件夹，之后可以在设置中更改。" : folder;
        FolderNotice.IsOpen = SectionSwitch.SelectedIndex == 0 && DownloadFolder() is null && _pending.Count > 0;
        OpenFolderItem.IsEnabled = DownloadFolder() is not null;
        UpdateNotices();
    }

    // Each view shows only its own notices: the claim's progress and the library's errors stay out of the web view, where
    // a running claim is only a dot on the library item. An empty notice area takes no room.
    private void UpdateNotices()
    {
        var web = SectionSwitch.SelectedIndex == 1;
        foreach (var bar in new[] { FolderNotice, PageError, LoginNotice, WebError })
            bar.Visibility = bar.IsOpen ? Visibility.Visible : Visibility.Collapsed;
        Notices.Visibility = !web && (ClaimPanel.Visibility == Visibility.Visible || FolderNotice.IsOpen || PageError.IsOpen)
            ? Visibility.Visible : Visibility.Collapsed;
        WebNotices.Visibility = web && (LoginNotice.IsOpen || WebError.IsOpen) ? Visibility.Visible : Visibility.Collapsed;
        var claiming = web && _claimCancel is not null;
        ClaimBadge.Visibility = claiming ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(LibraryTab, claiming ? "资产库（一键入库进行中）" : "资产库");
    }

    private void Notice_Closed(InfoBar sender, InfoBarClosedEventArgs args) => UpdateNotices();

    // The dot sits on the library item's top right corner, as the pane's dot does on the Fab item.
    private void LibraryTab_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var corner = LibraryTab.TransformToVisual(SectionActions).TransformPoint(new Point(e.NewSize.Width, 0));
        ClaimBadge.Margin = new Thickness(corner.X - 12, corner.Y + 4, 0, 0);
    }

    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindow);
            var folderPath = Win32DialogHelper.PickFolder(hwnd, commitButtonText: "Fab_ChooseFolder".GetLocalized());
            if (string.IsNullOrWhiteSpace(folderPath))
                return;
            SettingsService.Set(SettingsService.FabDownloadDirectoryKey, folderPath);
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

    private void ShowError(string title, string message) => Show(PageError, title, message);

    private void ShowWebError(string title, string message) => Show(WebError, title, message);

    private void Show(InfoBar bar, string title, string message)
    {
        bar.Title = title;
        bar.Message = message;
        bar.IsOpen = true;
        UpdateNotices();
    }

    private void ClearError()
    {
        PageError.IsOpen = false;
        UpdateNotices();
    }

    // The reason itself, never a bare "check the network": requests log their address and status on the way.
    private static string Describe(Exception ex) => ex switch
    {
        FabFailure => ex.Message,
        IOException or UnauthorizedAccessException => $"无法保存 Fab 文件：{ex.Message}",
        HttpRequestException http => $"网络请求失败：{FabHttp.Reason(http)}。",
        TimeoutException => "请求超时。",
        _ => $"出现了没有预料到的错误（{ex.GetType().Name}：{ex.Message}），详情已写入日志。"
    };

    private void UpdateActivity()
    {
        DownloadCount = _jobs.Count;
        IsClaiming = _claimCancel is not null;
        ActivityChanged?.Invoke(DownloadCount > 0 || IsClaiming);
    }
}
