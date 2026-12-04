using System.Diagnostics;
using System.Text.Json;
using DreamUnrealManager.Services;

namespace DreamUnrealManager.Tests;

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
        await run.ScanAllFreeAsync(default);

        var searches = fab.Requests.Where(request => request.Path.StartsWith("/i/listings/search")).Select(request => request.Path).ToList();
        Assert.Equal(4, searches.Count(path => path.Contains("channels=unreal-engine")));
        Assert.Equal(3, searches.Count(path => path.Contains("seller=Quixel")));
        Assert.DoesNotContain(searches, path => path.Contains("unity") || path.Contains("uefn"));
        Assert.Equal((1, 6), (run.Added, run.Owned));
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
