using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class DecemberEconomyTests
{
    [Theory]
    [InlineData(1500000,100)] [InlineData(1500001,90)]
    [InlineData(1800000,90)] [InlineData(1800001,80)]
    [InlineData(2200000,80)] [InlineData(2200001,70)]
    [InlineData(2600000,70)] [InlineData(2600001,60)]
    public void Thresholds(int pt,int rate) => Assert.Equal(rate,EventEconomyPolicy.DiscountPercent(pt));

    [Theory]
    [InlineData(29,100,0,510000)]
    [InlineData(65,90,500000,305000)]
    [InlineData(33,90,500000,315000)]
    [InlineData(37,100,0,320000)]
    [InlineData(41,100,0,320000)]
    [InlineData(45,100,0,510000)]
    [InlineData(47,100,500000,155000)]
    [InlineData(49,100,0,320000)]
    [InlineData(51,100,500000,155000)]
    [InlineData(53,90,500000,320000)]
    [InlineData(55,100,500000,155000)]
    [InlineData(57,100,0,320000)]
    [InlineData(59,100,500000,155000)]
    [InlineData(61,100,0,510000)]
    [InlineData(63,100,500000,155000)]
    [InlineData(31,90,1000000,10000)]
    [InlineData(69,90,500000,305000)]
    [InlineData(72,100,500000,155000)]
    [InlineData(75,80,500000,650000)]
    [InlineData(77,90,500000,455000)]
    [InlineData(78,100,500000,155000)]
    [InlineData(80,90,500000,455000)]
    [InlineData(81,100,500000,5000)]
    [InlineData(83,90,500000,455000)]
    [InlineData(84,90,500000,305000)]
    [InlineData(87,90,500000,455000)]
    [InlineData(88,70,1500000,55000)]
    [InlineData(91,90,500000,455000)]
    [InlineData(93,60,2500000,446000)]
    public void VerifyScheduledPrices(int group,int rate,long units,long mirrors)
    {
        var start = DateTimeOffset.Parse("2026-12-17T16:00:00Z");
        var version = LaunchEventShopCatalog.GetFollowupConfigVersion(group);
        var raw = EventShopPolicy.GetConfig(version);
        var normal = EventEconomyPolicy.ApplyShopLimits(raw,start);
        Assert.Equal(units,EventEconomyPolicy.CharacterBudget(group));
        var expected = normal.Offers.Where(x=>EventShopPolicy.IsNativeEquipmentInstance(x.RewardAssortmentType,x.RewardAssetId))
            .DistinctBy(x=>x.RewardAssetId).Sum(x=>x.PriceAmount*(EventPtShopSupplements.IsSupplement(x.ShopItemId)?3:1));
        Assert.Equal(mirrors,expected);
        Assert.Equal(rate,EventEconomyPolicy.ScheduledPricePercent(normal,start));
        Assert.Equal(100,EventEconomyPolicy.ScheduledPricePercent(normal,start.AddTicks(-1)));
        var actual = EventShopPolicy.GetShopConfigWithExchangeTiers(version,group,start);
        foreach (var before in normal.Offers)
        {
            var current = actual.Offers.Single(o=>o.ShopItemId==before.ShopItemId);
            var mirror = EventShopPolicy.IsNativeEquipmentInstance(before.RewardAssortmentType,before.RewardAssetId);
            Assert.Equal(mirror ? before.PriceAmount*rate/100 : before.PriceAmount,current.PriceAmount);
            if (!EventPtShopSupplements.IsSupplement(before.ShopItemId)) continue;
            var tiers=actual.Offers.Where(x=>x.RewardAssetId==current.RewardAssetId && x.RewardAssortmentType==2501).ToArray();
            Assert.Equal(10,tiers.Length);
            for(int i=1;i<10;i++)
            {
                Assert.Equal(tiers[i-1].ShopItemId,tiers[i].PrerequisiteShopItemId);
                Assert.Equal(2*tiers[i-1].PriceAmount,tiers[i].PriceAmount);
            }
        }
        Assert.Equal(1,actual.Offers.Count(o=>o.RewardAssetId == 30019001 && o.PriceAmount==200000));
        Assert.Equal(500000L*rate/100,EventEconomyPolicy.PriceCharacter(500000,version,group,start));
    }
}
