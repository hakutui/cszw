using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinCommonKeyShopCatalogTests
{
    [Fact]
    public void ApprovedOfferUsesNativeMonthlyCoinPurchaseFields()
    {
        var item = RuinCommonKeyShopCatalog.Item();
        Assert.Equal("940410001", Text(item, "id"));
        Assert.Equal("940410001", Text(item, "shop_item_id"));
        Assert.Equal("3", Text(item, "shop_category"));
        Assert.Equal("1000", Text(item, "use_item_type"));
        Assert.Equal("0", Text(item, "use_item_id"));
        Assert.Equal("100", Text(item, "use_item_price"));
        Assert.Equal("2201", Text(item, "sale_any_type"));
        Assert.Equal("40020001", Text(item, "sale_any_id"));
        Assert.Equal("1", Text(item, "sale_any_num"));
        Assert.Equal("10", Text(item, "limit_count"));
        Assert.Equal("3", Text(item, "reset_type"));
        Assert.Equal("0", Text(item, "event_group_id"));
        // Native item rewards resolve their icon from sale_any_id.
        Assert.Equal(string.Empty, Text(item, "image_path"));
        Assert.DoesNotContain(new RuinKeyShopCatalog().Offers,
            offer => offer.ShopItemId == RuinCommonKeyShopCatalog.OfferId);
    }

    [Fact]
    public void NativeLimitAndAvailabilityReflectTheCurrentMonthlyCount()
    {
        foreach (var purchased in new[] { 0, 9, 10 })
        {
            var item = RuinCommonKeyShopCatalog.Item(purchased);
            Assert.Equal(purchased.ToString(), Text(item, "bought_count"));
            Assert.Equal(purchased < 10 ? "1" : "0", Text(item, "enable_item"));
            var limit = RuinCommonKeyShopCatalog.Limit(purchased);
            Assert.Equal("940410001", Text(limit, "shop_item_id"));
            Assert.Equal(purchased.ToString(), Text(limit, "count"));
            Assert.Null(limit["event_shop_item_id"]);
        }
    }

    [Fact]
    public void MonthChangesAtJstFirstDayFiveAmIncludingLeapYearAndYearRollover()
    {
        foreach (var boundary in new[]
        {
            new DateTimeOffset(2026, 11, 1, 5, 0, 0, TimeSpan.FromHours(9)),
            new DateTimeOffset(2027, 1, 1, 5, 0, 0, TimeSpan.FromHours(9)),
            new DateTimeOffset(2028, 3, 1, 5, 0, 0, TimeSpan.FromHours(9))
        })
        {
            var utc = boundary.ToUniversalTime();
            var before = utc.AddTicks(-1);
            Assert.Equal(boundary.AddMonths(-1).ToUniversalTime(), RuinCommonKeyShopCatalog.MonthStart(before));
            Assert.Equal(utc, RuinCommonKeyShopCatalog.MonthEnd(before));
            Assert.Equal(utc, RuinCommonKeyShopCatalog.MonthStart(utc));
            Assert.Equal(boundary.AddMonths(1).ToUniversalTime(), RuinCommonKeyShopCatalog.MonthEnd(utc));
            Assert.Equal(utc, RuinCommonKeyShopCatalog.MonthStart(boundary.AddHours(12)));
        }
    }

    [Fact]
    public void LegacyBalancesDefaultPaidCoinToZeroAndProjectionIncludesBothCoinKinds()
    {
        var legacy = new PlayerAssetBalances(11, 22, 333, []);
        Assert.Equal(0, legacy.PaidCoin);
        var deposit = PlayerProtocolProjection.BuildUserDepositAmount(legacy);
        Assert.Equal("0", Text(deposit, "charge_coin"));
        Assert.Equal("333", Text(deposit, "free_coin"));
        Assert.Equal("444", Text(PlayerProtocolProjection.BuildUserDepositAmount(legacy with { PaidCoin = 444 }), "charge_coin"));
    }

    [Fact]
    public void AssetPolicySupportsPaidCoinDebitsWithoutChangingOtherBalances()
    {
        var before = new PlayerAssetBalances(11, 22, 150, []) { PaidCoin = 250 };
        var after = PlayerAssetPolicy.ApplyMutations(before,
            [new(1002, 0, -150), new(1001, 0, -50), new(2201, 40020001, 2)]);
        Assert.True(PlayerAssetPolicy.IsSupported(1001, 0));
        Assert.False(PlayerAssetPolicy.IsSupported(1001, 1));
        Assert.Equal(0, after.FreeCoin);
        Assert.Equal(200, after.PaidCoin);
        Assert.Equal(before.SkillPoints, after.SkillPoints);
        Assert.Equal(before.OrdinaryCoin, after.OrdinaryCoin);
        Assert.Equal(new PlayerAssetItemBalance(40020001, 2), Assert.Single(after.Items));
        Assert.Equal(150, before.FreeCoin);
        Assert.Equal(250, before.PaidCoin);
    }

    [Fact]
    public void PaidCoinMutationsRejectNegativeAndOverflowBalances()
    {
        var before = new PlayerAssetBalances(0, 0, 100, []) { PaidCoin = 50 };
        Assert.Throws<InvalidOperationException>(() => PlayerAssetPolicy.ApplyMutations(before, [new(1001, 0, -51)]));
        Assert.Throws<OverflowException>(() => PlayerAssetPolicy.ApplyMutations(
            before with { PaidCoin = long.MaxValue }, [new(1001, 0, 1)]));
        Assert.Equal(50, before.PaidCoin);
        Assert.Equal(100, before.FreeCoin);
    }

    private static string Text(JsonObject node, string key) => node[key]!.GetValue<string>();
}
