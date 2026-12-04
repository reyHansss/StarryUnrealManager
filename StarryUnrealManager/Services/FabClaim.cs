using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

namespace StarryUnrealManager.Services;

internal enum FabClaimSource { LimitedTimeFree, AllFree }

internal enum FabClaimOutcome { Added, NeedsWeb, Failed }

// How far "all free" reads Fab's free lists: the newest listings until three pages in a row add nothing, or every page.
internal enum FabScanMode { NewOnly, Full }

internal sealed record FabClaimItem(string Uid, string Title, FabClaimOutcome Outcome, string Detail);

internal sealed record FabWebResponse(int Status, string Body, TimeSpan? RetryAfter);

// A request sent from inside a signed-in www.fab.com page, so Fab's own cookies, CSRF token and Cloudflare clearance apply.
internal interface IFabWebApi
{
    Task<FabWebResponse> SendAsync(string method, string path, IReadOnlyDictionary<string, string>? form, bool csrf, CancellationToken token);
}

internal sealed record FabCheckoutOrder(string Uid, string Title, string OfferId);

// Submitted tells whether the order went to Epic; Detail says why it did not, or how it ended.
internal sealed record FabCheckoutResult(bool Submitted, string Detail);

// Fab's own checkout for a listing whose license a promotion takes to zero. The run checks ownership afterwards itself.
internal interface IFabCheckout
{
    Task<FabCheckoutResult> CheckoutAsync(FabCheckoutOrder order, CancellationToken token);
}

internal sealed record FabClaimPacing(TimeSpan Interval, TimeSpan InitialBackoff, TimeSpan MaxBackoff)
{
    // UnrealFabAssistant's limits: requests start at least 200 ms apart; a 429 pauses everything for 30 s, doubling up to 5 min.
    internal static readonly FabClaimPacing Default = new(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));

    // After a checkout, how often and how many times Fab's library state is read before giving up on it.
    internal TimeSpan OwnershipPoll { get; init; } = TimeSpan.FromSeconds(3);
    internal int OwnershipChecks { get; init; } = 20;
}

// What a full scan has read so far, so a stopped scan picks up where it was: per feed the cursor of the next page and
// how many pages are done. Only cursors and times are kept.
internal sealed record FabFeedState(string? Cursor, int Pages, bool Done);

internal sealed class FabScanProgress
{
    public int Version { get; set; } = 1;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset SavedAt { get; set; }
    public Dictionary<string, FabFeedState> Feeds { get; set; } = new(StringComparer.Ordinal);

    internal bool Complete => FabClaimRun.AllFreeFeeds.All(feed => Feeds.TryGetValue(feed.Name, out var state) && state.Done);
}

// Adds free listings to the signed-in account the way UnrealFabAssistant does: batch library states, skip what is
// owned, read each listing's licenses and claim the one that costs nothing now. A license at price 0 is added to the
// library directly; one a promotion takes to 0 goes through Fab's checkout, and anything else is only listed.
internal sealed class FabClaimRun(IFabWebApi api, FabClaimPacing? pacing = null, IFabCheckout? checkout = null,
    Func<DateTimeOffset>? clock = null)
{
    internal const int MaxConcurrentListings = 3;
    // Fast mode of the script: a feed sorted newest first ends once three pages in a row add nothing.
    internal const int MaxEmptyPages = 3;
    // Free UE and Quixel Megascans listings, newest first. Sorting by creation date pages with time cursors, which reach
    // the end; the script's listingTypeWeight sort wraps around after offset 5000. Unity and UEFN are left out.
    internal static readonly (string Name, string Path)[] AllFreeFeeds =
    [
        ("UE", "/i/listings/search?channels=unreal-engine&is_free=1&sort_by=-createdAt"),
        ("Quixel", "/i/listings/search?currency=USD&seller=Quixel%20Megascans&is_free=1&sort_by=-createdAt")
    ];

    private readonly FabClaimPacing _pacing = pacing ?? FabClaimPacing.Default;
    private readonly Func<DateTimeOffset> _now = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly object _gate = new();
    private readonly List<FabClaimItem> _items = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _nextRequest;
    private TimeSpan _pausedUntil;
    private string _position = "";
    private int _added;
    private int _owned;
    private int _failed;
    private int _needsWeb;

    internal event Action? Changed;

    internal int Added => Volatile.Read(ref _added);
    internal int Owned => Volatile.Read(ref _owned);
    internal int Failed => Volatile.Read(ref _failed);
    internal int NeedsWeb => Volatile.Read(ref _needsWeb);

    // The feed and page a scan is on, such as "UE 第 12 页".
    internal string Position
    {
        get { lock (_gate) return _position; }
    }

    internal IReadOnlyList<FabClaimItem> Items
    {
        get { lock (_gate) return _items.ToArray(); }
    }

    // Time left of a 429 pause shared by every request, or zero.
    internal TimeSpan RateLimitWait
    {
        get { lock (_gate) return _pausedUntil > _clock.Elapsed ? _pausedUntil - _clock.Elapsed : TimeSpan.Zero; }
    }

    internal async Task EnsureSignedInAsync(CancellationToken token)
    {
        var response = await SendAsync("GET", "/i/users/me", null, csrf: false, token);
        var signedIn = response.Status == 200 && Json(response.Body, root =>
            !(root.TryGetProperty("isAnonymous", out var anonymous) && anonymous.ValueKind == JsonValueKind.True));
        if (!signedIn)
            throw new FabFailure($"Fab 网页没有登录（/i/users/me 返回 HTTP {response.Status}），请登录后再入库。", expired: true);
    }

    internal Task ClaimAsync(IEnumerable<string> uids, CancellationToken token) => ClaimPageAsync(uids.ToList(), token);

    // A full scan resumes from progress and reports each finished page to save, so a stop or a closed app loses at most
    // the page in hand; it is complete once every feed reached its last page.
    internal async Task ScanAllFreeAsync(FabScanMode mode, FabScanProgress? progress, Action<FabScanProgress>? save,
        CancellationToken token)
    {
        if (mode == FabScanMode.Full)
            progress ??= new FabScanProgress { StartedAt = _now() };
        foreach (var (name, path) in AllFreeFeeds)
        {
            var state = mode == FabScanMode.Full && progress!.Feeds.TryGetValue(name, out var saved) ? saved : new FabFeedState(null, 0, false);
            if (state.Done)
                continue;
            try
            {
                await ScanAsync(name, path, mode, state, progress, save, token);
            }
            catch (FabFailure ex) when (!ex.Expired)
            {
                // One feed failing leaves the other one to run, like the script's per-category scans.
                Record(new FabClaimItem("", name, FabClaimOutcome.Failed, $"{name} 列表读取中断：{ex.Message}"));
            }
        }
    }

    private async Task ScanAsync(string name, string path, FabScanMode mode, FabFeedState state, FabScanProgress? progress,
        Action<FabScanProgress>? save, CancellationToken token)
    {
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        var cursor = state.Cursor;
        var pages = state.Pages;
        if (cursor is not null)
            cursors.Add(cursor);
        for (var emptyPages = 0; mode == FabScanMode.Full || emptyPages < MaxEmptyPages;)
        {
            SetPosition($"{name} 第 {pages + 1} 页");
            var response = await SendAsync("GET", cursor is null ? path : $"{path}&cursor={Uri.EscapeDataString(cursor)}", null, csrf: false, token);
            if (response.Status != 200)
                throw new FabFailure($"Fab 返回 HTTP {response.Status}。");
            var (next, uids) = ParseSearch(response.Body);
            var added = await ClaimPageAsync(uids, token);
            pages++;
            emptyPages = added == 0 ? emptyPages + 1 : 0;
            // Same stop as the script: a cursor seen before would page in a circle.
            if (next is not null && !cursors.Add(next))
                throw new FabFailure($"Fab 在第 {pages} 页返回了重复的翻页位置，扫描已停下。");
            if (progress is not null)
            {
                progress.Feeds[name] = new FabFeedState(next, pages, next is null);
                progress.SavedAt = _now();
                save?.Invoke(progress);
            }
            if (next is null)
                return;
            cursor = next;
        }
    }

    private async Task<int> ClaimPageAsync(IReadOnlyCollection<string> uids, CancellationToken token)
    {
        var distinct = uids.Where(uid => uid.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        if (distinct.Count == 0)
            return 0;
        // States first, so listings the account already owns keep their existing license and cost no requests.
        var states = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var batch in distinct.Chunk(48))
            foreach (var (uid, acquired) in await StatesAsync(batch, token))
                states[uid] = acquired;
        var pending = new ConcurrentQueue<string>();
        foreach (var uid in distinct)
        {
            if (!states.TryGetValue(uid, out var acquired))
                Record(new FabClaimItem(uid, uid, FabClaimOutcome.Failed, "Fab 没有返回入库状态。"));
            else if (acquired)
                Count(ref _owned);
            else
                pending.Enqueue(uid);
        }
        var added = 0;
        async Task WorkAsync()
        {
            while (pending.TryDequeue(out var uid))
                if (await ClaimListingAsync(uid, token))
                    Interlocked.Increment(ref added);
        }
        await Task.WhenAll(Enumerable.Range(0, Math.Min(MaxConcurrentListings, pending.Count)).Select(_ => WorkAsync()));
        return added;
    }

    private async Task<bool> ClaimListingAsync(string uid, CancellationToken token)
    {
        var title = uid;
        var path = $"/i/listings/{Uri.EscapeDataString(uid)}";
        try
        {
            var details = await SendAsync("GET", path, null, csrf: false, token);
            if (details.Status != 200)
                throw new FabFailure($"读取商品信息失败（HTTP {details.Status}）。");
            var listing = ParseListing(details.Body, uid);
            title = listing.Title;
            var license = listing.Choose(null, _now());
            if (license is { Free: false })
            {
                // A promotion's price is read again right before the checkout, the way Fab's own page refreshes it.
                var prices = await SendAsync("GET", path + "/prices-infos", null, csrf: false, token);
                if (prices.Status != 200)
                    throw new FabFailure($"读取限免价格失败（HTTP {prices.Status}）。");
                license = listing.Choose(ParsePrices(prices.Body), _now());
            }
            if (license is null)
            {
                Record(new FabClaimItem(uid, title, FabClaimOutcome.NeedsWeb, "没有当前应付为 0 的许可，需要在网页处理。"));
                return false;
            }
            if (!license.Free)
                return await CheckoutAsync(uid, title, license, token);
            var add = await SendAsync("POST", path + "/add-to-library",
                new Dictionary<string, string> { ["offer_id"] = license.OfferId }, csrf: true, token);
            if (add.Status == 401)
                throw new FabFailure("Fab 网页登录已失效，请重新登录。", expired: true);
            if (add.Status != 204)
                throw new FabFailure($"入库失败（HTTP {add.Status}）。");
            Record(new FabClaimItem(uid, title, FabClaimOutcome.Added, $"已入库 · {license.Label}"));
            return true;
        }
        catch (FabFailure ex) when (!ex.Expired)
        {
            Record(new FabClaimItem(uid, title, FabClaimOutcome.Failed, ex.Message));
            return false;
        }
    }

    // Only Fab's own library state counts as success; a checkout page that says it is done is not enough.
    private async Task<bool> CheckoutAsync(string uid, string title, FabLicense license, CancellationToken token)
    {
        if (checkout is null)
        {
            Record(new FabClaimItem(uid, title, FabClaimOutcome.NeedsWeb, "这件需要 0 元结算，请在网页领取。"));
            return false;
        }
        var result = await checkout.CheckoutAsync(new FabCheckoutOrder(uid, title, license.OfferId), token);
        if (!result.Submitted)
        {
            Record(new FabClaimItem(uid, title, FabClaimOutcome.NeedsWeb, $"没有提交 0 元结算：{result.Detail}"));
            return false;
        }
        for (var check = 0; check < _pacing.OwnershipChecks; check++)
        {
            if ((await StatesAsync([uid], token)).Any(state => state.Uid == uid && state.Acquired))
            {
                Record(new FabClaimItem(uid, title, FabClaimOutcome.Added, $"已通过 0 元结算入库 · {license.Label}"));
                return true;
            }
            await Task.Delay(_pacing.OwnershipPoll, token);
        }
        Record(new FabClaimItem(uid, title, FabClaimOutcome.NeedsWeb, $"已提交 0 元结算（{result.Detail}），但 Fab 还没显示已入库，请在网页确认。"));
        return false;
    }

    private async Task<IEnumerable<(string Uid, bool Acquired)>> StatesAsync(string[] uids, CancellationToken token)
    {
        var query = string.Join("&", uids.Select(uid => "listing_ids=" + Uri.EscapeDataString(uid)));
        var response = await SendAsync("GET", "/i/users/me/listings-states?" + query, null, csrf: true, token);
        if (response.Status is 401 or 403)
            throw new FabFailure($"Fab 网页登录已失效（HTTP {response.Status}），请重新登录。", expired: true);
        if (response.Status != 200)
            throw new FabFailure($"读取入库状态失败（HTTP {response.Status}）。");
        return Json(response.Body, root => root.ValueKind != JsonValueKind.Array ? [] : root.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("uid", out var uid) && uid.ValueKind == JsonValueKind.String
                && item.TryGetProperty("acquired", out var acquired) && acquired.ValueKind is JsonValueKind.True or JsonValueKind.False)
            .Select(item => (item.GetProperty("uid").GetString()!, item.GetProperty("acquired").GetBoolean())).ToList());
    }

    // Requests leave at least one interval apart, and a 429 pauses all of them; Retry-After wins when Fab asks for longer.
    private async Task<FabWebResponse> SendAsync(string method, string path, IReadOnlyDictionary<string, string>? form, bool csrf,
        CancellationToken token)
    {
        var backoff = _pacing.InitialBackoff;
        while (true)
        {
            await WaitTurnAsync(token);
            var response = await api.SendAsync(method, path, form, csrf, token);
            if (response.Status != 429)
            {
                if (response.Status >= 400)
                    AppLogService.Warn($"Fab 网页请求失败：{method} {(path.Length > 200 ? path[..200] + "…" : path)} → HTTP {response.Status}", "Fab");
                return response;
            }
            var wait = response.RetryAfter is { } retry && retry > backoff ? retry : backoff;
            AppLogService.Warn($"Fab 限流：{method} {(path.Length > 200 ? path[..200] + "…" : path)} → HTTP 429，暂停 {wait.TotalSeconds:F0} 秒", "Fab");
            lock (_gate)
                _pausedUntil = TimeSpan.FromTicks(Math.Max(_pausedUntil.Ticks, (_clock.Elapsed + wait).Ticks));
            Changed?.Invoke();
            backoff = TimeSpan.FromTicks(Math.Min(backoff.Ticks * 2, _pacing.MaxBackoff.Ticks));
        }
    }

    private async Task WaitTurnAsync(CancellationToken token)
    {
        while (true)
        {
            TimeSpan wait;
            lock (_gate)
            {
                var now = _clock.Elapsed;
                var ready = _nextRequest > _pausedUntil ? _nextRequest : _pausedUntil;
                if (ready <= now)
                {
                    _nextRequest = now + _pacing.Interval;
                    return;
                }
                wait = ready - now;
            }
            await Task.Delay(wait, token);
        }
    }

    private void SetPosition(string position)
    {
        lock (_gate)
            _position = position;
        Changed?.Invoke();
    }

    private void Record(FabClaimItem item)
    {
        lock (_gate)
            _items.Add(item);
        if (item.Outcome == FabClaimOutcome.Added)
            Count(ref _added);
        else if (item.Outcome == FabClaimOutcome.NeedsWeb)
            Count(ref _needsWeb);
        else
            Count(ref _failed);
    }

    private void Count(ref int counter)
    {
        Interlocked.Increment(ref counter);
        Changed?.Invoke();
    }

    internal static FabListing ParseListing(string body, string uid) => Json(body, root =>
    {
        var title = root.TryGetProperty("title", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } text
            ? text : uid;
        var licenses = !root.TryGetProperty("licenses", out var list) || list.ValueKind != JsonValueKind.Array ? []
            : list.EnumerateArray().Where(license => license.ValueKind == JsonValueKind.Object
                    && license.TryGetProperty("offerId", out var offer) && offer.ValueKind == JsonValueKind.String && offer.GetString()!.Length > 0)
                .Select(license => new FabLicense(Text(license, "slug"), Text(license, "name"), license.GetProperty("offerId").GetString()!,
                    license.TryGetProperty("priceTier", out var tier) ? FabPrice.Parse(tier) : FabPrice.Unknown)).ToArray();
        return new FabListing(title, licenses);
    });

    // /i/listings/{uid}/prices-infos: the current price of each offer, the same fields as a license's priceTier.
    internal static Dictionary<string, FabPrice> ParsePrices(string body) => Json(body, root =>
    {
        var prices = new Dictionary<string, FabPrice>(StringComparer.Ordinal);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("offers", out var offers) && offers.ValueKind == JsonValueKind.Array)
            foreach (var offer in offers.EnumerateArray())
                if (offer.ValueKind == JsonValueKind.Object && Text(offer, "offerId") is { Length: > 0 } id)
                    prices[id] = FabPrice.Parse(offer);
        return prices;
    });

    internal static (string? Next, string[] Uids) ParseSearch(string body) => Json(body, root =>
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            throw new FabFailure("Fab 没有返回商品列表。");
        var next = root.TryGetProperty("cursors", out var cursors) && cursors.ValueKind == JsonValueKind.Object
            && cursors.TryGetProperty("next", out var cursor) && cursor.ValueKind == JsonValueKind.String ? cursor.GetString() : null;
        var uids = results.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.Object && item.TryGetProperty("uid", out var uid)
            && uid.ValueKind == JsonValueKind.String ? uid.GetString()! : "").Where(uid => uid.Length is > 0 and <= 64).ToArray();
        return (string.IsNullOrEmpty(next) ? null : next, uids);
    });

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static T Json<T>(string body, Func<JsonElement, T> read)
    {
        try
        {
            using var json = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 64 });
            return read(json.RootElement);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            throw new FabFailure("Fab 返回了无法识别的内容。");
        }
    }
}

// A license price: what it costs normally, and the price a promotion sets between its start and end.
internal sealed record FabPrice(decimal? Price, decimal? DiscountedPrice, DateTimeOffset? DiscountStart, DateTimeOffset? DiscountEnd)
{
    internal static readonly FabPrice Unknown = new(null, null, null, null);

    // Free now: priced at 0, or discounted to exactly 0 inside the promotion's window. A percentage alone does not count.
    internal bool IsFree => Price == 0;

    internal bool IsZeroNow(DateTimeOffset now) => IsFree
        || DiscountedPrice == 0 && DiscountStart is { } start && DiscountEnd is { } end && start <= now && now < end;

    internal static FabPrice Parse(JsonElement price) => price.ValueKind != JsonValueKind.Object ? Unknown
        : new FabPrice(Amount(price, "price"), Amount(price, "discountedPrice"), Date(price, "discountStartDate"), Date(price, "discountEndDate"));

    private static decimal? Amount(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var amount) ? amount : null;

    private static DateTimeOffset? Date(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
        && DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null;
}

internal sealed record FabLicense(string Slug, string Name, string OfferId, FabPrice Price)
{
    // Free means priced at 0 and added to the library directly; otherwise its zero price comes from a promotion.
    internal bool Free => Price.IsFree;

    internal string Label => Slug switch
    {
        "professional" => "专业版",
        "personal" => "个人版",
        _ => Name.Length > 0 ? Name : Slug
    };
}

internal sealed record FabListing(string Title, FabLicense[] Licenses)
{
    // Professional when it costs nothing now, then Personal, then any other license that does. Fresh prices from
    // prices-infos replace the listing's copy where they name the offer.
    internal FabLicense? Choose(IReadOnlyDictionary<string, FabPrice>? prices, DateTimeOffset now)
    {
        FabLicense? First(Func<FabLicense, bool> which) => Licenses.Where(which)
            .Select(license => prices is not null && prices.TryGetValue(license.OfferId, out var price) ? license with { Price = price } : license)
            .FirstOrDefault(license => license.Price.IsZeroNow(now));
        return First(license => license.Slug == "professional")
            ?? First(license => license.Slug == "personal")
            ?? First(license => license.Slug is not ("professional" or "personal"));
    }
}
