using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayPublicationResolverTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly int[] Raids = Enumerable.Range(1, 17).ToArray();
    private static readonly int[] TotalWars = Enumerable.Range(1, 5).ToArray();

    [Fact]
    public void TotalWarStartsAtFirstPeriodWhileRaidKeepsConfiguredId()
    {
        var options = Options();

        Assert.Equal(17, SpecializedGameplayPublicationResolver.CurrentRaidId(options, Start, Raids));
        Assert.Equal(1, SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, Start, TotalWars));
    }

    [Fact]
    public void EachMonthlyWindowAdvancesOnePeriodAndCapsAtRecoveredHistory()
    {
        var options = Options();

        Assert.Equal(17, SpecializedGameplayPublicationResolver.CurrentRaidId(options, Start.AddMonths(1), Raids));
        Assert.Equal(5, SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, Start.AddMonths(8), TotalWars));
        Assert.Equal(17, SpecializedGameplayPublicationResolver.CurrentRaidId(options, Start.AddMonths(30), Raids));
    }

    [Fact]
    public void UnenforcedWindowKeepsExplicitCompatibilityIds()
    {
        var options = Options();
        options.EnforceWindow = false;

        Assert.Equal(17, SpecializedGameplayPublicationResolver.CurrentRaidId(options, Start, Raids));
        Assert.Equal(5, SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, Start, TotalWars));
        Assert.True(SpecializedGameplayPublicationResolver.IsCurrent(GameplayMode.Raid, 17, options, Start, Raids));
        Assert.False(SpecializedGameplayPublicationResolver.IsCurrent(GameplayMode.Raid, 1, options, Start, Raids));
    }

    private static GameplayPublicationOptions Options() => new()
    {
        EnforceWindow = true,
        StartsAtUtc = Start,
        EndsAtUtc = Start.AddMonths(1),
        RaidId = 17,
        TotalWarId = 5
    };
}
