using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CharacterShopScheduleTests
{
    private static CharacterShopService Service(GameplayPublicationOptions p) => new(
        new ConfigurationBuilder().Build(), null!, null!, null!, null!, null!, null!,
        Options.Create(new LostFlagOptions()), TimeProvider.System, Options.Create(p), null!, null!);

    private static GameplayPublicationOptions Publication() => new()
    {
        EnforceWindow = true, EnableTotalWarMonthlyCalendar = true, EnableRaidMonthlyCalendar = true,
        SequenceStartAtUtc = DateTimeOffset.Parse("2026-10-05T16:00:00Z"),
        RaidSequenceStartAtUtc = DateTimeOffset.Parse("2026-10-19T14:39:41Z"),
        RaidFirstBattleEndAtUtc = DateTimeOffset.Parse("2026-11-30T16:00:00Z")
    };

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    public void EveryTotalWarOfferUsesRealMonthlyStartAndFullGrace(int id)
    {
        var p = Publication();
        var original = CharacterShopCatalogTests.Offer(301) with { TotalWarId = id, PaymentType = 1032,
            StartsAtUtc = DateTimeOffset.Parse("2026-11-06T21:09:24+08:00"),
            EndsAtUtc = DateTimeOffset.Parse("2026-11-07T21:09:24+08:00") };
        var actual = Service(p).ScheduledOffer(original);
        var w = TotalWarCalendar.Window(p, id);
        Assert.Equal(w.Start, actual.StartsAtUtc); Assert.Equal(w.ExchangeEnd, actual.EndsAtUtc);
        Assert.False(actual.AvailableAt(w.Start.AddTicks(-1)));
        Assert.True(actual.AvailableAt(w.Start)); Assert.True(actual.AvailableAt(w.BattleEnd));
        Assert.True(actual.AvailableAt(w.ExchangeEnd.AddTicks(-1))); Assert.False(actual.AvailableAt(w.ExchangeEnd));
        Assert.Equal(original, actual with { StartsAtUtc = original.StartsAtUtc, EndsAtUtc = original.EndsAtUtc });
    }

    [Theory]
    [InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(4)] [InlineData(5)]
    [InlineData(6)] [InlineData(7)] [InlineData(8)] [InlineData(9)] [InlineData(10)]
    [InlineData(11)] [InlineData(12)] [InlineData(13)] [InlineData(14)] [InlineData(15)]
    [InlineData(16)] [InlineData(17)]
    public void EveryRaidOfferUsesExtendedFirstPeriodAndRealFutureMonths(int id)
    {
        var p = Publication(); var o = CharacterShopCatalogTests.Offer(201) with { RaidId = id };
        var actual = Service(p).ScheduledOffer(o); var w = RaidCalendar.Window(p, id);
        Assert.Equal(w.Start, actual.StartsAtUtc); Assert.Equal(w.ExchangeEnd, actual.EndsAtUtc);
        Assert.True(actual.AvailableAt(w.Start)); Assert.True(actual.AvailableAt(w.BattleEnd));
        Assert.False(actual.AvailableAt(w.ExchangeEnd));
    }

    [Theory]
    [InlineData(3)] [InlineData(13)] [InlineData(31)] [InlineData(93)]
    public void OrdinaryOffersFollowPublishedDeploymentAndItsExchangeGrace(int group)
    {
        var start = DateTimeOffset.Parse("2027-01-01T16:00:00Z");
        var d = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), group,
            start, start.AddDays(7), start.AddDays(-1), null, null);
        var o = CharacterShopCatalogTests.Offer(5) with { EventGroupId = group,
            StartsAtUtc = start.AddMonths(-2), EndsAtUtc = start.AddMonths(-1) };
        var actual = Service(Publication()).ScheduledOffer(o, new(d, null!, null));
        Assert.Equal(start, actual.StartsAtUtc); Assert.Equal(EventExchangePolicy.EndsAt(d), actual.EndsAtUtc);
        Assert.True(actual.AvailableAt(start)); Assert.True(actual.AvailableAt(d.EndsAtUtc));
        Assert.False(actual.AvailableAt(actual.EndsAtUtc));
    }

    [Fact]
    public void PermanentOffersAndNoncalendarModesRetainExplicitDates()
    {
        var service = Service(new GameplayPublicationOptions());
        foreach (var category in new[] { 1, 3, 4, 5, 8, 201, 301 })
        {
            var offer = CharacterShopCatalogTests.Offer(category);
            Assert.Same(offer, service.ScheduledOffer(offer));
        }
    }
}
