using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RaidTicketEventShopPolicyTests
{
    private static GameplayPublicationOptions Options() => new()
    {
        EnableRaid = true, EnforceWindow = true, EnableRaidMonthlyCalendar = true,
        RaidSequenceStartAtUtc = DateTimeOffset.Parse("2026-10-19T14:39:41Z"),
        RaidFirstBattleEndAtUtc = DateTimeOffset.Parse("2026-11-30T16:00:00Z")
    };

    [Theory]
    [InlineData(1)]
    [InlineData(9)]
    [InlineData(17)]
    public void CurrentRaidUsesCurrentOrdinaryCurrencyAndUnscaledNativeTiers(int raid)
    {
        var options = Options();
        var window = RaidCalendar.Window(options, raid);
        var now = window.Start.AddHours(1);
        var config = EventShopPolicy.GetConfigForEventGroup(EventShopPolicy.LaunchEvent5SharedV2, 5, now.AddHours(-1));
        var actual = RaidTicketEventShopPolicy.Append(config, options, now, now.AddDays(-1), now.AddDays(1));
        var tickets = actual.Offers.Where(o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)).ToArray();
        Assert.Equal(new long[] { 500, 1000, 2000 }, tickets.Select(o => o.PriceAmount));
        Assert.Equal(new[] { 3, 3, 0 }, tickets.Select(o => o.AccountLimit));
        Assert.All(tickets, o =>
        {
            Assert.Equal(19_000_001 + RaidCalendar.EventGroups[raid - 1] * 10, o.RewardAssetId);
            Assert.Equal(1, o.RewardAmount);
            Assert.Equal(raid, RaidTicketEventShopPolicy.RaidId(o.ShopItemId));
            Assert.Equal(5, RaidTicketEventShopPolicy.EventGroupId(o.ShopItemId));
            Assert.True(o.ResetsDaily);
            LaunchEventShopCatalog.ValidateReward(o);
        });
        Assert.False(tickets[0].IsUnlimitedStock); Assert.True(tickets[2].IsUnlimitedStock);
        Assert.Null(tickets[0].PrerequisiteShopItemId);
        Assert.Equal(tickets[0].ShopItemId, tickets[1].PrerequisiteShopItemId);
        Assert.Equal(tickets[1].ShopItemId, tickets[2].PrerequisiteShopItemId);
        Assert.Equal(config.Offers, actual.Offers.Take(config.Offers.Count));
        Assert.Equal(config.CurrencyType, actual.CurrencyType);
    }

    [Fact]
    public void RaidOrOrdinaryCombatEndStopsNewOffersAndDisabledCalendarPreservesCatalog()
    {
        var options = Options(); var w = RaidCalendar.Window(options, 1);
        var config = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2);
        foreach (var now in new[] { w.Start.AddSeconds(-1), RaidCalendar.Window(options, 17).BattleEnd,
                     RaidCalendar.Window(options, 17).ExchangeEnd })
            Assert.DoesNotContain(RaidTicketEventShopPolicy.Append(config, options, now, w.Start, w.ExchangeEnd).Offers,
                o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId));
        var next = RaidTicketEventShopPolicy.Append(config, options, w.BattleEnd, w.Start, w.BattleEnd.AddDays(10));
        Assert.All(next.Offers.Where(o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)),
            o => Assert.Equal(2, RaidTicketEventShopPolicy.RaidId(o.ShopItemId)));
        Assert.Equal(3, next.Offers.Count(o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)));
        Assert.Equal(config.Offers, RaidTicketEventShopPolicy.Append(config, options, w.Start,
            w.Start.AddDays(-7), w.Start).Offers);
        options.EnableRaid = false;
        Assert.Same(config, RaidTicketEventShopPolicy.Append(config, options, w.Start, w.Start, w.BattleEnd));
    }

    [Fact]
    public void RolloverUsesDifferentCurrencyIdsButSameRaidStock()
    {
        var options = Options();var now = options.RaidSequenceStartAtUtc.AddDays(1);
        EventShopOffer[] Tickets(int group) => RaidTicketEventShopPolicy.Append(
            EventShopPolicy.GetConfigForEventGroup(group == 3 ? EventShopPolicy.LaunchEvent3SharedV2 :
                EventShopPolicy.LaunchEvent5SharedV2, group), options, now, now.AddDays(-1), now.AddDays(1))
            .Offers.Where(o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)).ToArray();
        var a = Tickets(3);var b = Tickets(5);
        Assert.NotEqual(a[0].ShopItemId, b[0].ShopItemId);
        Assert.True(RaidTicketEventShopPolicy.SameStock(a[0].ShopItemId, b[0].ShopItemId));
        Assert.False(RaidTicketEventShopPolicy.SameStock(a[0].ShopItemId, b[1].ShopItemId));
        Assert.Equal(3, RaidTicketEventShopPolicy.EventGroupId(a[0].ShopItemId));
        Assert.Equal(5, RaidTicketEventShopPolicy.EventGroupId(b[0].ShopItemId));
        var state = new EventShopPlayerState(10000, new Dictionary<int,int> { [b[0].ShopItemId] = 99 })
        {
            TimedPurchases =
            [
                Order(a[0], 2, now.AddMinutes(-2)),
                Order(b[0], 1, now.AddMinutes(-1)),
                Order(a[0], 3, now.AddDays(-1)),
                Order(a[1], 2, now.AddMinutes(-1)),
                Order(a[0] with { ShopItemId = a[0].ShopItemId + 10_000 }, 3, now.AddMinutes(-1)),
                Order(b[0], 3, now.AddMinutes(1))
            ]
        };
        var config = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2),
            options, now, now.AddDays(-1), now.AddDays(1));
        Assert.Equal(3, EventShopPolicy.PurchasedCount(config, b[0], state, now.AddDays(-1), now));
        Assert.Equal(2, EventShopPolicy.PurchasedCount(config, b[1], state, now.AddDays(-1), now));
        Assert.True(EventShopPolicy.IsOfferAvailable(config, b[1], state, now.AddDays(-1), now, now.AddDays(1)));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, b[2], state, now.AddDays(-1), now, now.AddDays(1)));
        state = state with { TimedPurchases = [.. state.TimedPurchases, Order(b[1], 1, now)] };
        Assert.True(EventShopPolicy.IsOfferAvailable(config, b[2], state, now.AddDays(-1), now, now.AddDays(1)));
    }

    [Fact]
    public void DailyTiersRelockAtBeijingFiveUsingOrdersRatherThanLifetimeLimits()
    {
        var reset = DateTimeOffset.Parse("2026-10-21T05:00:00+08:00");
        var start = reset.AddDays(-1);
        var config = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2),
            Options(), reset, start, reset.AddDays(1));
        var tickets = config.Offers.Where(o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)).ToArray();
        var state = new EventShopPlayerState(100_000, new Dictionary<int, int>
        { [tickets[0].ShopItemId] = 99, [tickets[1].ShopItemId] = 99 })
        {
            TimedPurchases =
            [Order(tickets[0], 3, reset.AddTicks(-1)), Order(tickets[1], 3, reset.AddTicks(-1))]
        };
        Assert.Equal(3, EventShopPolicy.PurchasedCount(config, tickets[0], state, start, reset.AddTicks(-1)));
        Assert.True(EventShopPolicy.IsOfferAvailable(config, tickets[2], state, start, reset.AddTicks(-1)));
        Assert.All(tickets, ticket => Assert.Equal(0, EventShopPolicy.PurchasedCount(config, ticket, state, start, reset)));
        Assert.True(EventShopPolicy.IsOfferAvailable(config, tickets[0], state, start, reset));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, tickets[1], state, start, reset));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, tickets[2], state, start, reset));
        state = state with { TimedPurchases = [.. state.TimedPurchases, Order(tickets[0], 3, reset)] };
        Assert.Equal(3, EventShopPolicy.PurchasedCount(config, tickets[0], state, start, reset));
        Assert.True(EventShopPolicy.IsOfferAvailable(config, tickets[1], state, start, reset));
        Assert.False(EventShopPolicy.IsOfferAvailable(config, tickets[2], state, start, reset));
        state = state with { TimedPurchases = [.. state.TimedPurchases, Order(tickets[1], 3, reset)] };
        Assert.True(EventShopPolicy.IsOfferAvailable(config, tickets[2], state, start, reset));
        Assert.True(tickets[2].IsUnlimitedStock);
        Assert.Equal(99, state.PurchasedByItemId[tickets[0].ShopItemId]);
        Assert.Equal(4, state.TimedPurchases.Count);
    }

    [Fact]
    public void NonRaidOffersKeepExactItemAndLifetimeCountingRules()
    {
        var now = DateTimeOffset.Parse("2026-10-21T06:00:00+08:00");
        var config = EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent5SharedV2);
        var offer = config.Offers.First() with { ResetsDaily = true, StockResetsAfter = null };
        var state = new EventShopPlayerState(100_000, new Dictionary<int, int> { [offer.ShopItemId] = 7 })
        {
            TimedPurchases =
            [
                Order(offer, 2, now.AddMinutes(-1)),
                Order(offer, 5, now.AddDays(-1)),
                Order(offer with { ShopItemId = offer.ShopItemId + 1 }, 3, now.AddMinutes(-1))
            ]
        };
        Assert.Equal(2, EventShopPolicy.PurchasedCount(config, offer, state, now.AddDays(-1), now));
        Assert.Equal(7, EventShopPolicy.PurchasedCount(config, offer with { ResetsDaily = false },
            state, now.AddDays(-1), now));
    }

    private static EventShopOrder Order(EventShopOffer offer, int quantity, DateTimeOffset createdAtUtc) =>
        new(Guid.NewGuid(), 1, Guid.NewGuid(), RaidTicketEventShopPolicy.IsTicketOffer(offer.ShopItemId)
            ? RaidTicketEventShopPolicy.EventGroupId(offer.ShopItemId) : 5,
            offer.ShopItemId, quantity, quantity * offer.PriceAmount, createdAtUtc);

    [Fact]
    public async Task InMemoryStateIncludesOnlySamePlayersCrossEventRaidOrders()
    {
        var now = Options().RaidSequenceStartAtUtc.AddDays(1);
        var config = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfig(EventShopPolicy.LaunchEvent3SharedV2),
            Options(), now, now.AddDays(-1), now.AddDays(1));
        var raidOrder = Order(config.Offers.First(o => RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)), 3, now);
        var store = new InMemoryEventShopStore();
        var revision = await store.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now, CancellationToken.None);
        // Seed persisted history because this in-memory purchase path has no dynamic raid catalog.
        var field = typeof(InMemoryEventShopStore).GetField("orders",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var orders = (Dictionary<(long UserId, int EventGroupId, string RequestKey), EventShopOrder>)field.GetValue(store)!;
        orders[(1, 3, "raid")] = raidOrder;
        orders[(2, 3, "other-player")] = raidOrder with { OrderId = Guid.NewGuid(), UserId = 2 };
        orders[(1, 3, "ordinary")] = raidOrder with { OrderId = Guid.NewGuid(), ShopItemId = config.Offers.First().ShopItemId };
        var state = await store.GetPlayerStateAsync(1, revision, CancellationToken.None);
        Assert.Equal(raidOrder, Assert.Single(state.TimedPurchases));
    }

    [Fact]
    public void OldPairedTicketOffersCannotBypassCurrentRaidStock()
    {
        var options = Options();var now = options.RaidSequenceStartAtUtc.AddDays(1);
        var old = EventShopPolicy.GetConfigForEventGroup(LaunchEventShopCatalog.GetFollowupConfigVersion(15),15,now);
        Assert.Contains(old.Offers, o => o.RewardAssetId == 19000161);
        var actual = RaidTicketEventShopPolicy.Append(old, options, now, now.AddDays(-1), now.AddDays(1));
        Assert.Equal(3, actual.Offers.Count(o => o.RewardAssetId == 19000161));
        Assert.All(actual.Offers.Where(o => o.RewardAssetId == 19000161),
            o => Assert.True(RaidTicketEventShopPolicy.IsTicketOffer(o.ShopItemId)));
        Assert.DoesNotContain(RaidTicketEventShopPolicy.Append(old,options,now,now.AddDays(-1),now).Offers,
            o => o.RewardAssetId == 19000161);
    }
}
