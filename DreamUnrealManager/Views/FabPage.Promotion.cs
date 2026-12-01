using DreamUnrealManager.Services;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace DreamUnrealManager.Views;

public sealed partial class FabPage
{
    private static readonly TimeSpan BrowserTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ScriptTimeout = TimeSpan.FromSeconds(4);
    private readonly HashSet<Guid> _promotionAttempts = [];
    private CancellationTokenSource? _promotionOperation;
    private FabPromotion? _promotion;
    private int _promotionIndex;
    private bool _promotionConfirmed;
    private bool _promotionWaiting;
    private ulong? _promoNavigationId;
    private bool _promotionPageLoaded;
    private CoreWebView2? _promotionWeb;

    private async void PromotionPreview_Click(object sender, RoutedEventArgs e) => await RunPromotionAsync(async token =>
    {
        _promotion = null;
        _promotionIndex = 0;
        _promotionConfirmed = _promotionWaiting = false;
        PromotionStatus.Text = "正在读取 Fab 当期限免…";
        UpdatePromotionControls();
        if (await NavigatePromotionAsync(FabPromotion.Path, token))
        {
            for (var attempt = 0; attempt < 5 && _promotion is null; attempt++)
            {
                var json = await ReadPromotionDomAsync(FabPromotion.Path, null, null, token);
                _promotion = FabPromotion.Parse(json, DateTimeOffset.UtcNow);
                if (_promotion is null && attempt < 4)
                    await Task.Delay(350, token);
            }
        }
        PromotionStatus.Text = _promotion is null
            ? "无法识别有效的促销名单。请查看 Fab 网页，或重新读取。"
            : "核对名单后开始领取。登录、许可或折扣结算需在 Fab 网页完成。";
    });

    private async void PromotionContinue_Click(object sender, RoutedEventArgs e) => await RunPromotionAsync(async token =>
    {
        if (_promotion is not { } promotion)
            return;
        _promotionConfirmed = true;
        if (_promotionIndex == promotion.Items.Length)
            _promotionIndex = 0;
        await ContinuePromotionAsync(token);
    });

    private async void PromotionSkip_Click(object sender, RoutedEventArgs e) => await RunPromotionAsync(async token =>
    {
        if (!_promotionWaiting)
            return;
        _promotionWaiting = false;
        _promotionIndex++;
        await ContinuePromotionAsync(token);
    });

    private void PromotionPause_Click(object sender, RoutedEventArgs e) => _promotionOperation?.Cancel();

    private async Task ContinuePromotionAsync(CancellationToken token)
    {
        if (_promotion is not { } promotion)
            return;
        for (; _promotionIndex < promotion.Items.Length; _promotionIndex++)
        {
            token.ThrowIfCancellationRequested();
            if (DateTimeOffset.UtcNow >= promotion.Ends)
            {
                PromotionStatus.Text = "限免期限已到，请重新读取当期限免。";
                return;
            }
            var item = promotion.Items[_promotionIndex];
            if (item.Done)
                continue;

            PromotionStatus.Text = $"正在核验 {item.Name}…";
            var checkingAgain = _promotionWaiting;
            _promotionWaiting = true;
            var onListing = FabPromotion.Matches(FabWebView.CoreWebView2?.Source, item.Path);
            var page = onListing ? await ReadListingAsync(item, token) : await LoadListingAsync(item, token);
            if (checkingAgain && onListing && page is not (FabPromotionPage.Owned or FabPromotionPage.Blocked or FabPromotionPage.SignedOut))
                page = await LoadListingAsync(item, token);

            token.ThrowIfCancellationRequested();
            var now = DateTimeOffset.UtcNow;
            if (item.Observe(page, _promotionConfirmed && now < promotion.Ends, _promotionAttempts))
            {
                // Recheck the same DOM in the click call. A late or cancelled script has a short click deadline.
                var clickUntil = now.AddSeconds(2);
                if (promotion.Ends < clickUntil)
                    clickUntil = promotion.Ends;
                var outcome = await ReadPromotionDomAsync(item.Path, item.Name, clickUntil, token);
                page = FabPromotion.ParseListing(outcome);
                if (page == FabPromotionPage.Submitted)
                    page = await ReadListingAsync(item, token, afterSubmission: true);
                item.Observe(page, false, _promotionAttempts);
            }
            UpdatePromotionControls();
            if (!item.Done)
            {
                var next = page switch
                {
                    FabPromotionPage.SignedOut => "请使用当前 Fab 网页的登录入口。登录后点击“核验并继续”。",
                    FabPromotionPage.Discount => "在商品页选择适用许可，用 Buy now 打开单件结算。核对只有该商品、总额和应付均为零，且无支付方式或奖励扣费。完成后点击“核验并继续”。",
                    FabPromotionPage.ChooseLicense => "请在 Fab 单独选择适用许可，并核对价格。完成入库后点击“核验并继续”。",
                    FabPromotionPage.Paid => "Fab 当前显示收费。可查看其他适用许可，或跳过本项。",
                    FabPromotionPage.Blocked => "请处理 Fab 网页上的登录、协议、验证或遮挡提示，再点击“核验并继续”。",
                    FabPromotionPage.DirectFree => "尚未看到入库确认。请检查官方网页后点击“核验并继续”。",
                    _ => "无法确认商品状态或价格。请查看可见网页，或跳过本项。"
                };
                PromotionStatus.Text = $"{item.Name}\n{next}";
                return;
            }
            _promotionWaiting = false;
        }
        PromotionStatus.Text = promotion.Items.All(item => item.Done)
            ? "已核验全部商品。" : "本轮已到末尾。可继续核验仍待处理或失败的条目。";
    }

    private async Task<FabPromotionPage> LoadListingAsync(FabPromotionItem item, CancellationToken token) =>
        await NavigatePromotionAsync(item.Path, token) ? await ReadListingAsync(item, token) : FabPromotionPage.Unknown;

    private async Task<FabPromotionPage> ReadListingAsync(FabPromotionItem item, CancellationToken token, bool afterSubmission = false)
    {
        var end = System.Diagnostics.Stopwatch.StartNew();
        FabPromotionPage page;
        do
        {
            if (!FabPromotion.Matches(FabWebView.CoreWebView2?.Source, item.Path))
                return FabPromotionPage.Blocked;
            page = FabPromotion.ParseListing(await ReadPromotionDomAsync(item.Path, item.Name, null, token));
            if (page != FabPromotionPage.Unknown && !(afterSubmission && page == FabPromotionPage.DirectFree))
                return page;
            await Task.Delay(350, token);
        } while (end.Elapsed < TimeSpan.FromSeconds(7));
        return page;
    }

    private async Task<string> ReadPromotionDomAsync(string path, string? name, DateTimeOffset? clickUntil, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var web = FabWebView.CoreWebView2;
        if (web is null || !_promotionPageLoaded || !FabPromotion.Matches(web.Source, path))
            return "null";
        var navigationId = _promoNavigationId;
        var json = await web.ExecuteScriptAsync(FabPromotion.Script(path, name, clickUntil)).AsTask(token).WaitAsync(ScriptTimeout, token);
        return navigationId == _promoNavigationId && _promotionPageLoaded && FabPromotion.Matches(web.Source, path) ? json : "null";
    }

    private async Task<bool> NavigatePromotionAsync(string path, CancellationToken token)
    {
        await FabWebView.EnsureCoreWebView2Async().AsTask(token).WaitAsync(BrowserTimeout, token);
        var web = FabWebView.CoreWebView2;
        if (!ReferenceEquals(_promotionWeb, web))
        {
            _promotionWeb = web;
            web.NavigationStarting += (_, args) =>
            {
                _promoNavigationId = args.NavigationId;
                _promotionPageLoaded = false;
            };
            web.NavigationCompleted += (_, args) =>
            {
                if (_promoNavigationId == args.NavigationId)
                    _promotionPageLoaded = args.IsSuccess && args.HttpStatusCode == 200;
            };
        }
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ulong? navigation = null;
        void Starting(CoreWebView2 sender, CoreWebView2NavigationStartingEventArgs args)
        {
            if (navigation is null && FabPromotion.Matches(args.Uri, path))
                navigation = args.NavigationId;
        }
        void Completed(CoreWebView2 sender, CoreWebView2NavigationCompletedEventArgs args)
        {
            if (args.NavigationId == navigation)
                loaded.TrySetResult(args.IsSuccess && args.HttpStatusCode == 200 && FabPromotion.Matches(sender.Source, path));
        }
        web.NavigationStarting += Starting;
        web.NavigationCompleted += Completed;
        try
        {
            token.ThrowIfCancellationRequested();
            web.Navigate(FabPromotion.Url(path));
            return await loaded.Task.WaitAsync(BrowserTimeout, token);
        }
        finally
        {
            web.NavigationStarting -= Starting;
            web.NavigationCompleted -= Completed;
        }
    }

    private async Task RunPromotionAsync(Func<CancellationToken, Task> action)
    {
        if (_promotionOperation is not null)
            return;
        using var operation = new CancellationTokenSource();
        _promotionOperation = operation;
        UpdatePromotionControls();
        try
        {
            await action(operation.Token);
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested)
        {
            PromotionStatus.Text = "已暂停。继续时会先核验当前商品。";
        }
        catch (Exception)
        {
            if (_promotionWaiting && _promotion is { } promotion && _promotionIndex < promotion.Items.Length)
                promotion.Items[_promotionIndex].Observe(FabPromotionPage.Unknown, false, _promotionAttempts);
            PromotionStatus.Text = "Fab 网页暂时无法核验。请检查可见网页后重试。";
        }
        finally
        {
            _promotionOperation = null;
            UpdatePromotionControls();
        }
    }

    private void UpdatePromotionControls()
    {
        var idle = _promotionOperation is null;
        var items = _promotion?.Items ?? [];
        PromotionPreviewButton.IsEnabled = idle;
        PromotionContinueButton.IsEnabled = idle && items.Any(item => !item.Done);
        PromotionContinueButton.Content = _promotionConfirmed ? "核验并继续" : "开始领取";
        PromotionPauseButton.IsEnabled = !idle;
        PromotionSkipButton.IsEnabled = idle && _promotionWaiting;
        PromotionSummary.Text = _promotion is null ? "" : $"{items.Length} 件 · {_promotion.Ends:yyyy-MM-dd HH:mm} ET 截止 · " +
            $"成功 {items.Count(item => item.Result == FabPromotionResult.Added)} · " +
            $"已拥有 {items.Count(item => item.Result == FabPromotionResult.AlreadyOwned)} · " +
            $"待处理 {items.Count(item => item.Result == FabPromotionResult.Pending)} · " +
            $"失败 {items.Count(item => item.Result == FabPromotionResult.Failed)}";
        PromotionItems.Text = string.Join('\n', items.Select(item => $"{ResultLabel(item.Result)}  {item.Name}"));
    }

    private static string ResultLabel(FabPromotionResult result) => result switch
    {
        FabPromotionResult.Added => "成功",
        FabPromotionResult.AlreadyOwned => "已拥有",
        FabPromotionResult.Failed => "失败",
        _ => "待处理"
    };
}
