using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace DreamUnrealManager.Services;

internal enum FabClaimSource { LimitedTimeFree, AllFree }

internal enum FabClaimOutcome { Added, NeedsWeb, Failed }

internal sealed record FabClaimItem(string Uid, string Title, FabClaimOutcome Outcome, string Detail);

internal sealed record FabWebResponse(int Status, string Body, TimeSpan? RetryAfter);

// A request sent from inside a signed-in www.fab.com page, so Fab's own cookies, CSRF token and Cloudflare clearance apply.
internal interface IFabWebApi
{
    Task<FabWebResponse> SendAsync(string method, string path, IReadOnlyDictionary<string, string>? form, bool csrf, CancellationToken token);
}

internal sealed record FabClaimPacing(TimeSpan Interval, TimeSpan InitialBackoff, TimeSpan MaxBackoff)
{
    // UnrealFabAssistant's limits: requests start at least 200 ms apart; a 429 pauses everything for 30 s, doubling up to 5 min.
    internal static readonly FabClaimPacing Default = new(TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(5));
}

// Adds free listings to the signed-in account the way UnrealFabAssistant does: batch library states, skip what is
// owned, read each listing's licenses and add the zero-price offer. Anything without one, such as a discount that still
// needs a checkout, is only listed for the web page; nothing is ever bought.
internal sealed class FabClaimRun(IFabWebApi api, FabClaimPacing? pacing = null)
{
    internal const int MaxConcurrentListings = 3;
    // Fast mode of the script: a feed sorted newest first ends once three pages in a row add nothing.
    internal const int MaxEmptyPages = 3;
    // The same feeds as the script's default run; Unity and UEFN are left out.
    internal static readonly (string Name, string Path)[] AllFreeFeeds =
    [
        ("UE", "/i/listings/search?channels=unreal-engine&is_free=1&sort_by=-createdAt"),
        ("Quixel", "/i/listings/search?currency=USD&seller=Quixel&sort_by=listingTypeWeight")
    ];

    private readonly FabClaimPacing _pacing = pacing ?? FabClaimPacing.Default;
    private readonly object _gate = new();
    private readonly List<FabClaimItem> _items = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private TimeSpan _nextRequest;
    private TimeSpan _pausedUntil;
    private int _added;
    private int _owned;
    private int _failed;
    private int _needsWeb;

    internal event Action? Changed;

    internal int Added => Volatile.Read(ref _added);
    internal int Owned => Volatile.Read(ref _owned);
    internal int Failed => Volatile.Read(ref _failed);
    internal int NeedsWeb => Volatile.Read(ref _needsWeb);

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
            throw new FabFailure("Fab 网页没有登录，请登录后再入库。", expired: true);
    }

    internal Task ClaimAsync(IEnumerable<string> uids, CancellationToken token) => ClaimPageAsync(uids.ToList(), token);

    internal async Task ScanAllFreeAsync(CancellationToken token)
    {
        foreach (var (name, path) in AllFreeFeeds)
        {
            try
            {
                await ScanAsync(path, token);
            }
            catch (FabFailure ex) when (!ex.Expired)
            {
                // One feed failing leaves the other one to run, like the script's per-category scans.
                Record(new FabClaimItem("", name, FabClaimOutcome.Failed, $"{name} 列表读取中断：{ex.Message}"));
            }
        }
    }

    private async Task ScanAsync(string path, CancellationToken token)
    {
        var cursors = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        for (var emptyPages = 0; emptyPages < MaxEmptyPages;)
        {
            var response = await SendAsync("GET", cursor is null ? path : $"{path}&cursor={Uri.EscapeDataString(cursor)}", null, csrf: false, token);
            if (response.Status != 200)
                throw new FabFailure($"Fab 返回 HTTP {response.Status}。");
            var (next, uids) = ParseSearch(response.Body);
            var added = await ClaimPageAsync(uids, token);
            emptyPages = added == 0 ? emptyPages + 1 : 0;
            if (next is null || !cursors.Add(next))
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
        try
        {
            var details = await SendAsync("GET", $"/i/listings/{Uri.EscapeDataString(uid)}", null, csrf: false, token);
            if (details.Status != 200)
                throw new FabFailure($"读取商品信息失败（HTTP {details.Status}）。");
            (title, var offer) = ParseListing(details.Body, uid);
            if (offer is null)
            {
                Record(new FabClaimItem(uid, title, FabClaimOutcome.NeedsWeb, "没有零价许可，需要在网页处理。"));
                return false;
            }
            var add = await SendAsync("POST", $"/i/listings/{Uri.EscapeDataString(uid)}/add-to-library",
                new Dictionary<string, string> { ["offer_id"] = offer }, csrf: true, token);
            if (add.Status == 401)
                throw new FabFailure("Fab 网页登录已失效，请重新登录。", expired: true);
            if (add.Status != 204)
                throw new FabFailure($"入库失败（HTTP {add.Status}）。");
            Record(new FabClaimItem(uid, title, FabClaimOutcome.Added, "已入库"));
            return true;
        }
        catch (FabFailure ex) when (!ex.Expired)
        {
            Record(new FabClaimItem(uid, title, FabClaimOutcome.Failed, ex.Message));
            return false;
        }
    }

    private async Task<IEnumerable<(string Uid, bool Acquired)>> StatesAsync(string[] uids, CancellationToken token)
    {
        var query = string.Join("&", uids.Select(uid => "listing_ids=" + Uri.EscapeDataString(uid)));
        var response = await SendAsync("GET", "/i/users/me/listings-states?" + query, null, csrf: true, token);
        if (response.Status is 401 or 403)
            throw new FabFailure("Fab 网页登录已失效，请重新登录。", expired: true);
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
                return response;
            var wait = response.RetryAfter is { } retry && retry > backoff ? retry : backoff;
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

    // The zero-price offer of a listing, preferring the professional license like the script.
    internal static (string Title, string? Offer) ParseListing(string body, string uid) => Json(body, root =>
    {
        var title = root.TryGetProperty("title", out var name) && name.ValueKind == JsonValueKind.String && name.GetString() is { Length: > 0 } text
            ? text : uid;
        var free = !root.TryGetProperty("licenses", out var licenses) || licenses.ValueKind != JsonValueKind.Array ? []
            : licenses.EnumerateArray().Where(license => license.ValueKind == JsonValueKind.Object
                && license.TryGetProperty("priceTier", out var tier) && tier.ValueKind == JsonValueKind.Object
                && tier.TryGetProperty("price", out var price) && price.ValueKind == JsonValueKind.Number && price.GetDecimal() == 0
                && license.TryGetProperty("offerId", out var offer) && offer.ValueKind == JsonValueKind.String && offer.GetString()!.Length > 0).ToList();
        var chosen = free.FirstOrDefault(license => license.TryGetProperty("slug", out var slug) && slug.ValueKind == JsonValueKind.String
            && slug.GetString() == "professional");
        if (chosen.ValueKind == JsonValueKind.Undefined && free.Count > 0)
            chosen = free[^1];
        return (title, chosen.ValueKind == JsonValueKind.Undefined ? null : chosen.GetProperty("offerId").GetString());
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
