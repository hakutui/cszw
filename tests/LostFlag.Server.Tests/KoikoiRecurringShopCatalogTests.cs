using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class KoikoiRecurringShopCatalogTests
{
    [Fact]
    public void OnlyApprovedWeeklyStaminaAndMonthlyMaterialsArePublished()
    {
        var offers = KoikoiRecurringShopCatalog.Offers;
        Assert.Equal(4, offers.Count);
        Assert.Equal(4, offers.Select(x => x.ItemId).Distinct().Count());
        Assert.All(offers, offer =>
        {
            Assert.DoesNotContain(offer.ItemId, offers.Select(x => x.GrantedItemId));
            Assert.Equal(1, offer.RewardCount);
            Assert.True(offer.ItemId > 0);
        });
        var weekly = Assert.Single(offers, x => x.Period == KoikoiShopPeriod.Weekly);
        Assert.Equal(1000004, weekly.GrantedItemId);
        Assert.Equal(300, weekly.Price);
        Assert.Equal(3, weekly.PlayerLimit);
        Assert.Equal(101, weekly.Category);
        Assert.Equal(2, weekly.ResetType);
        var monthly = offers.Where(x => x.Period == KoikoiShopPeriod.Monthly).ToArray();
        Assert.Equal(new long[] { 4000803, 4000903, 4001003 }, monthly.Select(x => x.GrantedItemId));
        Assert.All(monthly, offer =>
        {
            Assert.Equal(10000, offer.Price);
            Assert.Equal(1, offer.PlayerLimit);
            Assert.Equal(102, offer.Category);
            Assert.Equal(3, offer.ResetType);
        });
    }

    [Theory]
    [InlineData(KoikoiShopPeriod.Weekly, "2026-11-02T04:59:59+08:00", "2026-10-26T05:00:00+08:00")]
    [InlineData(KoikoiShopPeriod.Weekly, "2026-11-02T05:00:00+08:00", "2026-11-02T05:00:00+08:00")]
    [InlineData(KoikoiShopPeriod.Monthly, "2026-11-01T04:59:59+08:00", "2026-10-01T05:00:00+08:00")]
    [InlineData(KoikoiShopPeriod.Monthly, "2026-11-01T05:00:00+08:00", "2026-11-01T05:00:00+08:00")]
    [InlineData(KoikoiShopPeriod.Monthly, "2027-01-01T05:00:00+08:00", "2027-01-01T05:00:00+08:00")]
    public void PeriodStartsAtTheBeijingFiveOclockBoundary(KoikoiShopPeriod period, string now, string expected) =>
        Assert.Equal(DateTimeOffset.Parse(expected), KoikoiRecurringShopCatalog.PeriodStart(period, DateTimeOffset.Parse(now)));

    [Fact]
    public void PurchaseKeysSeparateOfferUserPeriodAndPartialPurchase()
    {
        var offer = KoikoiRecurringShopCatalog.Offers[0];
        var start = DateTimeOffset.Parse("2026-10-26T05:00:00+08:00");
        var keys = new[]
        {
            KoikoiRecurringShopCatalog.PurchaseKey(1, offer, start, 0),
            KoikoiRecurringShopCatalog.PurchaseKey(2, offer, start, 0),
            KoikoiRecurringShopCatalog.PurchaseKey(1, offer, start.AddDays(7), 0),
            KoikoiRecurringShopCatalog.PurchaseKey(1, offer, start, 1),
            KoikoiRecurringShopCatalog.PurchaseKey(1, KoikoiRecurringShopCatalog.Offers[1], start, 0)
        };
        Assert.Equal(keys.Length, keys.Distinct().Count());
    }
}
