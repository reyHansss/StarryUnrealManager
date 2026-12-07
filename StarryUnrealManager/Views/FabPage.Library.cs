using StarryUnrealManager.Helpers;
using StarryUnrealManager.Services;
using StarryUnrealManager.ViewModels;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace StarryUnrealManager.Views;

public sealed partial class FabPage : IFabCardHost
{
    private const double MinCardWidth = 420;
    private readonly FabAuthSession _session = new();
    private readonly FabOAuthClient _oauth = new();
    private readonly Dictionary<string, FabAssetCard> _cards = new(StringComparer.Ordinal);
    private List<FabAssetCard> _library = [];
    private List<FabAssetCard> _filtered = [];
    private FabLibraryCache? _cache;
    private FabDownloadService? _service;
    private DispatcherQueueTimer? _searchTimer;
    private int _columns = 1;
    private bool _cacheLoaded;
    private bool _connecting;
    private bool _refreshing;
    private bool _loggingIn;
    private bool _signingInToFab;
    private bool _updatingFilters;
    private (bool Wrap, bool IconsOnly)? _toolbarLayout;

    private FabDownloadService Service => _service ??= new FabDownloadService(_session, oauth: _oauth);

    // The cached library shows at once; the Epic session in the web profile is then picked up without a click.
    private async Task LoadLibraryAsync()
    {
        if (!_cacheLoaded)
        {
            _cacheLoaded = true;
            _cache = await FabLibraryCache.LoadAsync();
            if (_cache is not null)
                ApplyLibrary(_cache.Items);
            UpdateAccount();
        }
        if (RuntimeHelper.FixtureProfile is null)
            await ConnectAsync();
    }

    private async Task ConnectAsync()
    {
        if (_connecting || _loggingIn || _session.IsSignedIn)
            return;
        _connecting = true;
        UpdateAccount();
        try
        {
            if (await FabWebSession.ReadAuthorizationCodeAsync(CancellationToken.None) is { } code)
                await SignInAsync(code);
        }
        catch (Exception ex)
        {
            AppLogService.Error("连接 Fab 下载账号失败", ex, "Fab");
            ShowError("无法连接 Epic 账号", Describe(ex));
        }
        finally
        {
            _connecting = false;
            UpdateAccount();
        }
        // A download picked while connecting continues with the login.
        if (!_session.IsSignedIn && _pending.Count > 0)
            BeginLogin();
    }

    private async Task SignInAsync(string code)
    {
        var tokens = await _oauth.ExchangeAsync(code, CancellationToken.None);
        _session.SignIn(tokens);
        ClearError();
        if (_cache is { } cache && cache.AccountId != tokens.AccountId)
        {
            _cache = null;
            ApplyLibrary([]);
        }
        UpdateAccount();
        ResumePendingDownloads();
        // A claim that stopped for the login continues; its own check signs the hidden Fab page in with this Epic session.
        if (_claimAfterLogin is { } source)
        {
            _claimAfterLogin = null;
            _ = ClaimAsync(source);
        }
        if (_cache is not { IsFresh: true })
            await RefreshLibraryAsync();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshLibraryAsync();

    private async Task RefreshLibraryAsync()
    {
        if (_refreshing || !_session.IsSignedIn)
            return;
        _refreshing = true;
        UpdateAccount();
        try
        {
            var assets = await Service.GetLibraryAsync(CancellationToken.None);
            if (_session.Snapshot() is not { } tokens)
                return;
            ClearError();
            ApplyLibrary(assets);
            _cache = FabLibraryCache.Create(tokens.AccountId, tokens.DisplayName, assets);
            var cache = _cache;
            await Task.Run(() => FabLibraryCache.SaveAsync(cache));
        }
        catch (FabFailure ex) when (ex.Expired)
        {
            _session.SignOut();
            ShowError("Epic 登录已过期", $"{ex.Message} 重新登录后会自动刷新资产库。");
        }
        catch (Exception ex)
        {
            AppLogService.Error("读取 Fab 资产库失败", ex, "Fab");
            ShowError("刷新资产库失败", Describe(ex));
        }
        finally
        {
            _refreshing = false;
            UpdateAccount();
        }
    }

    private void ApplyLibrary(IReadOnlyList<FabLibraryAsset> assets)
    {
        var library = new List<FabAssetCard>(assets.Count);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var asset in assets)
        {
            if (!ids.Add(asset.Id))
                continue;
            if (_cards.TryGetValue(asset.Id, out var card))
                card.Update(asset);
            else
                _cards[asset.Id] = card = new FabAssetCard(asset, this);
            library.Add(card);
        }
        // A card that left the library is dropped, unless its download is still running.
        foreach (var id in _cards.Where(pair => !ids.Contains(pair.Key) && !pair.Value.IsBusy).Select(pair => pair.Key).ToList())
            _cards.Remove(id);
        _library = library;
        UpdateFilters();
        ApplyFilter(scrollToTop: false);
    }

    // Type and engine filters list only what the library contains; a choice survives a refresh when it still applies.
    private void UpdateFilters()
    {
        _updatingFilters = true;
        var type = (TypeFilter.SelectedItem as FilterOption)?.Value;
        var types = _library.SelectMany(card => card.Badges).Select(badge => badge.Label).Distinct()
            .OrderBy(FabCategories.Order).ThenBy(label => label, StringComparer.CurrentCulture)
            .Select(label => new FilterOption(label, label)).Prepend(new FilterOption("全部类型", null)).ToList();
        TypeFilter.ItemsSource = types;
        TypeFilter.SelectedItem = types.FirstOrDefault(option => option.Value == type) ?? types[0];
        var engine = (EngineFilter.SelectedItem as FilterOption)?.Value;
        var engines = _library.SelectMany(card => card.Engines).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(FabEngine.Order).ThenBy(version => version, StringComparer.OrdinalIgnoreCase)
            .Select(version => new FilterOption(FabEngine.Join([version]), version)).Prepend(new FilterOption("全部引擎版本", null)).ToList();
        EngineFilter.ItemsSource = engines;
        EngineFilter.SelectedItem = engines.FirstOrDefault(option => option.Value == engine) ?? engines[0];
        _updatingFilters = false;
    }

    private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (_searchTimer is null)
        {
            _searchTimer = DispatcherQueue.CreateTimer();
            _searchTimer.Interval = TimeSpan.FromMilliseconds(200);
            _searchTimer.IsRepeating = false;
            _searchTimer.Tick += (_, _) => ApplyFilter(scrollToTop: true);
        }
        _searchTimer.Start();
    }

    private void Filter_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updatingFilters)
            ApplyFilter(scrollToTop: true);
    }

    private void ApplyFilter(bool scrollToTop)
    {
        var search = SearchBox.Text.Trim();
        var type = (TypeFilter.SelectedItem as FilterOption)?.Value;
        var engine = (EngineFilter.SelectedItem as FilterOption)?.Value;
        _filtered = _library.Where(card =>
            (search.Length == 0 || card.Asset.Title.Contains(search, StringComparison.CurrentCultureIgnoreCase)
                || card.Asset.Seller.Contains(search, StringComparison.CurrentCultureIgnoreCase))
            && (type is null || card.Badges.Any(badge => badge.Label == type))
            && (engine is null || card.Engines.Contains(engine, StringComparer.OrdinalIgnoreCase))).ToList();
        BuildRows();
        if (scrollToTop)
            LibraryScroller.ChangeView(null, 0, null, true);
        UpdateLibraryView();
    }

    private void BuildRows()
    {
        var rows = new List<FabCardRow>((_filtered.Count + _columns - 1) / _columns);
        for (var i = 0; i < _filtered.Count; i += _columns)
            rows.Add(new FabCardRow(_filtered.GetRange(i, Math.Min(_columns, _filtered.Count - i)), _columns));
        CardRows.ItemsSource = rows;
    }

    // As many columns as fit at the minimum card width: about three in a usual window, one in the narrowest.
    private void LibraryScroller_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var width = e.NewSize.Width - CardRows.Margin.Left - CardRows.Margin.Right;
        var columns = Math.Max(1, (int)((width + FabCardRowPanel.Spacing) / (MinCardWidth + FabCardRowPanel.Spacing)));
        if (columns == _columns)
            return;
        _columns = columns;
        BuildRows();
    }

    // Wide windows keep the toolbar on one row. Below that the filters move under the search box, which happens early since
    // the claim button names its source; a narrow toolbar keeps only the icons of the claim and account buttons.
    private void LibraryToolbar_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        var layout = (Wrap: e.NewSize.Width < 1100, IconsOnly: e.NewSize.Width < 700);
        if (layout == _toolbarLayout)
            return;
        _toolbarLayout = layout;
        var wrap = layout.Wrap;
        Grid.SetRow(FilterGrid, wrap ? 1 : 0);
        Grid.SetColumn(FilterGrid, wrap ? 0 : 1);
        Grid.SetColumnSpan(FilterGrid, wrap ? 5 : 1);
        FilterGrid.ColumnDefinitions[0].Width = wrap ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        FilterGrid.ColumnDefinitions[1].Width = wrap ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
        TypeFilter.Width = wrap ? double.NaN : 160;
        EngineFilter.Width = wrap ? double.NaN : 180;
        ClaimButton.Margin = new Thickness(wrap ? 0 : 8, 0, 0, 0);
        // The names stay in tooltips.
        ClaimButtonText.Visibility = AccountName.Visibility = layout.IconsOnly ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateLibraryView()
    {
        var web = SectionSwitch.SelectedIndex == 1;
        string? title = null;
        var message = "";
        var waiting = false;
        if (_library.Count == 0)
        {
            if (_connecting || _refreshing)
            {
                waiting = true;
                title = _connecting ? "正在连接 Epic 账号…" : "正在读取资产库…";
            }
            else if (!_session.IsSignedIn)
            {
                title = "登录后显示你的 Fab 资产库";
                message = "使用 Epic 账号登录。登录状态保存在本应用的 Fab 网页里，之后打开 Fab 页会自动连接。";
            }
            else
            {
                title = "资产库是空的";
                message = "在 Fab 领取或购买的资产会出现在这里。";
            }
        }
        else if (_filtered.Count == 0)
        {
            title = "没有匹配的资产";
            message = "换个关键词，或者把类型和引擎版本改回“全部”。";
        }
        EmptyState.Visibility = !web && title is not null ? Visibility.Visible : Visibility.Collapsed;
        LibraryScroller.Visibility = !web && _filtered.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyTitle.Text = title ?? "";
        EmptyMessage.Text = message;
        EmptyMessage.Visibility = message.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyRing.IsActive = waiting;
        EmptyRing.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        EmptyIcon.Visibility = waiting ? Visibility.Collapsed : Visibility.Visible;
        EmptyLoginButton.Visibility = !waiting && !_session.IsSignedIn && _library.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // Search and filters only do something once there is a library.
        SearchBox.IsEnabled = TypeFilter.IsEnabled = EngineFilter.IsEnabled = _library.Count > 0;
        CountText.Text = $"{_filtered.Count} / {_library.Count} 项";
        CountText.Visibility = _library.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private void UpdateAccount()
    {
        var signedIn = _session.IsSignedIn;
        AccountButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        AccountName.Text = _session.DisplayName ?? "";
        ToolTipService.SetToolTip(AccountButton, _session.DisplayName);
        ConnectingPanel.Visibility = !signedIn && (_connecting || _loggingIn) ? Visibility.Visible : Visibility.Collapsed;
        LoginButton.Visibility = !signedIn && !_connecting && !_loggingIn ? Visibility.Visible : Visibility.Collapsed;
        RefreshButton.IsEnabled = signedIn && !_refreshing;
        RefreshIcon.Visibility = _refreshing ? Visibility.Collapsed : Visibility.Visible;
        RefreshRing.Visibility = _refreshing ? Visibility.Visible : Visibility.Collapsed;
        RefreshRing.IsActive = _refreshing;
        // Signing out while something downloads or claims would pull the account from under it.
        SignOutItem.IsEnabled = _jobs.Count == 0 && _claimCancel is null;
        UpdateLibraryView();
    }

    private void Login_Click(object sender, RoutedEventArgs e) => BeginLogin();

    // The only login entry: Epic's official page inside the Fab web view; the page comes back to the library by itself.
    // A claim may need it even with a download token, when the web session behind it has expired.
    private void BeginLogin(bool force = false)
    {
        if (_session.IsSignedIn && !force || _loggingIn)
            return;
        _loggingIn = true;
        LoginNotice.IsOpen = true;
        UpdateNotices();
        ShowSection(web: true, openHome: false);
        _ = OpenWebAsync(FabWebSession.LoginUri);
        UpdateAccount();
    }

    private void CancelLogin_Click(object sender, RoutedEventArgs e) => EndLogin(signedIn: false);

    private void EndLogin(bool signedIn)
    {
        _loggingIn = false;
        LoginNotice.IsOpen = false;
        UpdateNotices();
        if (!signedIn)
        {
            CancelPendingDownloads();
            if (_claimAfterLogin is not null)
            {
                _claimAfterLogin = null;
                _claimEnd = "已取消登录";
                _claimStatus = "";
                UpdateClaim();
            }
        }
        ShowSection(web: false);
        UpdateAccount();
    }

    private async void FabWeb_NavigationCompleted(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        if (!args.IsSuccess)
            return;
        try
        {
            var onFab = Uri.TryCreate(sender.Source, UriKind.Absolute, out var source) && source.Host == "www.fab.com";
            if (_signingInToFab && onFab)
            {
                _signingInToFab = false;
                // Best effort: a claim signs Fab in again by itself if this did not go through.
                try { await FabWebSession.SignInToFabAsync(sender); }
                catch (FabFailure ex) { AppLogService.Warn($"Fab 网页没有自动登录：{ex.Message}", "Fab"); }
            }
            if (!_loggingIn)
                return;
            // Epic's login lands on the redirect document. Signing in through Fab's own button works as well:
            // back on Fab, the hidden view reads the code from the same Epic session.
            var code = await FabWebSession.ReadCodeAsync(sender)
                ?? (onFab ? await FabWebSession.ReadAuthorizationCodeAsync(CancellationToken.None) : null);
            if (code is null || !_loggingIn)
                return;
            EndLogin(signedIn: true);
            _signingInToFab = true;
            sender.Navigate(FabWebSession.FabHome);
            await SignInAsync(code);
        }
        catch (Exception ex)
        {
            AppLogService.Error("Epic 登录没有完成", ex, "Fab");
            // Still on Epic's page the web view shows it; once back in the library, the library does.
            if (_loggingIn)
                ShowWebError("登录没有完成", Describe(ex));
            else
                ShowError("登录没有完成", Describe(ex));
        }
    }

    private async void SignOut_Click(object sender, RoutedEventArgs e)
    {
        if (_jobs.Count > 0 || _claimCancel is not null)
            return;
        _session.SignOut();
        _cache = null;
        FabLibraryCache.Delete();
        ApplyLibrary([]);
        UpdateAccount();
        try
        {
            await FabWebSession.SignOutAsync();
            if (FabWebView.CoreWebView2 is { } web)
                web.Navigate(FabWebSession.FabHome);
        }
        catch (Exception ex)
        {
            AppLogService.Error("退出 Fab 网页登录失败", ex, "Fab");
        }
    }

    string? IFabCardHost.PreferredEngine => (EngineFilter.SelectedItem as FilterOption)?.Value;

    void IFabCardHost.Toggle(FabAssetCard card)
    {
        if (card.IsExpanded)
        {
            // A running download stays open with its progress.
            if (!card.IsBusy)
                card.IsExpanded = false;
            return;
        }
        foreach (var other in _library.Where(other => other.IsExpanded && !other.IsBusy))
            other.IsExpanded = false;
        card.IsExpanded = true;
    }

    private sealed record FilterOption(string Label, string? Value)
    {
        public override string ToString() => Label;
    }
}
