using System.Diagnostics;
using DreamUnrealManager.Helpers;
using DreamUnrealManager.Models;
using DreamUnrealManager.Services;
using DreamUnrealManager.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;

namespace DreamUnrealManager.Views;

public sealed partial class FabPage : Page
{
    private readonly FabEndpoints? _endpoints = FabConnection.Endpoints;
    private FabDownloadService? _download;
    private FabLibraryCard[]? _library;
    private FabLibraryCard? _selectedCard;
    private int _visibleCount;
    private CancellationTokenSource? _operation;
    private string? _folder;
    private bool _folderExists;
    private FabLibraryCard? _operationCard;
    private bool _signedOut;

    public FabPage()
    {
        InitializeComponent();
        NavigationCacheMode = NavigationCacheMode.Required;
        Loaded += (_, _) =>
        {
            ReadDownloadFolder();
            ServiceLabel.Text = _endpoints is null
                ? "此版本的下载清单服务或 OAuth 尚未配置。"
                : $"清单服务 {_endpoints.Manifest.Authority}  ·  OAuth {_endpoints.Authorize.Authority}";
            if (_operation is null)
            {
                if (FabConnection.Session.AccessToken is null)
                {
                    ClearLibrary();
                    LibraryStatus.Text = _endpoints is null ? "下载服务不可用。" : "请登录下载服务。";
                }
                else if (_library is null)
                    LibraryStatus.Text = "已登录，可刷新授权资产库。";
            }
            UpdateControls();
        };
        Unloaded += (_, _) =>
        {
            _operation?.Cancel();
            _promotionOperation?.Cancel();
        };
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

    private async void Login_Click(object sender, RoutedEventArgs e)
    {
        if (_endpoints is null)
            return;
        await RunAsync("请在打开的系统浏览器中授权…", async token =>
        {
            var oauth = new FabOAuth(_endpoints, FabConnection.Client);
            var result = await oauth.SignInAsync(FabOAuthOptions.ForBuild, OpenBrowserAsync, token);
            token.ThrowIfCancellationRequested();
            FabConnection.Session.SignIn(result.Token, result.Expires);
            await LoadLibraryAsync(token);
        });
    }

    private static Task OpenBrowserAsync(Uri uri)
    {
        using var browser = Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return Task.CompletedTask;
    }

    private void Logout_Click(object sender, RoutedEventArgs e)
    {
        _signedOut = true;
        FabConnection.Session.SignOut();
        _operation?.Cancel();
        ClearLibrary();
        LibraryStatus.Text = _operation is null ? "已退出本应用的下载会话。" : "正在停止任务并退出本应用的下载会话…";
        UpdateControls();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync("正在读取授权资产库…", LoadLibraryAsync);

    private async Task LoadLibraryAsync(CancellationToken token)
    {
        ClearLibrary();
        LibraryStatus.Text = "正在读取授权资产库…";
        _download ??= new FabDownloadService(_endpoints!.Manifest, FabConnection.Client);
        var assets = await _download.GetLibraryAsync(RequireAccess(), token);
        token.ThrowIfCancellationRequested();
        _library = assets.Select(asset => new FabLibraryCard(asset)).ToArray();
        ApplyAssetSearch();
        LibraryStatus.Text = assets.Length == 0 ? "当前账号的授权资产库为空。" : "选择资产后查看可下载的 UE 版本。";
    }

    private void Search_Changed(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs e) => ApplyAssetSearch();

    private void ApplyAssetSearch()
    {
        if (AssetRepeater is null)
            return;
        var query = AssetSearch.Text.Trim();
        var visible = (_library ?? []).Where(card => card.Matches(query)).ToArray();
        if (_selectedCard is { } selected && !visible.Contains(selected))
        {
            selected.IsExpanded = false;
            _selectedCard = null;
        }
        _visibleCount = visible.Length;
        AssetRepeater.ItemsSource = visible;
        ResultCount.Text = $"{_visibleCount} / {_library?.Length ?? 0} 项";
        LibraryScroll.ChangeView(null, 0, null, true);
        UpdateControls();
    }

    private async void Asset_Click(object sender, RoutedEventArgs e)
    {
        if (_operation is not null || _download is null || sender is not FrameworkElement { DataContext: FabLibraryCard card })
            return;
        if (_selectedCard is { } previous)
            previous.IsExpanded = false;
        if (ReferenceEquals(_selectedCard, card))
        {
            _selectedCard = null;
            return;
        }
        _selectedCard = card;
        card.SelectedVersion = null;
        card.Versions = [];
        card.IsExpanded = true;
        await RunAsync("正在读取可下载的 UE 版本…", async token =>
        {
            var versions = await _download.GetVersionsAsync(card.Id, RequireAccess(), token);
            token.ThrowIfCancellationRequested();
            card.Versions = versions;
            card.SelectedVersion = versions.Length == 1 ? versions[0] : null;
            card.Status = versions.Length == 0 ? "这个资产没有可下载的 UE 版本。"
                : _folderExists ? "请选择 UE 版本。" : "请在设置中选择 Fab 下载目录。";
        }, card);
    }

    private void ReadDownloadFolder()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        _folder = string.IsNullOrWhiteSpace(folder) ? null : folder;
        _folderExists = Directory.Exists(_folder);
        FolderLabel.Text = _folder is null ? "Fab_FolderNotSet".GetLocalized()
            : _folderExists ? _folder : $"{_folder}（目录不存在）";
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        ReadDownloadFolder();
        UpdateControls();
        if (_operation is not null || _download is not { } download || _folder is not { } folder
            || sender is not FrameworkElement { DataContext: FabLibraryCard card } || !ReferenceEquals(_selectedCard, card)
            || !card.CanDownload || card.SelectedVersion is not string version)
            return;
        card.ProgressValue = 0;
        card.IsIndeterminate = card.IsDownloading = true;
        await RunAsync("正在读取版本清单…", async token =>
        {
            var progress = new Progress<FabProgress>(update =>
            {
                if (_operation?.Token != token || token.IsCancellationRequested || !card.IsDownloading)
                    return;
                card.IsIndeterminate = update.Saving;
                card.ProgressValue = update.Total == 0 ? 0 : 100.0 * update.Received / update.Total;
                card.Status = update.Saving ? "文件校验通过，正在保存 TAR…"
                    : $"正在下载并校验 {ByteSizeFormatter.Format(update.Received)} / {ByteSizeFormatter.Format(update.Total)}";
            });
            var access = RequireAccess();
            var output = await Task.Run(() => download.DownloadAsync(card.Id, version, access, folder, progress, token), token);
            card.IsDownloading = false;
            card.Status = (output.CleanupSucceeded ? "已保存 " : "已保存，暂存目录清理失败。输出 ") + Path.GetFileName(output.Path);
        }, card);
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        SetStatus("正在取消…", _operationCard);
        UpdateControls();
    }

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        ReadDownloadFolder();
        UpdateControls();
        if (!_folderExists || _folder is not { } path)
            return;
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(path);
            if (await Windows.System.Launcher.LaunchFolderAsync(folder))
                return;
        }
        catch { }
        SetStatus("无法打开下载目录。", _selectedCard);
    }

    private void SetStatus(string status, FabLibraryCard? card)
    {
        if (card is null)
            LibraryStatus.Text = status;
        else
            card.Status = status;
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task> action, FabLibraryCard? card = null)
    {
        if (_operation is not null)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _operationCard = card;
        _signedOut = false;
        SetStatus(status, card);
        UpdateControls();
        try { await action(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            SetStatus(_signedOut ? "任务已取消，已退出本应用的下载会话。" : "任务已取消。", _signedOut ? null : card);
        }
        catch (FabFailure failure)
        {
            if (failure.Expired)
            {
                FabConnection.Session.SignOut();
                ClearLibrary();
            }
            SetStatus(failure.Message, failure.Expired ? null : card);
        }
        catch
        {
            SetStatus("操作失败。请检查设置、网络或保存目录后重试。", card);
        }
        finally
        {
            _operation = null;
            _operationCard = null;
            if (card is not null)
                card.IsDownloading = false;
            UpdateControls();
        }
    }

    private static string RequireAccess() => FabConnection.Session.AccessToken
        ?? throw new FabFailure("下载会话已过期，请重新登录。", expired: true);

    private void ClearLibrary()
    {
        _library = null;
        ApplyAssetSearch();
    }

    private void UpdateControls()
    {
        if (FolderOpenButton is null)
            return;
        var idle = _operation is null;
        var signedIn = FabConnection.Session.AccessToken is not null;
        if (!signedIn && _library is not null)
        {
            LibraryStatus.Text = "下载会话已过期，请重新登录。";
            ClearLibrary();
            return;
        }
        var ready = idle && signedIn && _endpoints is not null;
        AccountLabel.Text = signedIn ? "已登录" : "未登录";
        LoginButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.IsEnabled = idle && !signedIn && _endpoints is not null;
        LogoutButton.IsEnabled = signedIn;
        RefreshButton.IsEnabled = ready;
        AssetSearch.IsEnabled = ready && _library is { Length: > 0 };
        foreach (var card in _library ?? [])
        {
            card.IsEnabled = ready;
            card.HasFolder = _folderExists;
            card.CanCancel = ReferenceEquals(card, _operationCard) && _operation is { IsCancellationRequested: false };
        }

        var loading = !idle && _library is null && !_signedOut && _operation is { IsCancellationRequested: false };
        EmptyState.Visibility = _visibleCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyIcon.Visibility = loading ? Visibility.Collapsed : Visibility.Visible;
        LibraryLoading.Visibility = loading ? Visibility.Visible : Visibility.Collapsed;
        LibraryLoading.IsActive = loading;
        EmptyMessage.Text = _endpoints is null ? "下载服务尚未配置"
            : loading ? signedIn ? "正在读取授权资产库…" : "正在等待浏览器授权…"
            : !signedIn ? "登录后查看授权资产库"
            : _library is null ? "请刷新授权资产库"
            : _library.Length == 0 ? "授权资产库为空" : "没有匹配的资产";

        FolderOpenButton.IsEnabled = _folderExists;
        CancelLoginButton.Visibility = _operationCard is null && _operation is { IsCancellationRequested: false }
            ? Visibility.Visible : Visibility.Collapsed;
    }
}
