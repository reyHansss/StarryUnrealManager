using System.Diagnostics;
using System.Text.Json;
using StarryUnrealManager.Services;

namespace StarryUnrealManager.Tests;

public sealed class FabPromotionTests
{
    private const string First = "/listings/00000000-0000-0000-0000-000000000001";
    private const string Second = "/listings/00000000-0000-0000-0000-000000000002";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
    private static readonly FabClaimPacing Fast = new(TimeSpan.FromMilliseconds(5), TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(200));
    private static string Preview(params string[] paths) => JsonSerializer.Serialize(new
    {
        heading = "Limited-Time Free (Until December 15 at 9:59 AM ET",
        items = paths.Select(path => new { path, name = "Synthetic offer" }).ToArray()
    });

    [Fact]
    public void PreviewUsesExactListingPathsDeduplicatesAndExpiresInEasternTime()
    {
        var json = Preview(First, First, Second);
        var promotion = Assert.IsType<FabPromotion>(FabPromotion.Parse(json, Now));
        Assert.Equal(new[] { First, Second }, promotion.Items.Select(item => item.Path));
        Assert.Equal(new DateTimeOffset(2026, 12, 15, 14, 59, 0, TimeSpan.Zero), promotion.Ends);
        Assert.Null(FabPromotion.Parse(json, promotion.Ends));
        Assert.Null(FabPromotion.Parse(json.Replace("Limited-Time Free", "On Sale"), Now));
        Assert.Null(FabPromotion.Parse(Preview(First, Second + "?checkout=1"), Now));
        Assert.Null(FabPromotion.Parse(Preview("https://fake.invalid" + First), Now));
    }

    [Theory]
    [InlineData("https://www.fab.com/limited-time-free?lang=en", true)]
    [InlineData("https://www.fab.com:444/limited-time-free?lang=en", false)]
    [InlineData("https://www.fab.com@fake.invalid/limited-time-free?lang=en", false)]
    [InlineData("https://fake.invalid@www.fab.com/limited-time-free?lang=en", false)]
    [InlineData("https://www.fab.com.fake.invalid/limited-time-free?lang=en", false)]
    [InlineData("https://www.fab.com/limited-time-free?lang=en&next=/library", false)]
    [InlineData("https://www.fab.com/limited-time-free?lang=en#checkout", false)]
    [InlineData("https://www.fab.com/library?lang=en", false)]
    public void PromotionListIsReadOnlyFromItsExactFabDocument(string url, bool matches) =>
        Assert.Equal(matches, FabPromotion.Matches(url, FabPromotion.Path));

    [Fact]
    public async Task ClaimAddsOnlyUnownedListingsWithAZeroPriceOfferAndListsTheRest()
    {
        var fab = new FakeFab(request => request.Path switch
        {
            var path when path.StartsWith("/i/users/me/listings-states") => Ok(new object[]
                { new { uid = "owned", acquired = true }, new { uid = "free", acquired = false }, new { uid = "discount", acquired = false } }),
            "/i/listings/free" => Ok(new
            {
                title = "Free asset",
                licenses = new object[]
                {
                    new { slug = "personal", offerId = "offer-personal", priceTier = new { price = 0 } },
                    new { slug = "professional", offerId = "offer-professional", priceTier = new { price = 0 } }
                }
            }),
            "/i/listings/discount" => Ok(new
            {
                title = "Discounted asset",
                licenses = new object[] { new { slug = "personal", offerId = "offer-paid", priceTier = new { price = 19.99 } } }
            }),
            "/i/listings/free/add-to-library" => new FabWebResponse(204, "", null),
            _ => new FabWebResponse(404, "", null)
        });
        var run = new FabClaimRun(fab, Fast);
        await run.ClaimAsync(["owned", "free", "discount", "unknown", "free"], default);

        Assert.Equal((1, 1, 1, 1), (run.Added, run.Owned, run.NeedsWeb, run.Failed));
        var add = Assert.Single(fab.Requests, request => request.Method == "POST");
        Assert.Equal("offer-professional", add.Form!["offer_id"]);
        Assert.True(add.Csrf);
        Assert.True(Assert.Single(fab.Requests, request => request.Path.Contains("listings-states")).Csrf);
        Assert.DoesNotContain(fab.Requests, request => request.Path == "/i/listings/owned");
        Assert.Equal(FabClaimOutcome.NeedsWeb, Assert.Single(run.Items, item => item.Uid == "discount").Outcome);
        Assert.Equal("Free asset", Assert.Single(run.Items, item => item.Outcome == FabClaimOutcome.Added).Title);
    }

    [Fact]
    public async Task RateLimitPausesEveryRequestHonoursRetryAfterAndKeepsThreeListingsAtATime()
    {
        var limited = 0;
        var active = 0;
        var peak = 0;
        var limitedAt = TimeSpan.MaxValue;
        FakeFab? fab = null;
        fab = new FakeFab(async request =>
        {
            if (request.Path.StartsWith("/i/users/me/listings-states"))
                return Ok(Enumerable.Range(0, 6).Select(index => new { uid = $"item{index}", acquired = false }));
            if (request.Method == "GET")
                return Ok(new { title = request.Path, licenses = new[] { new { slug = "professional", offerId = "offer", priceTier = new { price = 0 } } } });
            peak = Math.Max(peak, Interlocked.Increment(ref active));
            try
            {
                await Task.Delay(30);
                if (Interlocked.Increment(ref limited) != 1)
                    return new FabWebResponse(204, "", null);
                limitedAt = fab!.Elapsed;
                return new FabWebResponse(429, "", TimeSpan.FromMilliseconds(150));
            }
            finally { Interlocked.Decrement(ref active); }
        });
        var run = new FabClaimRun(fab, Fast);
        await run.ClaimAsync(Enumerable.Range(0, 6).Select(index => $"item{index}"), default);

        Assert.Equal(6, run.Added);
        Assert.InRange(peak, 1, FabClaimRun.MaxConcurrentListings);
        // After the 429 nothing leaves before Retry-After (150 ms), which is longer than the 40 ms backoff.
        Assert.All(fab.Requests.Where(request => request.Started > limitedAt + TimeSpan.FromMilliseconds(5)),
            request => Assert.True(request.Started >= limitedAt + TimeSpan.FromMilliseconds(140)));
        var starts = fab.Requests.Select(request => request.Started).Order().ToArray();
        Assert.All(starts.Zip(starts.Skip(1)), pair => Assert.True(pair.Second - pair.First >= TimeSpan.FromMilliseconds(4)));
    }

    [Fact]
    public async Task FastScanStopsAfterThreeEmptyPagesAndReadsOnlyUeAndQuixel()
    {
        var fab = new FakeFab(request =>
        {
            if (request.Path.StartsWith("/i/listings/search"))
            {
                var page = request.Path.Contains("cursor=") ? int.Parse(request.Path[(request.Path.LastIndexOf('=') + 1)..]) : 0;
                var feed = request.Path.Contains("Quixel") ? "q" : "u";
                return Ok(new { results = new[] { new { uid = $"{feed}{page}" } }, cursors = new { next = page < 5 ? (page + 1).ToString() : null } });
            }
            if (request.Path.StartsWith("/i/users/me/listings-states"))
            {
                // Only the newest UE listing is new; everything else is already in the library.
                var uid = request.Path[(request.Path.IndexOf('=') + 1)..];
                return Ok(new[] { new { uid, acquired = uid != "u0" } });
            }
            return request.Method == "POST" ? new FabWebResponse(204, "", null)
                : Ok(new { title = "New", licenses = new[] { new { slug = "professional", offerId = "offer", priceTier = new { price = 0 } } } });
        });
        var run = new FabClaimRun(fab, Fast);
        await run.ScanAllFreeAsync(FabScanMode.NewOnly, null, null, default);

        var searches = fab.Requests.Where(request => request.Path.StartsWith("/i/listings/search")).Select(request => request.Path).ToList();
        Assert.Equal(4, searches.Count(path => path.Contains("channels=unreal-engine")));
        Assert.Equal(3, searches.Count(path => path.Contains("seller=Quixel")));
        Assert.DoesNotContain(searches, path => path.Contains("unity") || path.Contains("uefn"));
        Assert.Equal((1, 6), (run.Added, run.Owned));
    }

    [Fact]
    public void LicenseOrderIsProfessionalThenPersonalThenAnyOtherZeroPrice()
    {
        var now = Now;
        var free = new FabPrice(0, null, null, null);
        var promoted = new FabPrice(399.58m, 0, now.AddDays(-1), now.AddDays(1));
        var paid = new FabPrice(19.99m, null, null, null);
        FabListing Listing(FabPrice professional, FabPrice personal, FabPrice other) => new("Asset",
        [
            new FabLicense("personal", "Personal", "personal", personal),
            new FabLicense("cc0", "CC0", "other", other),
            new FabLicense("professional", "Professional", "professional", professional)
        ]);

        Assert.Equal("professional", Listing(promoted, free, free).Choose(null, now)!.OfferId);
        Assert.Equal("personal", Listing(paid, promoted, free).Choose(null, now)!.OfferId);
        Assert.Equal("other", Listing(paid, paid, free).Choose(null, now)!.OfferId);
        Assert.Null(Listing(paid, paid, paid).Choose(null, now));
        // A promotion counts only inside its window, and only at exactly 0; fresh prices replace the listing's copy.
        Assert.Null(Listing(promoted with { DiscountEnd = now }, paid, paid).Choose(null, now));
        Assert.Null(Listing(promoted with { DiscountStart = now.AddSeconds(1) }, paid, paid).Choose(null, now));
        Assert.Null(Listing(promoted with { DiscountedPrice = 0.01m }, paid, paid).Choose(null, now));
        Assert.Equal("personal", Listing(promoted, promoted, paid).Choose(new Dictionary<string, FabPrice> { ["professional"] = paid }, now)!.OfferId);
    }

    [Fact]
    public async Task PromotionToZeroGoesThroughCheckoutAndCountsOnceFabListsItAsOwned()
    {
        var owned = false;
        var promotion = new
        {
            price = 399.58, discountedPrice = 0, discountStartDate = "2026-12-01T15:00:00Z", discountEndDate = "2026-12-15T14:59:00Z"
        };
        var fab = new FakeFab(request => request.Path switch
        {
            var path when path.StartsWith("/i/users/me/listings-states") => Ok(new[]
                { new { uid = "promo", acquired = owned }, new { uid = "unsafe", acquired = false } }.Where(state => path.Contains(state.uid)).ToArray()),
            "/i/listings/promo" or "/i/listings/unsafe" => Ok(new
            {
                title = request.Path[12..],
                licenses = new object[]
                {
                    new { slug = "personal", name = "Personal", offerId = "personal-offer", priceTier = promotion },
                    new { slug = "professional", name = "Professional", offerId = "professional-offer", priceTier = promotion }
                }
            }),
            "/i/listings/promo/prices-infos" or "/i/listings/unsafe/prices-infos" => Ok(new
            {
                offers = new[] { "personal-offer", "professional-offer" }.Select(offerId => new
                {
                    offerId, price = 399.58, discountedPrice = 0.0, discountStartDate = "2026-12-01T15:00:00.000Z", discountEndDate = "2026-12-15T14:59:00.000Z"
                })
            }),
            _ => new FabWebResponse(404, "", null)
        });
        var checkout = new FakeCheckout(order =>
        {
            if (order.Uid == "unsafe")
                return new FabCheckoutResult(false, "结算单合计是 1，不是 0");
            owned = true;
            return new FabCheckoutResult(true, "Epic 回复 COMPLETED");
        });
        var run = new FabClaimRun(fab, Fast with { OwnershipPoll = TimeSpan.FromMilliseconds(5) }, checkout, () => Now);
        await run.ClaimAsync(["promo", "unsafe"], default);

        Assert.Equal((1, 1, 0), (run.Added, run.NeedsWeb, run.Failed));
        Assert.All(checkout.Orders, order => Assert.Equal("professional-offer", order.OfferId));
        Assert.DoesNotContain(fab.Requests, request => request.Method == "POST");
        Assert.Contains("0 元结算", Assert.Single(run.Items, item => item.Outcome == FabClaimOutcome.Added).Detail);
        Assert.Contains("合计是 1", Assert.Single(run.Items, item => item.Outcome == FabClaimOutcome.NeedsWeb).Detail);
    }

    [Fact]
    public async Task FullScanReadsToTheLastPageSavesEachPageAndResumes()
    {
        var fab = new FakeFab(request =>
        {
            if (request.Path.StartsWith("/i/listings/search"))
            {
                var page = request.Path.Contains("cursor=") ? int.Parse(request.Path[(request.Path.LastIndexOf('=') + 1)..]) : 0;
                var feed = request.Path.Contains("Quixel") ? "q" : "u";
                return Ok(new { results = new[] { new { uid = $"{feed}{page}" } }, cursors = new { next = page < 5 ? (page + 1).ToString() : null } });
            }
            var uid = request.Path[(request.Path.IndexOf('=') + 1)..];
            return Ok(new[] { new { uid, acquired = true } });
        });
        var saves = new List<string>();
        var progress = new FabScanProgress { StartedAt = Now };
        progress.Feeds["UE"] = new FabFeedState(null, 6, true);
        progress.Feeds["Quixel"] = new FabFeedState("3", 3, false);
        var run = new FabClaimRun(fab, Fast);
        await run.ScanAllFreeAsync(FabScanMode.Full, progress, saved => saves.Add($"{saved.Feeds["Quixel"].Cursor}/{saved.Feeds["Quixel"].Pages}"), default);

        var searches = fab.Requests.Where(request => request.Path.StartsWith("/i/listings/search")).Select(request => request.Path).ToList();
        Assert.DoesNotContain(searches, path => path.Contains("unreal-engine"));
        Assert.Equal(["3", "4", "5"], searches.Select(path => path[(path.LastIndexOf('=') + 1)..]));
        Assert.Equal(["4/4", "5/5", "/6"], saves);
        Assert.True(progress.Complete);
        Assert.Equal(3, run.Owned);
    }

    [Fact]
    public async Task RepeatedCursorStopsOnlyThatFeed()
    {
        var fab = new FakeFab(request => request.Path.StartsWith("/i/listings/search")
            ? Ok(new { results = Array.Empty<object>(), cursors = new { next = request.Path.Contains("Quixel") ? null : "same" } })
            : Ok(Array.Empty<object>()));
        var run = new FabClaimRun(fab, Fast);
        await run.ScanAllFreeAsync(FabScanMode.Full, null, null, default);

        Assert.Contains("重复的翻页位置", Assert.Single(run.Items).Detail);
        Assert.Contains(fab.Requests, request => request.Path.Contains("Quixel"));
    }

    [Fact]
    public async Task SignedOutFabStopsBeforeAnyClaim()
    {
        var fab = new FakeFab(_ => new FabWebResponse(401, """{"detail":"Authentication credentials were not provided."}""", null));
        var run = new FabClaimRun(fab, Fast);
        var error = await Assert.ThrowsAsync<FabFailure>(() => run.EnsureSignedInAsync(default));
        Assert.True(error.Expired);
        Assert.Single(fab.Requests);
    }

    private static FabWebResponse Ok(object value) => new(200, JsonSerializer.Serialize(value), null);

    private sealed class FakeCheckout(Func<FabCheckoutOrder, FabCheckoutResult> place) : IFabCheckout
    {
        public List<FabCheckoutOrder> Orders { get; } = [];

        public Task<FabCheckoutResult> CheckoutAsync(FabCheckoutOrder order, CancellationToken token)
        {
            lock (Orders) Orders.Add(order);
            return Task.FromResult(place(order));
        }
    }

    private sealed record Request(string Method, string Path, IReadOnlyDictionary<string, string>? Form, bool Csrf, TimeSpan Started);

    private sealed class FakeFab(Func<Request, Task<FabWebResponse>> respond) : IFabWebApi
    {
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly List<Request> _requests = [];

        public TimeSpan Elapsed => _clock.Elapsed;

        public FakeFab(Func<Request, FabWebResponse> respond) : this(request => Task.FromResult(respond(request))) { }

        public IReadOnlyList<Request> Requests
        {
            get { lock (_requests) return _requests.ToArray(); }
        }

        public Task<FabWebResponse> SendAsync(string method, string path, IReadOnlyDictionary<string, string>? form, bool csrf, CancellationToken token)
        {
            var request = new Request(method, path, form, csrf, _clock.Elapsed);
            lock (_requests) _requests.Add(request);
            return respond(request);
        }
    }
}
