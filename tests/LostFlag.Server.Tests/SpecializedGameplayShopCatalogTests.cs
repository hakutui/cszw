using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayShopCatalogTests
{
    [Fact]
    public void PtMirrorSupplementsAreExplicitPeriodBoundAndNeverPublishWithoutPrices()
    {
        var values = new Dictionary<string, string?>
        {
            ["TotalWarPtShop:Offers:0:ShopItemId"] = "980000001", ["TotalWarPtShop:Offers:0:ShopCategory"] = "301",
            ["TotalWarPtShop:Offers:0:TotalWarId"] = "1", ["TotalWarPtShop:Offers:0:EquipmentId"] = "21059",
            ["TotalWarPtShop:Offers:0:Price"] = "100", ["TotalWarPtShop:Offers:0:Limit"] = "1"
        };
        SpecializedGameplayShopCatalog Load() => new(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
        var catalog = Load();
        Assert.Equal(1032, Assert.Single(catalog.ForTotalWar(1), o => o.ShopItemId == 980000001).CurrencyType);
        Assert.DoesNotContain(catalog.ForTotalWar(2), o => o.ShopItemId == 980000001);
        Assert.DoesNotContain(new SpecializedGameplayShopCatalog().Offers, o => o.ShopItemId == 980000001);
        foreach (var invalid in new[] { ("Price", "0"), ("TotalWarId", "6"), ("ShopCategory", "302"),
                     ("RewardType", "2102"), ("Limit", "0"), ("PaymentType", "11001"), ("ResetInSecondHalf", "true"),
                     ("EquipmentId", "999999"), ("EquipmentId", "32001"), ("EquipmentId", "11001") })
        {
            var key = "TotalWarPtShop:Offers:0:" + invalid.Item1;
            var existed = values.TryGetValue(key, out var prior);
            values[key] = invalid.Item2;
            Assert.Throws<InvalidOperationException>(() => Load());
            if (existed) values[key] = prior; else values.Remove(key);
        }
    }
    [Fact]
    public void EveryPeriodHasSpendableIncenseDustAndOnlyItsOwnNativePieceGenerators()
    {
        var native = new RecoveredTotalWarCatalog(JsonNode.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Content", RecoveredTotalWarCatalog.FileName)))!.AsObject());
        var shop = new SpecializedGameplayShopCatalog();
        Assert.Equal(478, shop.Offers.Count(o => o.TotalWarId.HasValue));
        var periodCounts = new[] { 87, 96, 100, 93, 102 };
        foreach (var period in native.TotalWarIds)
        {
            var offers = shop.ForTotalWar(period);
            Assert.Equal(periodCounts[period - 1], offers.Count);
            Assert.Equal(new[] { 301, 302, 303 }, offers.Select(o => o.ShopCategory).Distinct().Order());
            Assert.Contains(offers, o => o.ShopCategory == 302 && o.RewardType == 2201);
            Assert.Contains(offers, o => o.ShopCategory == 303 && o.RewardType == 3201);
            foreach (var offer in offers.Where(o => o.RewardType == 11012))
                Assert.Contains(native.PieceRandomGenerators, row => row["id"]!.ToString() == offer.EquipmentId.ToString()
                    && row["totalwar_id"]!.ToString() == period.ToString());
        }
    }

    [Fact]
    public void KeepsRecoveredNativeProductCountsAndSelectedEventIdentities()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        var mirrors = catalog.Offers.Where(item => item.RewardType == 2501 && item.EquipmentId is > 30000 and < 32000).ToArray();
        Assert.Equal(catalog.Offers.Count, catalog.Offers.Select(item => item.ShopItemId).Distinct().Count());
        Assert.Equal(412, catalog.Offers.Count(item => item.ShopCategory == 201));
        Assert.Equal(236, catalog.Offers.Count(item => item.ShopCategory == 202));
        Assert.Equal(39, catalog.Offers.Count(item => item.ShopCategory == 9));
        var latestRaid = catalog.ForRaid(17);
        Assert.Equal(84, latestRaid.Count);
        Assert.Equal(12, latestRaid.Count(item => item.ShopCategory == 202));
        Assert.All(latestRaid, item => Assert.Equal(17, item.RaidId));
        Assert.Equal(31366, latestRaid.Single(item => item.ShopItemId == 130170004).EquipmentId);
        Assert.Equal(3000, latestRaid.Single(item => item.ShopItemId == 130170004).Price);
        Assert.Equal(31058, latestRaid.Single(item => item.ShopItemId == 130170024).EquipmentId);
        Assert.Equal(new[] { 140160001, 140160002 }, catalog.ForRaid(16).Where(item => item.EquipmentId == 31366).Select(item => item.ShopItemId));
        Assert.DoesNotContain(latestRaid, item => item.ShopItemId == 140160001);
        Assert.Equal(new[] { 900010158, 900010159, 900030058, 900030059 }, catalog.ForTotalWar(5).Where(item => item.ShopItemId < 970000000).Select(item => item.ShopItemId));
        Assert.All(mirrors, item => Assert.True(item.Price > 0 && item.Limit > 0));
        Assert.Equal("user-approved-local-compatibility", SpecializedGameplayShopCatalog.PriceOrigin);
        Assert.Equal(new long[] { 30, 60 }, catalog.ForTotalWar(5).Where(item => item.ShopCategory == 302 && item.ShopItemId < 970000000).Select(item => item.Price));
    }

    [Theory]
    [InlineData(201, 1031)]
    [InlineData(202, 7001)]
    [InlineData(301, 1032)]
    [InlineData(302, 11001)]
    [InlineData(303, 1033)]
    [InlineData(9, 1040)]
    public void NativeCurrencyAndLimitFieldsAreStrings(int category, int currency)
    {
        var item = new SpecializedGameplayShopCatalog().Offers.First(item => item.ShopCategory == category && item.RewardType == 2501);
        var native = item.ToNativeItem();
        Assert.Equal(currency.ToString(), native["use_item_type"]!.GetValue<string>());
        Assert.Equal("2501", native["sale_any_type"]!.GetValue<string>());
        Assert.Equal(item.ShopItemId.ToString(), native["id"]!.GetValue<string>());
        Assert.Equal(category.ToString(), native["shop_category"]!.GetValue<string>());
        var limit = SpecializedGameplayShopService.LimitItem(item, 1);
        Assert.Equal(item.ShopItemId.ToString(), limit["shop_item_id"]!.GetValue<string>());
        Assert.Equal("0", limit["minigame_shop_item_id"]!.GetValue<string>());
        Assert.Equal(item.RaidId.HasValue ? item.ShopItemId.ToString() : "0", limit["raid_shop_item_id"]!.GetValue<string>());
        Assert.Equal(item.TotalWarId.HasValue ? item.ShopItemId.ToString() : "0", limit["totalwar_shop_item_id"]!.GetValue<string>());
        Assert.Equal("1", limit["count"]!.GetValue<string>());
    }

    [Fact]
    public void KeepsAshDistinctAndProjectsNativeRescueMirrorIdentities()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        Assert.Equal(1033, SpecializedGameplayShopCatalog.CurrencyForCategory(303));
        Assert.Contains(catalog.Offers, item => item.ShopCategory == 303 && item.Price == 9000 && item.RewardType == 11012);
        var rescue = catalog.ForRescue().Where(item => item.ShopItemId < 960000000).ToArray();
        Assert.Equal(Enumerable.Range(180010004, 35), rescue.Select(item => item.ShopItemId));
        Assert.Equal(31016, rescue[0].EquipmentId);
        Assert.Equal(31365, rescue[^1].EquipmentId);
        Assert.All(rescue, item =>
        {
            Assert.Equal("0", item.ToNativeItem()["raid_id"]!.GetValue<string>());
            Assert.Equal("0", item.ToNativeItem()["totalwar_id"]!.GetValue<string>());
        });
    }

    [Fact]
    public void RescueEquipmentCostsFiveHundredWithoutChangingConsumablesOrOtherShops()
    {
        var catalog = new SpecializedGameplayShopCatalog();
        var rescue = catalog.ForRescue();
        var equipment = rescue.Where(item => item.ShopItemId < 960000000).ToArray();
        Assert.Equal(35, equipment.Length);
        Assert.All(equipment, item =>
        {
            Assert.Equal(500L, item.Price);
            Assert.Equal(SpecializedGameplayShopCatalog.LocalLimit, item.Limit);
        });
        var consumables = rescue.Where(item => item.ShopItemId >= 960000000 && item.RewardType != CharacterShopCatalog.UnitType).ToArray();
        Assert.Equal(new[] { 960090001, 960090002, 960090003 }, consumables.Select(item => item.ShopItemId));
        Assert.Equal(new long[] { 10, 10, 50 }, consumables.Select(item => item.Price));
        Assert.All(consumables, item => Assert.Equal(0, item.Limit));
        Assert.Equal(500L, SpecializedGameplayShopCatalog.LocalPrice);
        Assert.Equal(3000L, catalog.ForRaid(17).Single(item => item.ShopItemId == 130170004).Price);
        Assert.Equal(new long[] { 30, 60 }, catalog.ForTotalWar(5)
            .Where(item => item.ShopCategory == 302 && item.ShopItemId < 970000000).Select(item => item.Price));
        Assert.Contains(catalog.Offers, item => item.ShopCategory == 303 && item.Price == 9000 && item.RewardType == 11012);
    }

    [Fact]
    public void GenericShopDispatchRecognizesNativeRescueCategoryStringsAndIntegers()
    {
        Assert.True(ShopEndpoints.RequestsRescueShop(new JsonObject { ["shop_category"] = "9" }, true));
        Assert.True(ShopEndpoints.RequestsRescueShop(new JsonObject { ["shop_category"] = 9 }, true));
        Assert.True(ShopEndpoints.RequestsRescueShop(new JsonObject { ["shop_categories"] = new JsonArray("1", "9") }, false));
        Assert.True(ShopEndpoints.RequestsRescueShop(new JsonObject { ["shop_categories"] = new JsonArray(1, 9) }, false));
        Assert.False(ShopEndpoints.RequestsRescueShop(new JsonObject { ["shop_category"] = "5" }, true));
        Assert.False(ShopEndpoints.RequestsRescueShop(new JsonObject { ["shop_categories"] = new JsonArray("1", "3") }, false));
    }

    [Fact]
    public void PurchaseNumbersAcceptNativeStringsAndIntegersButRejectInvalidValues()
    {
        Assert.Equal(17, SpecializedGameplayShopService.Number(new JsonObject { ["raid_id"] = "17" }, "raid_id"));
        Assert.Equal(17, SpecializedGameplayShopService.Number(new JsonObject { ["raid_id"] = 17 }, "raid_id"));
        foreach (var invalid in new[] { "0", "-1", "1.5", "2147483648", " 1", "" })
        {
            var error = Assert.Throws<ProtocolException>(() => SpecializedGameplayShopService.Number(
                new JsonObject { ["purchase_num"] = invalid }, "purchase_num"));
            Assert.Equal("invalid_specialized_shop_body", error.Code);
        }
    }
}
