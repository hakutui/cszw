using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarCalendarTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 6, 13, 9, 24, TimeSpan.Zero);
    private static GameplayPublicationOptions Options => new() { StartsAtUtc = Start, EndsAtUtc = Start.AddMonths(1) };

    [Fact]
    public void FullMonthCombatOverlapsExactlySevenDaysOfPreviousExchange()
    {
        var first = TotalWarCalendar.Window(Options, 1);
        var second = TotalWarCalendar.Window(Options, 2);
        Assert.True(first.IsCombat(second.Start.AddTicks(-1)));
        Assert.False(first.IsCombat(second.Start));
        Assert.True(first.IsGrace(second.Start));
        Assert.True(second.IsCombat(second.Start));
        Assert.Equal(new[] { 1, 2 }, TotalWarCalendar.Visible(Options, second.Start).Select(w => w.Id));
        Assert.True(first.IsGrace(second.Start.AddDays(7).AddTicks(-1)));
        Assert.False(first.IsVisible(second.Start.AddDays(7)));
        Assert.Equal(new[] { 2 }, TotalWarCalendar.Visible(Options, second.Start.AddDays(7)).Select(w => w.Id));
        Assert.Equal(1, second.Phase(second.Start));
        Assert.Equal(2, second.Phase(second.Start.AddDays(7)));
        Assert.Equal(3, second.Phase(second.Start.AddDays(14)));
    }

    [Fact]
    public void CalendarEndsAfterLastGraceWithoutReplayingCompletedPeriods()
    {
        Assert.Empty(TotalWarCalendar.Visible(Options, Start.AddTicks(-1)));
        Assert.Equal(0, TotalWarCalendar.ResourceEpoch(Options, Start.AddTicks(-1)));
        Assert.Equal(1, TotalWarCalendar.ResourceEpoch(Options, Start));
        Assert.Equal(2, TotalWarCalendar.ResourceEpoch(Options, Start.AddMonths(1)));
        Assert.Equal(3, TotalWarCalendar.ResourceEpoch(Options, Start.AddMonths(1).AddDays(7)));
        Assert.Equal(new[] { 5 }, TotalWarCalendar.Visible(Options, Start.AddMonths(5)).Select(w => w.Id));
        Assert.Empty(TotalWarCalendar.Visible(Options, Start.AddMonths(5).AddDays(7)));
        Assert.Equal(11, TotalWarCalendar.ResourceEpoch(Options, Start.AddMonths(5).AddDays(7)));
        Assert.Equal(11, TotalWarCalendar.ResourceEpoch(Options, Start.AddYears(10)));
    }
}
