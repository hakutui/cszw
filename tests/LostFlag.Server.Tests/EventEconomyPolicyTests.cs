using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventEconomyPolicyTests
{
    [Fact]
    public void CurrentGroupThreeAndSubsequentDeploymentsReceiveExpandedEconomy()
    {
        var currentStart = new DateTimeOffset(2026, 10, 8, 15, 52, 43, TimeSpan.Zero);
        Assert.Equal(1, EventEconomyPolicy.PointMultiplier(currentStart.AddDays(-7)));
        Assert.Equal(2, EventEconomyPolicy.PointMultiplier(currentStart));
        Assert.Equal(2, EventEconomyPolicy.PointMultiplier(currentStart.AddDays(7)));
        var source = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent3SharedV2);
        var expanded = EventShopPolicy.GetConfigForEventGroup(EventShopPolicy.LaunchEvent3SharedV2, 3, currentStart);
        foreach (var (before, after) in source.Offers.Zip(expanded.Offers))
            Assert.Equal(ExpectedCurrentOffer(before), after);
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    public void DeploymentBoundaryControlsAllStagePointsBeforeBonusRounding(int seconds, int multiplier)
    {
        var start = EventEconomyPolicy.EffectiveFromUtc.AddSeconds(seconds);
        var catalog = RecoveredEventPointCatalog.LoadFromContentRoot(Path.Combine(AppContext.BaseDirectory, "Content"));
        foreach (var rule in catalog.Rules)
            Assert.Equal(rule.BaseEventPoint * multiplier,
                EventPointBonusPolicy.Calculate(rule, [], deploymentStartsAtUtc: start));

        // 15 + 50% historically floors to 22. Doubling the base must yield 45, not 44.
        var first = catalog.Rules.Single(r => r.StageId == 5001101);
        Assert.Equal(multiplier == 1 ? 22 : 45, EventPointBonusPolicy.Calculate(
            first, [new BattleDeckPositionSnapshot(1, 901)], deploymentStartsAtUtc: start));
        Assert.Equal(15, EventPointBonusPolicy.Calculate(first, []));
    }

    [Fact]
    public void FutureShopsMultiplyOnlyFiniteLimitsAndKeepSourceCatalogImmutable()
    {
        foreach (var group in Enumerable.Range(1, 5))
        foreach (var version in new[] { $"launch-event-{group}-wiki-v1", LaunchEventShopCatalog.GetSharedConfigVersion(group) })
        {
            var original = EventShopPolicy.GetConfig(version);
            var old = EventShopPolicy.GetConfigForEventGroup(version, group, EventEconomyPolicy.EffectiveFromUtc.AddTicks(-1));
            var future = EventShopPolicy.GetConfigForEventGroup(version, group, EventEconomyPolicy.EffectiveFromUtc);
            Assert.Same(original, old);
            Assert.Equal(original.Offers.Count, future.Offers.Count);
            foreach (var (before, after) in original.Offers.Zip(future.Offers))
                Assert.Equal(ExpectedCurrentOffer(before), after);
            Assert.Same(original, EventShopPolicy.GetConfig(version));
        }
    }

    [Fact]
    public void FutureShopTierUnlockWaitsForExpandedPreviousTier()
    {
        var config = EventShopPolicy.GetConfigForEventGroup(EventShopPolicy.LaunchEvent3SharedV2, 3,
            EventEconomyPolicy.EffectiveFromUtc);
        var next = config.Offers.First(o => o.PrerequisiteShopItemId is not null);
        var first = config.Offers.Single(o => o.ShopItemId == next.PrerequisiteShopItemId);
        var counts = new Dictionary<int, int> { [first.ShopItemId] = first.AccountLimit - 1 };
        var state = new EventShopPlayerState(1000000, counts);
        Assert.False(EventShopPolicy.IsOfferAvailable(config, next, state,
            EventEconomyPolicy.EffectiveFromUtc, EventEconomyPolicy.EffectiveFromUtc.AddDays(30)));
        counts[first.ShopItemId]++;
        Assert.True(EventShopPolicy.IsOfferAvailable(config, next, state,
            EventEconomyPolicy.EffectiveFromUtc, EventEconomyPolicy.EffectiveFromUtc.AddDays(30)));
    }

    private static EventShopOffer ExpectedCurrentOffer(EventShopOffer offer) =>
        EventPtShopSupplements.IsSupplement(offer.ShopItemId) ? offer :
        offer.RewardAssortmentType == 2201 &&
        offer.RewardAssetId is 4_000_101 or 4_000_201 or 4_000_301 or 4_000_401 or
            4_000_501 or 4_000_601 or 4_000_701
            ? offer with { AccountLimit = offer.HasAccountLimit ? Math.Max(300, offer.AccountLimit * 10) : offer.AccountLimit }
            : offer with { AccountLimit = offer.HasAccountLimit ? offer.AccountLimit * 10 : offer.AccountLimit };
}
