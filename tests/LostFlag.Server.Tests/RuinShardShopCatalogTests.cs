using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinShardShopCatalogTests
{
    [Fact]
    public void ShardsUseLocalOrdinaryItemTabAndCoverageIsExplicit()
    {
        var catalog = new RuinShardShopCatalog();
        Assert.Equal(NormalShopCatalog.ItemShopCategory,RuinShardShopCatalog.Category);
        Assert.NotEqual(104,RuinShardShopCatalog.Category);
        Assert.Equal(28,catalog.Currencies.Count); Assert.Equal(6,catalog.Currencies.Count(item => item.Id is >=24000001 and <=24000006));
        Assert.Equal(22,catalog.Currencies.Count(item => item.Id>24010100));
        Assert.Equal(168,catalog.Offers.Count);
        Assert.Equal(28,catalog.Offers.Select(item => item.CurrencyId).Distinct().Count());
        Assert.Equal(31307,catalog.Offers.First(item => item.CurrencyId == 24010118).EquipmentId);
        Assert.Equal(28,catalog.Offers.Where(item => item.EquipmentType == 1).Select(item => item.EquipmentId).Distinct().Count());
        Assert.Equal(31376,catalog.Offers.First(item => item.CurrencyId == 24010132).EquipmentId);
        Assert.Equal("ruin-shard-exchange-evidence-20261021-v1",RuinShardShopCatalog.PurchaseFingerprintVersion);
        Assert.Equal(new[]{940420101,940420102,940420103,940420104,940420201,940420202,940420203,940420204},
            catalog.Offers.Take(8).Select(item => item.Id));
    }
    [Fact]
    public void ProvenSeriesAllowExpensiveFirstAndNeverReset()
    {
        var catalog = new RuinShardShopCatalog();
        foreach(var series in catalog.Offers.GroupBy(item => item.CurrencyId))
        {
            Assert.All(series,item => Assert.Contains(item.Price,new[]{1000,1250,1500,2000}));
            Assert.Equal(Enumerable.Range(1,series.Count()),series.Select(item => item.Step));
            var done=new HashSet<int>();
            foreach(var offer in series.OrderByDescending(item => item.Price))
            {
                Assert.Equal(series.Count()-done.Count,series.Count(item => RuinShardShopCatalog.Enabled(item,done)));
                Assert.True(RuinShardShopCatalog.Enabled(offer,done));
                var wire=catalog.Item(offer,0,true);
                Assert.Equal("3",wire["shop_category"]!.ToString());
                Assert.Equal("2201",wire["use_item_type"]!.ToString());
                Assert.Equal("1",wire["sale_any_num"]!.ToString());
                Assert.Equal("1",wire["limit_count"]!.ToString());
                Assert.Equal("0",wire["reset_type"]!.ToString());
                Assert.Contains("可任意顺序",wire["description"]!.ToString());
                Assert.DoesNotContain("2022-",wire["period_end_time"]!.ToString());
                done.Add(offer.Id);
                Assert.False(RuinShardShopCatalog.Enabled(offer,done));
            }
            Assert.DoesNotContain(series,item => RuinShardShopCatalog.Enabled(item,done));
        }
    }
}
