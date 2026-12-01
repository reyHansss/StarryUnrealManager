using DreamUnrealManager.Services;

namespace DreamUnrealManager.Tests;

public sealed class FabPromotionTests
{
    private const string First = "/listings/00000000-0000-0000-0000-000000000001";
    private const string Second = "/listings/00000000-0000-0000-0000-000000000002";
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 18, 0, 0, TimeSpan.Zero);
    private static string Preview(params string[] paths) => System.Text.Json.JsonSerializer.Serialize(new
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
    public void AutomationStaysOnItsExactFabDocument(string url, bool matches) =>
        Assert.Equal(matches, FabPromotion.Matches(url, FabPromotion.Path));

    [Fact]
    public void DirectFreeRequiresConfirmationAndAnExplicitOwnershipChange()
    {
        var item = new FabPromotionItem(Guid.NewGuid(), "Free asset");
        HashSet<Guid> attempted = [];
        Assert.False(item.Observe(FabPromotionPage.DirectFree, false, attempted));
        Assert.Empty(attempted);
        Assert.True(item.Observe(FabPromotionPage.DirectFree, true, attempted));
        Assert.False(item.Observe(FabPromotionPage.Submitted, true, attempted));
        Assert.Equal(FabPromotionResult.Pending, item.Result);
        Assert.False(item.Observe(FabPromotionPage.DirectFree, true, attempted));
        Assert.False(item.Observe(FabPromotionPage.Owned, true, attempted));
        Assert.Equal(FabPromotionResult.Added, item.Result);
    }

    [Fact]
    public void FirstOwnershipObservationSkipsAnExistingAsset()
    {
        var item = new FabPromotionItem(Guid.NewGuid(), "Owned asset");
        HashSet<Guid> attempted = [];
        Assert.False(item.Observe(FabPromotionPage.Owned, false, attempted));
        Assert.False(item.Observe(FabPromotionPage.DirectFree, true, attempted));
        Assert.Equal(FabPromotionResult.AlreadyOwned, item.Result);
        Assert.Empty(attempted);
    }

    [Theory]
    [InlineData("\"Discount\"", false)]
    [InlineData("\"ChooseLicense\"", false)]
    [InlineData("\"SignedOut\"", false)]
    [InlineData("\"Blocked\"", false)]
    [InlineData("\"Paid\"", true)]
    [InlineData("null", true)]
    [InlineData("{\"total\":0,\"due\":0}", true)]
    public void CheckoutAndAmbiguousPagesNeverAuthorizeASubmission(string dom, bool failed)
    {
        var item = new FabPromotionItem(Guid.NewGuid(), "Manual asset");
        HashSet<Guid> attempted = [];
        Assert.False(item.Observe(FabPromotion.ParseListing(dom), true, attempted));
        Assert.Equal(failed ? FabPromotionResult.Failed : FabPromotionResult.Pending, item.Result);
        Assert.Empty(attempted);
    }

    [Fact]
    public void ADiscountIsAddedOnlyAfterFabListsItAsSaved()
    {
        var item = new FabPromotionItem(Guid.NewGuid(), "Discounted asset");
        HashSet<Guid> attempted = [];
        Assert.False(item.Observe(FabPromotionPage.Discount, true, attempted));
        Assert.False(item.Observe(FabPromotionPage.Blocked, true, attempted));
        Assert.Equal(FabPromotionResult.Pending, item.Result);
        Assert.False(item.Observe(FabPromotionPage.Owned, true, attempted));
        Assert.Equal(FabPromotionResult.Added, item.Result);
        Assert.Empty(attempted);
    }
}
