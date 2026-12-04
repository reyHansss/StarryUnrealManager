using StarryUnrealManager.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace StarryUnrealManager.Views;

public sealed record FabClaimRow(string Uid, string Title, string Detail, bool IsAdded, bool NeedsWeb, bool IsFailed)
{
    public bool HasPage => Uid.Length > 0;

    // Screen readers name a list row after its item.
    public override string ToString() => Title;
}

// One-click claim: one button, a progress line, and the claimed listings afterwards. It runs in a hidden Fab page, keeps
// going on other pages, and refreshes the library when something was added.
public sealed partial class FabPage
{
    private FabClaimRun? _claim;
    private FabClaimSource _claimSource;
    // What this "all free" run reads, shown in its title: a full scan (maybe continuing an earlier one) or new listings.
    private string _claimScan = "";
    private CancellationTokenSource? _claimCancel;
    private FabClaimSource? _claimAfterLogin;
    private DispatcherQueueTimer? _claimTimer;
    private string _claimEnd = "";
    private string _claimStatus = "";
    // What the main button claims: picked in its menu, kept in the settings, limited-time free by default.
    private FabClaimSource _claimChoice =
        SettingsService.Get(SettingsService.FabClaimSourceKey, nameof(FabClaimSource.LimitedTimeFree)) == nameof(FabClaimSource.AllFree)
            ? FabClaimSource.AllFree : FabClaimSource.LimitedTimeFree;

    // The only way a claim starts, besides continuing the one that stopped for a login.
    private void ClaimButton_Click(SplitButton sender, SplitButtonClickEventArgs args) => _ = ClaimAsync(_claimChoice);

    // The menu only switches the source; the main button starts the claim.
    private void ClaimSource_Click(object sender, RoutedEventArgs e)
    {
        _claimChoice = ReferenceEquals(sender, ClaimAllItem) ? FabClaimSource.AllFree : FabClaimSource.LimitedTimeFree;
        try
        {
            SettingsService.Set(SettingsService.FabClaimSourceKey, _claimChoice.ToString());
        }
        catch (Exception ex)
        {
            AppLogService.Error("保存一键入库来源失败", ex, "Fab");
        }
        ShowClaimChoice();
    }

    // The button names its source; with only the icon left on a narrow toolbar, the tooltip does.
    private void ShowClaimChoice()
    {
        var limited = _claimChoice == FabClaimSource.LimitedTimeFree;
        ClaimLimitedItem.IsChecked = limited;
        ClaimAllItem.IsChecked = !limited;
        ClaimButtonText.Text = limited ? "一键入库 · 当期限免" : "一键入库 · 全部免费";
        var name = limited ? ClaimButtonText.Text : "一键入库 · 全部免费（UE 和 Quixel）";
        ToolTipService.SetToolTip(ClaimButton, name);
        AutomationProperties.SetName(ClaimButton, name);
    }

    private async Task ClaimAsync(FabClaimSource source)
    {
        if (_claimCancel is not null)
            return;
        var cancel = _claimCancel = new CancellationTokenSource();
        _claimAfterLogin = null;
        _claimSource = source;
        _claim = null;
        var mode = FabScanStore.Mode;
        var resumed = source == FabClaimSource.AllFree && mode == FabScanMode.Full ? FabScanStore.Load() : null;
        var progress = mode == FabScanMode.Full ? resumed ?? new FabScanProgress { StartedAt = DateTimeOffset.UtcNow } : null;
        _claimScan = source != FabClaimSource.AllFree ? ""
            : mode == FabScanMode.NewOnly ? "只扫新上架" : resumed is null ? "完整扫描" : "完整扫描（接着上次的位置）";
        _claimEnd = "";
        _claimStatus = "正在打开 Fab 网页…";
        ClaimResultsButton.IsChecked = false;
        if (_claimTimer is null)
        {
            _claimTimer = DispatcherQueue.CreateTimer();
            _claimTimer.Interval = TimeSpan.FromSeconds(1);
            _claimTimer.Tick += (_, _) => UpdateClaim();
        }
        _claimTimer.Start();
        UpdateActivity();
        UpdateAccount();
        UpdateClaim();
        var address = new Uri(source == FabClaimSource.LimitedTimeFree ? FabPromotion.Url(FabPromotion.Path) : FabWebSession.FabHome);
        try
        {
            using var page = await FabWebSession.OpenFabPageAsync(address, cancel.Token);
            var run = _claim = new FabClaimRun(page, checkout: new FabCheckoutPage(page.Web));
            run.Changed += UpdateClaim;
            try
            {
                await run.EnsureSignedInAsync(cancel.Token);
            }
            catch (FabFailure ex) when (ex.Expired)
            {
                // Fab keeps its own session; with Epic still signed in, Fab's sign-in finishes in the hidden page.
                _claimStatus = "正在登录 Fab…";
                UpdateClaim();
                if (!await FabWebSession.SignInToFabAndWaitAsync(page.Web, cancel.Token) || !await page.NavigateAsync(address, cancel.Token))
                    throw;
                await run.EnsureSignedInAsync(cancel.Token);
            }
            _claimStatus = "";
            if (source == FabClaimSource.LimitedTimeFree)
            {
                var promotion = await FabWebSession.ReadPromotionAsync(page.Web, cancel.Token)
                    ?? throw new FabFailure("没有读到当期限免名单，请稍后重试。");
                await run.ClaimAsync(promotion.Items.Select(item => item.Id.ToString("D")), cancel.Token);
            }
            else
            {
                // Each finished page is saved, so a stop, a rate limit or a closed app continues there next time;
                // a complete scan clears it and the next full scan starts from the newest listings again.
                await run.ScanAllFreeAsync(mode, progress, FabScanStore.Save, cancel.Token);
                if (progress is { Complete: true })
                    FabScanStore.Delete();
            }
            _claimEnd = "完成";
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            _claimEnd = "已停止";
            _claimStatus = "";
        }
        catch (FabFailure ex) when (ex.Expired)
        {
            // Same login entry as the library; the claim starts again once the login is through.
            _claimEnd = "登录后继续";
            _claimStatus = "在 Epic 官方页面登录后，入库会自动继续。";
            _claimAfterLogin = source;
            BeginLogin(force: true);
        }
        catch (Exception ex)
        {
            AppLogService.Error("一键入库没有完成", ex, "Fab");
            _claimEnd = Describe(ex);
            _claimStatus = "";
        }
        finally
        {
            _claimCancel = null;
            cancel.Dispose();
            _claimTimer.Stop();
            UpdateActivity();
            UpdateAccount();
            // Listings that still need the web page, or failed, are shown at once.
            if (_claim is { } finished && finished.NeedsWeb + finished.Failed > 0)
                ClaimResultsButton.IsChecked = true;
            UpdateClaim();
        }
        if (_claim is { Added: > 0 })
            await RefreshLibraryAsync();
    }

    private void UpdateClaim()
    {
        var running = _claimCancel is not null;
        var visible = running || _claimEnd.Length > 0;
        ClaimPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        ClaimButton.IsEnabled = !running;
        UpdateNotices();
        if (!visible)
            return;
        var source = _claimSource == FabClaimSource.LimitedTimeFree ? "当期限免" : $"全部免费 · {_claimScan}";
        ClaimRing.IsActive = running;
        ClaimRing.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        ClaimDoneIcon.Visibility = !running && _claimEnd == "完成" ? Visibility.Visible : Visibility.Collapsed;
        ClaimTitle.Text = running ? $"一键入库 · {source}" : _claimEnd == "完成" ? $"一键入库完成 · {source}" : $"一键入库 · {source} · {_claimEnd}";
        if (_claim is not { } run || _claimStatus.Length > 0)
        {
            ClaimCounts.Text = _claimStatus;
        }
        else
        {
            var parts = new List<string> { $"已入库 {run.Added}", $"已拥有 {run.Owned}", $"失败 {run.Failed}" };
            if (run.NeedsWeb > 0)
                parts.Add($"需在网页处理 {run.NeedsWeb}");
            if (running && run.Position.Length > 0)
                parts.Add($"正在读 {run.Position}");
            if (running && run.RateLimitWait > TimeSpan.Zero)
                parts.Add($"Fab 限流，{Math.Ceiling(run.RateLimitWait.TotalSeconds):F0} 秒后继续");
            ClaimCounts.Text = string.Join(" · ", parts);
        }
        ClaimStopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        ClaimCloseButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
        var items = _claim?.Items ?? [];
        ClaimResultsButton.Visibility = items.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var showResults = ClaimResultsButton.IsChecked == true && items.Count > 0;
        ClaimResults.Visibility = showResults ? Visibility.Visible : Visibility.Collapsed;
        if (showResults && (ClaimResults.ItemsSource as IReadOnlyCollection<FabClaimRow>)?.Count != items.Count)
            // Listings that need the web page first, then what was added, then failures.
            ClaimResults.ItemsSource = items.OrderBy(item => item.Outcome switch
                {
                    FabClaimOutcome.NeedsWeb => 0,
                    FabClaimOutcome.Added => 1,
                    _ => 2
                })
                .Select(item => new FabClaimRow(item.Uid, item.Title, item.Detail, item.Outcome == FabClaimOutcome.Added,
                    item.Outcome == FabClaimOutcome.NeedsWeb, item.Outcome == FabClaimOutcome.Failed)).ToList();
    }

    private void ClaimStop_Click(object sender, RoutedEventArgs e) => _claimCancel?.Cancel();

    private void ClaimResults_Click(object sender, RoutedEventArgs e) => UpdateClaim();

    private void ClaimClose_Click(object sender, RoutedEventArgs e)
    {
        _claim = null;
        _claimEnd = "";
        ClaimResults.ItemsSource = null;
        UpdateClaim();
    }

    private void ClaimOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string { Length: > 0 } uid)
            return;
        ShowSection(web: true, openHome: false);
        _ = OpenWebAsync(new Uri(new Uri(FabWebSession.FabHome), "listings/" + Uri.EscapeDataString(uid)));
    }
}
