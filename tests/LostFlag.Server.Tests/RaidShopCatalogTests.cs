using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RaidShopCatalogTests
{
    private static JsonObject Source()
    {
        using var stream = typeof(SpecializedGameplayShopCatalog).Assembly
            .GetManifestResourceStream("LostFlag.RaidWikiShops")!;
        return JsonNode.Parse(stream)!.AsObject();
    }

    [Fact]
    public void AllSeventeenPeriodsAccountForEveryWikiProductRowWithoutInventingPieces()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        var source = Source();
        var periods = source["periods"]!.AsArray();
        var unresolved = source["unresolvedRows"]!.AsArray();
        Assert.Equal(648, catalog.Offers.Count(offer => offer.RaidId.HasValue));
        Assert.Equal(34, unresolved.Count);
        Assert.Equal(690, periods.Sum(period => period!["sourceRowCount"]!.GetValue<int>()));
        var expected = new[] { 35, 35, 35, 35, 37, 37, 37, 37, 35, 35, 35, 35, 35, 35, 35, 39, 84 };
        for (var raidId = 1; raidId <= 17; raidId++)
        {
            var offers = catalog.ForRaid(raidId);
            var period = periods.Single(row => row!["raidId"]!.GetValue<int>() == raidId)!;
            Assert.Equal(expected[raidId - 1], offers.Count);
            Assert.Equal(2, unresolved.Count(row => row!["raidId"]!.GetValue<int>() == raidId));
            Assert.Equal(offers.Count + 2, period["sourceRowCount"]!.GetValue<int>());
            Assert.Equal(period["offerIds"]!.AsArray().Select(id => id!.GetValue<int>()), offers.Select(offer => offer.ShopItemId));
            Assert.Equal(new[] { 201, 202 }, offers.Select(offer => offer.ShopCategory).Distinct().Order());
            Assert.All(offers, offer =>
            {
                Assert.Equal(raidId, offer.RaidId);
                Assert.Null(offer.TotalWarId);
                Assert.True(offer.Price > 0 && offer.Limit >= 0 && offer.RewardAmount > 0);
                Assert.True(PlayerAssetPolicy.IsSupported(offer.RewardType, offer.EquipmentId) || offer.RewardType == 2501);
                Assert.DoesNotContain(offer.RewardType, new[] { 7011, 7012 });
            });
        }
        Assert.Empty(catalog.ForRaid(0));
        Assert.Empty(catalog.ForRaid(18));
        Assert.Equal(catalog.Offers.Count, catalog.Offers.Select(offer => offer.ShopItemId).Distinct().Count());
        Assert.All(unresolved, row =>
        {
            Assert.Contains("跡形", row!["label"]!.GetValue<string>());
            Assert.Equal(8, row["limit"]!.GetValue<int>());
            Assert.True(row["price"]!.GetValue<int>() > 0);
            Assert.False(row.AsObject().ContainsKey("shopItemId"));
            Assert.Equal(new[] { 7011, 7012 }, row["nativeRewardTypes"]!.AsArray().Select(value => value!.GetValue<int>()));
        });
    }

    [Fact]
    public void EachPeriodUsesItsOwnEconomicsAndCompleteContributionAndIncenseStaples()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        foreach (var raidId in Enumerable.Range(1, 17))
        {
            var offers = catalog.ForRaid(raidId);
            var contribution = offers.Where(offer => offer.ShopCategory == 201).ToArray();
            var incense = offers.Where(offer => offer.ShopCategory == 202).ToArray();
            var awakening = contribution.Single(offer => offer.EquipmentId == 2000001);
            Assert.Equal((1000L, 50, 10), (awakening.Price, awakening.Limit, awakening.RewardAmount));
            Assert.Equal((500L, 100), contribution.Where(offer => offer.EquipmentId == 5000001)
                .Select(offer => (offer.Price, offer.Limit)).Single());
            var skillPoints = contribution.Single(offer => offer.RewardType == 3201);
            Assert.Equal((0, 100, 10L, 0), (skillPoints.EquipmentId, skillPoints.RewardAmount, skillPoints.Price, skillPoints.Limit));
            Assert.Equal((5L, 50, 10), incense.Where(offer => offer.EquipmentId == 2000001)
                .Select(offer => (offer.Price, offer.Limit, offer.RewardAmount)).Single());
            Assert.Equal((1L, 0), incense.Where(offer => offer.EquipmentId == 1000002)
                .Select(offer => (offer.Price, offer.Limit)).Single());
            foreach (var id in new[] { 4001603, 4001003, 4000903, 4000803 })
            {
                var tiers = contribution.Where(offer => offer.EquipmentId == id).ToArray();
                Assert.Equal(raidId >= 16 ? new long[] { 3000, 5000, 10000, 30000 } : new long[] { 3000, 5000, 10000 },
                    tiers.Select(offer => offer.Price));
                Assert.All(tiers, offer => Assert.Equal(10, offer.Limit));
                Assert.Null(tiers[0].RequiresItemId);
                for (var tier = 1; tier < tiers.Length; tier++)
                    if (raidId == 12) Assert.Null(tiers[tier].RequiresItemId); // Native Wiki gives independent stocks in this period.
                    else Assert.Equal(tiers[tier - 1].ShopItemId, tiers[tier].RequiresItemId);
            }
            foreach (var offer in offers.Where(offer => offer.RequiresItemId.HasValue))
            {
                var prerequisite = offers.Single(candidate => candidate.ShopItemId == offer.RequiresItemId);
                Assert.True(prerequisite.Limit > 0);
                Assert.Equal(prerequisite.EquipmentId, offer.EquipmentId);
                Assert.Equal(prerequisite.ShopCategory, offer.ShopCategory);
            }
        }
    }

    [Fact]
    public void OnlyExplicitWikiCarryOverReusesMirrorIdsAndLatestShelfHasNoAccumulatedMirrors()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        for (var earlier = 1; earlier <= 4; earlier++)
        {
            var original = catalog.ForRaid(earlier).Where(offer => offer.ShopCategory == 202 && offer.EquipmentId is > 30000 and < 32000).ToArray();
            var carried = catalog.ForRaid(earlier + 4);
            Assert.Equal(2, original.Length);
            Assert.All(original, offer => Assert.Contains(carried, candidate => candidate.ShopItemId == offer.ShopItemId));
        }
        Assert.DoesNotContain(catalog.ForRaid(2), offer => offer.ShopItemId == 140010001);
        Assert.DoesNotContain(catalog.ForRaid(9), offer => offer.ShopItemId == 140010001);
        Assert.Equal(new[] { 140160001, 140160002 }, catalog.ForRaid(16)
            .Where(offer => offer.EquipmentId == 31366).Select(offer => offer.ShopItemId));
        var latest = catalog.ForRaid(17);
        Assert.Equal(72, latest.Count(offer => offer.ShopCategory == 201));
        Assert.Equal(12, latest.Count(offer => offer.ShopCategory == 202));
        Assert.DoesNotContain(latest, offer => offer.ShopCategory == 202 && offer.EquipmentId is > 30000 and < 32000);
        Assert.DoesNotContain(latest, offer => offer.ShopItemId == 140160001);
        Assert.Equal((31366, 3000L, 10), latest.Where(offer => offer.ShopItemId == 130170004)
            .Select(offer => (offer.EquipmentId, offer.Price, offer.Limit)).Single());
        Assert.Equal(31058, latest.Single(offer => offer.ShopItemId == 130170024).EquipmentId);
        Assert.Equal(26, latest.Count(offer => offer.EquipmentId is >= 20095138 and <= 20095163));
    }

    [Fact]
    public void ContributionCurrencyIsBoundToEachNativeEventGroupInTheProjection()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        foreach (var period in Source()["periods"]!.AsArray())
        {
            var raidId = period!["raidId"]!.GetValue<int>();
            var group = period["eventGroupId"]!.GetValue<int>();
            foreach (var offer in catalog.ForRaid(raidId))
            {
                var native = offer.ToNativeItem(eventGroupId: group);
                Assert.Equal(raidId.ToString(), native["raid_id"]!.GetValue<string>());
                Assert.Equal(group.ToString(), native["event_group_id"]!.GetValue<string>());
                Assert.Equal(offer.ShopCategory == 201 ? "1031" : "7001", native["use_item_type"]!.GetValue<string>());
                Assert.Equal(offer.ShopCategory == 201 ? group.ToString() : "0", native["use_item_id"]!.GetValue<string>());
                Assert.Equal(offer.Price.ToString(), native["use_item_price"]!.GetValue<string>());
                Assert.Equal(offer.Limit.ToString(), native["limit_count"]!.GetValue<string>());
            }
        }
    }
}
