using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FollowupShopBehaviorTests
{
    [Fact]
    public void DailyTiersRelockAtBeijingFiveAndDoNotResetLifetimeOffers()
    {
        var config = EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetFollowupConfigVersion(63));
        var first = config.Offers.First(o => o.ResetsDaily && o.PrerequisiteShopItemId is null);
        var second = config.Offers.Single(o => o.ResetsDaily && o.PrerequisiteShopItemId == first.ShopItemId);
        var reset = ShopBusinessCalendar.GetNextResetUtc(new DateOnly(2026, 10, 12));
        var start = reset.AddDays(-1);
        var state = new EventShopPlayerState(100_000, new Dictionary<int, int> { [first.ShopItemId] = first.AccountLimit })
        {
            TimedPurchases = [new(Guid.NewGuid(), 1, Guid.NewGuid(), 63, first.ShopItemId,
                first.AccountLimit, 0, reset.AddSeconds(-1))]
        };
        Assert.Equal(first.AccountLimit, EventShopPolicy.PurchasedCount(config, first, state, start, reset.AddTicks(-1)));
        Assert.True(EventShopPolicy.IsOfferAvailable(config, second, state, start, reset.AddTicks(-1)));
        Assert.Equal(0, EventShopPolicy.PurchasedCount(config, first, state, start, reset));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, second, state, start, reset));
        Assert.Equal(first.AccountLimit, EventShopPolicy.PurchasedCount(config,
            first with { ResetsDaily = false }, state, start, reset));
    }

    [Fact]
    public void ExplicitWikiStockResetScalesToCompressedTimelineAndPreservesNewOrders()
    {
        var config = EventShopPolicy.GetConfig(LaunchEventShopCatalog.GetFollowupConfigVersion(59));
        var offer = config.Offers.First(o => o.StockResetsAfter is not null);
        var start = new DateTimeOffset(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);
        var end = start.AddDays(7);
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), 59, start, end, start, null, null);
        var reset = start + EventActivityProfileCatalog.Default.GetRequired(59).ScaleDelay(deployment, offer.StockResetsAfter!.Value);
        var state = new EventShopPlayerState(100_000, new Dictionary<int, int> { [offer.ShopItemId] = 2 })
        {
            TimedPurchases = [
                new(Guid.NewGuid(), 1, Guid.NewGuid(), 59, offer.ShopItemId, 1, 0, reset.AddTicks(-1)),
                new(Guid.NewGuid(), 1, Guid.NewGuid(), 59, offer.ShopItemId, 1, 0, reset)]
        };
        Assert.Equal(1, EventShopPolicy.PurchasedCount(config, offer, state, start, reset.AddTicks(-1), end));
        Assert.Equal(1, EventShopPolicy.PurchasedCount(config, offer, state, start, reset, end));
    }

    [Fact]
    public void AllExecutableWikiOffersHaveUniqueIdentitiesAndSupportedRewards()
    {
        var configs = EventActivityProfileCatalog.Default.Profiles.Where(p => p.EventGroupId > 5)
            .Select(p => EventShopPolicy.GetConfig(p.ShopConfigVersion)).ToArray();
        Assert.Equal(48, configs.Length);
        Assert.Equal(2048, configs.Sum(c => c.Offers.Count));
        Assert.All(configs, c =>
        {
            Assert.Equal(c.Offers.Count, c.Offers.Select(o => o.ShopItemId).Distinct().Count());
            Assert.All(c.Offers, LaunchEventShopCatalog.ValidateReward);
        });
    }
}
