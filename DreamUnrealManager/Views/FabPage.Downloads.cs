using System.Diagnostics;
using System.Text.Json;
using DreamUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Storage;

namespace DreamUnrealManager.Views;

public sealed partial class FabPage
{
    private readonly FabAuthSession _fabSession = new();
    private readonly FabOAuthClient _fabOAuth = new();
    private FabDownloadService? _fabService;
    private FabLibraryAsset[] _fabAssets = [];
    private CancellationTokenSource? _fabOperation;
    private string? _fabResult;

    private FabDownloadService FabService => _fabService ??= new FabDownloadService(_fabSession);

    private async void FabLogin_Click(object sender, RoutedEventArgs e) => await RunFabAsync(async token =>
    {
        FabDownloadStatus.Text = "正在复用 Epic 网页会话连接下载账号…";
        var code = await ReadFabLoginCodeAsync(token);
        _fabSession.SignIn(await _fabOAuth.ExchangeAsync(code, token));
        _fabAssets = [];
        FilterFabLibrary();
        await ReadFabLibraryAsync(token);
    });

    private void FabLogout_Click(object sender, RoutedEventArgs e)
    {
        _fabSession.SignOut();
        _fabAssets = [];
        FilterFabLibrary();
        FabDownloadError.IsOpen = false;
        FabDownloadStatus.Text = "已断开下载账号，网页登录会话仍可复用。";
        UpdateFabControls();
    }

    private async void FabRefresh_Click(object sender, RoutedEventArgs e) => await RunFabAsync(ReadFabLibraryAsync);

    private async Task ReadFabLibraryAsync(CancellationToken token)
    {
        FabDownloadStatus.Text = "正在读取 Fab 资产库…";
        var assets = await FabService.GetLibraryAsync(token);
        token.ThrowIfCancellationRequested();
        _fabAssets = assets;
        FilterFabLibrary();
        FabDownloadStatus.Text = $"已读取 {_fabAssets.Length} 件资产。选择资产和 UE 版本后下载。";
    }

    private void FabSearch_Changed(object sender, TextChangedEventArgs e) => FilterFabLibrary();

    private void FilterFabLibrary()
    {
        if (FabAssetList is null) return;
        var search = FabSearchBox.Text.Trim();
        FabAssetList.ItemsSource = _fabAssets.Where(asset => asset.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
            || asset.Seller.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
    }

    private void FabAsset_Changed(object sender, SelectionChangedEventArgs e)
    {
        var asset = FabAssetList.SelectedItem as FabLibraryAsset;
        FabVersionPicker.ItemsSource = asset?.Versions;
        FabVersionPicker.SelectedIndex = asset?.Versions.Length > 0 ? 0 : -1;
        FabSelectionLabel.Text = asset is null ? "选择资产后，再选择 Fab 提供的 UE 版本。"
            : asset.Versions.Length == 0 ? $"{asset.Title}：Fab 没有返回可下载的 UE 版本。" : asset.Title;
        UpdateFabControls();
    }

    private void FabVersion_Changed(object sender, SelectionChangedEventArgs e) => UpdateFabControls();

    private async void FabDownload_Click(object sender, RoutedEventArgs e)
    {
        if (FabAssetList.SelectedItem is not FabLibraryAsset asset || FabVersionPicker.SelectedItem is not FabProjectVersion version)
            return;
        if (UpdateDownloadFolder() is not { } folder)
        {
            FabDownloadError.Message = "请先在设置中选择有效的 Fab 下载目录。";
            FabDownloadError.IsOpen = true;
            return;
        }
        await RunFabAsync(async token =>
        {
            FabDownloadStatus.Text = $"正在获取 {asset.Title} 的下载信息…";
            FabDownloadProgressBar.Visibility = Visibility.Visible;
            FabDownloadProgressBar.IsIndeterminate = true;
            _fabResult = null;
            var operation = _fabOperation;
            var descriptor = await FabService.GetManifestDescriptorAsync(asset, version, token);
            FabDownloadStatus.Text = "正在下载并校验 Fab 清单与分块…";
            var downloadTimer = Stopwatch.StartNew();
            var monitor = new FabDownloadMonitor();
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(250);
            timer.Tick += (_, _) =>
            {
                if (_fabOperation != operation || operation!.IsCancellationRequested || monitor.TotalBytes == 0) return;
                FabDownloadProgressBar.IsIndeterminate = false;
                FabDownloadProgressBar.Value = (double)monitor.WrittenBytes / monitor.TotalBytes * 100;
                var speed = monitor.ReceivedBytes / Math.Max(downloadTimer.Elapsed.TotalSeconds, 0.001) / 1048576.0;
                FabDownloadStatus.Text = $"{FabDownloadProgressBar.Value:F1}% · 文件 {monitor.FilesDone}/{monitor.FileCount} · 平均下载 {speed:F1} MiB/s";
            };
            timer.Start();
            try { _fabResult = await new FabAssetDownloader().DownloadAsync(descriptor, folder, asset.Title, version.ArtifactId, monitor, token); }
            finally { timer.Stop(); }
            FabDownloadProgressBar.IsIndeterminate = false;
            FabDownloadProgressBar.Value = 100;
            FabDownloadStatus.Text = $"下载完成，文件校验通过。\n{_fabResult}";
        });
    }

    private void FabCancel_Click(object sender, RoutedEventArgs e)
    {
        _fabOperation?.Cancel();
        FabCancelButton.IsEnabled = false;
        FabDownloadStatus.Text = "正在取消并清理临时文件…";
    }

    private async void FabResult_Click(object sender, RoutedEventArgs e)
    {
        if (_fabResult is not { } path) return;
        try
        {
            var folder = await StorageFolder.GetFolderFromPathAsync(path);
            if (!await Windows.System.Launcher.LaunchFolderAsync(folder)) throw new IOException();
        }
        catch
        {
            FabDownloadError.Message = "无法打开下载结果目录。";
            FabDownloadError.IsOpen = true;
        }
    }

    private async Task RunFabAsync(Func<CancellationToken, Task> action)
    {
        if (_fabOperation is not null) return;
        using var operation = new CancellationTokenSource();
        _fabOperation = operation;
        FabDownloadError.IsOpen = false;
        UpdateFabControls();
        try { await action(operation.Token); }
        catch (OperationCanceledException)
        {
            FabDownloadStatus.Text = "已取消，临时下载已清理。";
        }
        catch (Exception ex)
        {
            if (ex is FabFailure { Expired: true })
            {
                _fabSession.SignOut();
                _fabAssets = [];
                FilterFabLibrary();
            }
            FabDownloadError.Message = ex is FabFailure ? ex.Message : ex is IOException or UnauthorizedAccessException
                ? "无法保存 Fab 文件，请检查下载目录权限和剩余空间。" : "Fab 操作未完成，请检查网络后重试。";
            FabDownloadError.IsOpen = true;
            FabDownloadStatus.Text = "操作未完成。";
        }
        finally
        {
            _fabOperation = null;
            FabDownloadProgressBar.IsIndeterminate = false;
            UpdateFabControls();
        }
    }

    private void UpdateFabControls()
    {
        if (FabLoginButton is null || FabVersionPicker is null || FabDownloadButton is null) return;
        var idle = _fabOperation is null;
        var signedIn = _fabSession.IsSignedIn;
        FabLoginButton.IsEnabled = idle;
        FabLogoutButton.IsEnabled = idle && signedIn;
        FabRefreshButton.IsEnabled = idle && signedIn;
        FabCancelButton.IsEnabled = !idle && !_fabOperation!.IsCancellationRequested;
        FabAssetList.IsEnabled = idle;
        FabSearchBox.IsEnabled = idle;
        FabVersionPicker.IsEnabled = idle && FabAssetList.SelectedItem is FabLibraryAsset { Versions.Length: > 0 };
        FabDownloadButton.IsEnabled = idle && signedIn && FabVersionPicker.SelectedItem is FabProjectVersion;
        FabResultButton.IsEnabled = idle && Directory.Exists(_fabResult);
        FabAccountLabel.Text = signedIn ? $"当前下载账号：{_fabSession.DisplayName} · {_fabAssets.Length} 件资产"
            : "尚未连接下载账号。可复用“Fab 网页”中的 Epic 登录。";
    }

    private async Task<string> ReadFabLoginCodeAsync(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        var webView = new WebView2 { MinWidth = 280, Width = Math.Max(280, Math.Min(760, XamlRoot.Size.Width - 96)),
            Height = Math.Max(240, Math.Min(500, XamlRoot.Size.Height - 180)) };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "登录 Epic", Content = webView, CloseButtonText = "取消" };
        dialog.Resources["ContentDialogMaxWidth"] = 900d;
        var code = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        webView.Loaded += (_, _) => ready.TrySetResult();
        dialog.Closed += (_, _) => timeout.Cancel();
        var closed = dialog.ShowAsync().AsTask();
        using var registration = timeout.Token.Register(() => DispatcherQueue.TryEnqueue(() => dialog.Hide()));
        CoreWebView2? web = null;
        ulong navigation = 0;
        void Starting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args) => navigation = args.NavigationId;
        async void Completed(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (!args.IsSuccess || args.NavigationId != navigation || !IsRedirect(sender.Source)) return;
            try
            {
                var text = JsonSerializer.Deserialize<string>(await sender.ExecuteScriptAsync(
                    "(() => { const text = document.body?.textContent || ''; return text.length <= 16384 ? text : ''; })()"));
                if (args.NavigationId != navigation || !IsRedirect(sender.Source) || string.IsNullOrEmpty(text)) return;
                using var response = JsonDocument.Parse(text);
                code.TrySetResult(FabOAuthClient.ParseAuthorizationCode(response.RootElement));
            }
            catch (JsonException) { }
            catch (FabFailure ex) { code.TrySetException(ex); }
            catch (Exception) { code.TrySetException(new FabFailure("无法读取 Epic 登录响应，请重试。")); }
        }
        try
        {
            await ready.Task.WaitAsync(timeout.Token);
            await FabWebView.EnsureCoreWebView2Async().AsTask(timeout.Token).WaitAsync(TimeSpan.FromSeconds(30), timeout.Token);
            var shared = FabWebView.CoreWebView2;
            var options = shared.Environment.CreateCoreWebView2ControllerOptions();
            options.ProfileName = shared.Profile.ProfileName;
            options.IsInPrivateModeEnabled = shared.Profile.IsInPrivateModeEnabled;
            await webView.EnsureCoreWebView2Async(shared.Environment, options).AsTask(timeout.Token).WaitAsync(TimeSpan.FromSeconds(30), timeout.Token);
            web = webView.CoreWebView2;
            web.NavigationStarting += Starting;
            web.NavigationCompleted += Completed;
            web.Navigate(FabOAuthClient.CreateLoginRequest().LoginUri.AbsoluteUri);
            var done = await Task.WhenAny(code.Task, closed);
            if (done != code.Task) throw new OperationCanceledException();
            timeout.Token.ThrowIfCancellationRequested();
            return await code.Task;
        }
        finally
        {
            if (web is not null)
            {
                web.NavigationStarting -= Starting;
                web.NavigationCompleted -= Completed;
            }
            dialog.Hide();
            await closed;
            webView.Close();
        }

        static bool IsRedirect(string source) => Uri.TryCreate(source, UriKind.Absolute, out var uri)
            && FabOAuthClient.IsRedirectDocument(uri);
    }
}
