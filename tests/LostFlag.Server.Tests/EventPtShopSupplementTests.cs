using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventPtShopSupplementTests
{
    [Fact]
    public void ApprovedMirrorsStayInstancesAtExactPriceAndSingleStock()
    {
        var equipment = EquipmentProgressionCatalog.LoadFromContentRoot(AppContext.BaseDirectory);
        var count = 0;
        foreach (var group in new[] { 5, 9, 11, 13, 17, 21, 25, 29, 33, 37, 41, 45, 47, 49, 51, 53, 55, 57, 59, 61, 63, 65, 69, 72, 75, 77, 78, 80, 83, 84, 87, 91, 93 })
        {
            var version = group == 5 ? EventShopPolicy.LaunchEvent5SharedV2 : LaunchEventShopCatalog.GetFollowupConfigVersion(group);
            var config = EventShopPolicy.GetConfigForEventGroup(version, group,
                EventPtShopPriceBoundary.AddTicks(-1));
            foreach (var offer in config.Offers.Where(o => EventPtShopSupplements.IsSupplement(o.ShopItemId)))
            {
                count++;
                Assert.Equal(10000, offer.PriceAmount);
                Assert.Equal(1, offer.AccountLimit);
                Assert.Equal(1, offer.RewardAmount);
                Assert.True(EventShopPolicy.IsNativeEquipmentInstance(2501, offer.RewardAssetId));
                Assert.Contains(equipment.Equipments, e => e.EquipmentId == offer.RewardAssetId && e.Rarity is 2 or 3);
                Assert.Null(offer.AvailableAfterDeploymentStart);
                Assert.Null(offer.PrerequisiteShopItemId);
            }
        }
        Assert.Equal(72, count);
        Assert.False(EventShopPolicy.IsNativeEquipmentInstance(2501, 32001));
        Assert.False(EventShopPolicy.IsNativeEquipmentInstance(2501, 99999));
    }

    private static DateTimeOffset EventPtShopPriceBoundary =>
        new(2026, 10, 29, 16, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(-1, 10000)]
    [InlineData(0, 50000)]
    [InlineData(1, 50000)]
    public void NewEventMirrorPriceUsesDeploymentStartAndRetainsEveryOtherField(long ticks, long price)
    {
        foreach (var group in new[] { 5, 9, 11, 17, 25, 65, 93 })
        {
            var version = group == 5 ? EventShopPolicy.LaunchEvent5SharedV2 :
                LaunchEventShopCatalog.GetFollowupConfigVersion(group);
            var previous = EventShopPolicy.GetConfigForEventGroup(version, group,
                EventPtShopPriceBoundary.AddTicks(-1));
            var actual = EventShopPolicy.GetConfigForEventGroup(version, group,
                EventPtShopPriceBoundary.AddTicks(ticks));
            Assert.Equal(previous.Offers.Count, actual.Offers.Count);
            Assert.Contains(actual.Offers, o => EventPtShopSupplements.IsSupplement(o.ShopItemId));
            foreach (var (before, after) in previous.Offers.Zip(actual.Offers))
                Assert.Equal(EventPtShopSupplements.IsSupplement(before.ShopItemId)
                    ? before with { PriceAmount = price } : before, after);
            Assert.All(EventShopPolicy.GetConfig(version).Offers.Where(o =>
                EventPtShopSupplements.IsSupplement(o.ShopItemId)), o => Assert.Equal(10000, o.PriceAmount));
        }
    }
}
