using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventRecruitmentAllowanceTests
{
    [Fact]
    public void EveryFollowupShopHasAtMostOneHundredTicketsAndKeepsOtherOffersAndSourceIds()
    {
        var boundary = EventEconomyPolicy.RecruitmentAllowanceEffectiveFromUtc;
        foreach (var profile in EventActivityProfileCatalog.Default.Profiles.Where(p => p.EventGroupId > 5))
        {
            var source = EventShopPolicy.GetConfig(profile.ShopConfigVersion);
            var old = EventShopPolicy.GetConfigForEventGroup(profile.ShopConfigVersion, profile.EventGroupId, boundary.AddTicks(-1));
            var current = EventShopPolicy.GetConfigForEventGroup(profile.ShopConfigVersion, profile.EventGroupId, boundary);
            var tickets = source.Offers.Where(EventEconomyPolicy.IsUniversalRecruitmentTicket).ToArray();
            Assert.Equal(source.Offers.Select(o => o.ShopItemId), current.Offers.Select(o => o.ShopItemId));
            Assert.All(old.Offers.Where(EventEconomyPolicy.IsUniversalRecruitmentTicket), o => Assert.Null(o.UnavailableReason));
            var visible = current.Offers.Where(EventEconomyPolicy.IsUniversalRecruitmentTicket)
                .Where(o => o.UnavailableReason is null).ToArray();
            Assert.Equal(tickets.Length == 0 ? 0 : 1, visible.Length);
            if (visible.Length != 0)
            {
                Assert.Equal(tickets.OrderBy(o => o.SortNo).First().ShopItemId, visible[0].ShopItemId);
                Assert.Equal(100, visible[0].AccountLimit);
                Assert.Equal(1, visible[0].RewardAmount);
                Assert.Equal(500, visible[0].PriceAmount);
            }
            foreach (var offer in current.Offers.Where(o => !EventEconomyPolicy.IsUniversalRecruitmentTicket(o)))
            {
                var previous = old.Offers.Single(o => o.ShopItemId == offer.ShopItemId);
                Assert.Equal(EventPtShopSupplements.IsSupplement(offer.ShopItemId)
                    ? previous with { PriceAmount = 50_000 } : previous, offer);
            }
            Assert.Same(source, EventShopPolicy.GetConfig(profile.ShopConfigVersion));
        }
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(20, 30, 50)]
    [InlineData(0, 100, 100)]
    [InlineData(90, 90, 100)]
    [InlineData(int.MaxValue, int.MaxValue, 100)]
    public void BothHistoricalRowsConsumeTheSameAllowanceWithoutChangingRawCounts(int first, int second, int expected)
    {
        var start = EventEconomyPolicy.RecruitmentAllowanceEffectiveFromUtc;
        var config = EventShopPolicy.GetConfigForEventGroup(LaunchEventShopCatalog.GetFollowupConfigVersion(11), 11, start);
        var state = new EventShopPlayerState(100_000, new Dictionary<int, int>
            { [90110010] = first, [90110011] = second });
        var retained = config.Offers.Single(o => o.ShopItemId == 90110010);
        var removed = config.Offers.Single(o => o.ShopItemId == 90110011);
        Assert.Equal(expected, EventShopPolicy.PurchasedCount(config, retained, state, start, start.AddDays(7)));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, removed, state, start, start.AddDays(7)));
        Assert.Equal(first, state.PurchasedByItemId[90110010]);
        Assert.Equal(second, state.PurchasedByItemId[90110011]);
        Assert.Equal(first, EventShopPolicy.PurchasedCount(config, retained, state, start.AddTicks(-1), start));
    }
}
