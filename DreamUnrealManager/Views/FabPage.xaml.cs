using System.Diagnostics;
using DreamUnrealManager.Contracts.Services;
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
    private CancellationTokenSource? _operation;
    private string? _folder;
    private string? _output;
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
            Status.Text = _endpoints is null ? "下载服务不可用。"
                : FabConnection.Session.AccessToken is null ? "请登录下载服务。" : "已登录，可刷新授权资产库。";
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
        Status.Text = _operation is null ? "已退出本应用的下载会话。" : "正在停止任务并退出本应用的下载会话…";
        UpdateControls();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RunAsync("正在读取授权资产库…", LoadLibraryAsync);

    private async Task LoadLibraryAsync(CancellationToken token)
    {
        ClearLibrary();
        Status.Text = "正在读取授权资产库…";
        _download ??= new FabDownloadService(_endpoints!.Manifest, FabConnection.Client);
        var assets = await _download.GetLibraryAsync(RequireAccess(), token);
        token.ThrowIfCancellationRequested();
        AssetPicker.ItemsSource = assets;
        Status.Text = assets.Length == 0 ? "当前账号的授权资产库为空。" : $"可下载的资产共 {assets.Length} 项。请选择资产。";
    }

    private async void Asset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (VersionPicker is null || _operation is not null || _download is null)
            return;
        VersionPicker.ItemsSource = null;
        if (AssetPicker.SelectedItem is not FabAsset asset)
        {
            UpdateControls();
            return;
        }
        await RunAsync("正在读取可下载的 UE 版本…", async token =>
        {
            var versions = await _download.GetVersionsAsync(asset.Id, RequireAccess(), token);
            token.ThrowIfCancellationRequested();
            VersionPicker.ItemsSource = versions;
            VersionPicker.SelectedIndex = versions.Length == 1 ? 0 : -1;
            Status.Text = versions.Length == 0 ? "这个资产没有可下载的 UE 版本。" : "请选择 UE 版本。";
        });
    }

    private void Version_Changed(object sender, SelectionChangedEventArgs e) => UpdateControls();

    private void OpenSettings_Click(object sender, RoutedEventArgs e) =>
        App.GetService<INavigationService>().NavigateTo(typeof(SettingsViewModel).FullName!);

    private void ReadDownloadFolder()
    {
        var folder = SettingsService.Get<string?>(SettingsService.FabDownloadDirectoryKey);
        _folder = string.IsNullOrWhiteSpace(folder) ? null : folder;
        FolderLabel.Text = _folder ?? "Fab_FolderNotSet".GetLocalized();
    }

    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        ReadDownloadFolder();
        UpdateControls();
        if (_download is not { } download || _folder is not { } folder || AssetPicker.SelectedItem is not FabAsset asset
            || VersionPicker.SelectedItem is not string version)
            return;
        _output = null;
        DownloadProgress.Value = 0;
        DownloadProgress.IsIndeterminate = true;
        await RunAsync("正在读取版本清单…", async token =>
        {
            var progress = new Progress<FabProgress>(update =>
            {
                if (_operation?.Token != token || token.IsCancellationRequested || _output is not null)
                    return;
                DownloadProgress.IsIndeterminate = update.Saving;
                DownloadProgress.Value = update.Total == 0 ? 0 : 100.0 * update.Received / update.Total;
                Status.Text = update.Saving ? "文件校验通过，正在保存 TAR…"
                    : $"正在下载并校验 {ByteSizeFormatter.Format(update.Received)} / {ByteSizeFormatter.Format(update.Total)}";
            });
            var access = RequireAccess();
            var output = await Task.Run(() => download.DownloadAsync(asset.Id, version, access, folder, progress, token), token);
            _output = output.Path;
            DownloadProgress.Value = 100;
            Status.Text = (output.CleanupSucceeded ? "已保存 " : "已保存，暂存目录清理失败。输出 ") + output.Path;
        });
    }

    private void Cancel_Click(object sender, RoutedEventArgs e)
    {
        _operation?.Cancel();
        Status.Text = "正在取消…";
        UpdateControls();
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_output is not { } output)
            return;
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(Path.GetDirectoryName(output)!);
            if (await Windows.System.Launcher.LaunchFolderAsync(folder))
                return;
        }
        catch { }
        Status.Text = "无法打开目录。已保存 " + output;
    }

    private async Task RunAsync(string status, Func<CancellationToken, Task> action)
    {
        if (_operation is not null)
            return;
        using var operation = new CancellationTokenSource();
        _operation = operation;
        _signedOut = false;
        Status.Text = status;
        UpdateControls();
        try { await action(operation.Token); }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            Status.Text = _signedOut ? "任务已取消，已退出本应用的下载会话。" : "任务已取消。";
        }
        catch (FabFailure failure)
        {
            if (failure.Expired)
            {
                FabConnection.Session.SignOut();
                ClearLibrary();
            }
            Status.Text = failure.Message;
        }
        catch
        {
            Status.Text = "操作失败。请检查设置、网络或保存目录后重试。";
        }
        finally
        {
            _operation = null;
            DownloadProgress.IsIndeterminate = false;
            if (_output is null)
                DownloadProgress.Value = 0;
            UpdateControls();
        }
    }

    private static string RequireAccess() => FabConnection.Session.AccessToken
        ?? throw new FabFailure("下载会话已过期，请重新登录。", expired: true);

    private void ClearLibrary()
    {
        AssetPicker.ItemsSource = null;
        VersionPicker.ItemsSource = null;
    }

    private void UpdateControls()
    {
        if (OpenButton is null)
            return;
        var idle = _operation is null;
        var signedIn = FabConnection.Session.AccessToken is not null;
        var ready = idle && signedIn && _endpoints is not null;
        LoginButton.IsEnabled = idle && !signedIn && _endpoints is not null;
        LogoutButton.IsEnabled = signedIn;
        RefreshButton.IsEnabled = ready;
        AssetPicker.IsEnabled = ready;
        VersionPicker.IsEnabled = ready && AssetPicker.SelectedItem is FabAsset;
        FolderButton.IsEnabled = idle;
        DownloadButton.IsEnabled = ready && _folder is not null && VersionPicker.SelectedItem is string;
        CancelButton.IsEnabled = _operation is { IsCancellationRequested: false };
        OpenButton.IsEnabled = idle && _output is not null;
    }
}
