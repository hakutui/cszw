using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StaminaNaturalRecoveryPolicyTests
{
    private static readonly DateTimeOffset Anchor = new(2026, 4, 23, 13, 59, 59, TimeSpan.Zero);

    private static int Interval => NativeBattleGameSettingsProjectionPolicy
        .StaminaAutoRecoveryIntervalSeconds;

    private static int PerInterval => NativeBattleGameSettingsProjectionPolicy
        .StaminaAutoRecoveryValue;

    [Fact]
    public void PublishedGameSettingIsWhatTheServerActuallyApplies()
    {
        // The client counts down against game setting 9205. If the server
        // settled on a different cadence the bar would refill at a speed the
        // countdown never predicted.
        Assert.Equal(Interval, StaminaNaturalRecoveryPolicy.IntervalSeconds);
        Assert.Equal(PerInterval, StaminaNaturalRecoveryPolicy.PointsPerInterval);
        Assert.True(Interval > 0);
        Assert.True(PerInterval > 0);
    }

    [Fact]
    public void FullBarAccumulatesNothingAndTracksTheClock()
    {
        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            current: 80,
            max: 80,
            Anchor,
            Anchor.AddDays(7));

        Assert.Equal(80, settlement.Stamina);
        // The anchor follows "now" so the first point spent afterwards starts a
        // fresh interval instead of being credited back immediately.
        Assert.Equal(Anchor.AddDays(7), settlement.AnchorUtc);
        Assert.Equal(0, settlement.RecoveryElapsedSeconds);
        Assert.Equal(0, StaminaNaturalRecoveryPolicy.SecondsUntilFull(80, 80, 0));
    }

    [Fact]
    public void PartialIntervalRecoversNothingButKeepsItsProgress()
    {
        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            current: 10,
            max: 80,
            Anchor,
            Anchor.AddSeconds(Interval - 1));

        Assert.Equal(10, settlement.Stamina);
        // Polling faster than the interval must not reset the partial progress,
        // otherwise a client that refreshes every few seconds never refills.
        Assert.Equal(Anchor, settlement.AnchorUtc);
        Assert.Equal(Interval - 1, settlement.RecoveryElapsedSeconds);
    }

    [Fact]
    public void WholeIntervalsAreCreditedAndTheRemainderCarriesForward()
    {
        var elapsed = (Interval * 3) + 17;
        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            current: 10,
            max: 80,
            Anchor,
            Anchor.AddSeconds(elapsed));

        Assert.Equal(10 + (3 * PerInterval), settlement.Stamina);
        Assert.Equal(Anchor.AddSeconds(Interval * 3), settlement.AnchorUtc);
        Assert.Equal(17, settlement.RecoveryElapsedSeconds);
    }

    [Fact]
    public void RecoveryStopsAtTheCapEvenAfterAnAbsurdlyLongUptime()
    {
        // Seven days of elapsed time is what the deployment had accumulated
        // when the bar was reported stuck; months must not overflow the
        // interval count into a negative stamina value.
        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            current: 0,
            max: 80,
            Anchor,
            Anchor.AddDays(400));

        Assert.Equal(80, settlement.Stamina);
        Assert.Equal(Anchor.AddDays(400), settlement.AnchorUtc);
        Assert.Equal(0, settlement.RecoveryElapsedSeconds);
    }

    [Fact]
    public void ClockGoingBackwardsNeitherGrantsNorRevokesStamina()
    {
        var settlement = StaminaNaturalRecoveryPolicy.Settle(
            current: 10,
            max: 80,
            Anchor,
            Anchor.AddSeconds(-Interval * 5));

        Assert.Equal(10, settlement.Stamina);
        Assert.Equal(Anchor, settlement.AnchorUtc);
        Assert.Equal(0, settlement.RecoveryElapsedSeconds);
    }

    [Fact]
    public void SecondsUntilFullMatchesWhenSettleActuallyFillsTheBar()
    {
        const int current = 77;
        const int max = 80;
        const int elapsed = 42;

        var remaining = StaminaNaturalRecoveryPolicy.SecondsUntilFull(current, max, elapsed);
        Assert.True(remaining > 0);

        // The projection promises the bar is full at now + remaining, so
        // settling at exactly that instant has to deliver a full bar, and one
        // second earlier must not.
        var anchor = Anchor.AddSeconds(-elapsed);
        var full = StaminaNaturalRecoveryPolicy.Settle(
            current,
            max,
            anchor,
            Anchor.AddSeconds(remaining));
        Assert.Equal(max, full.Stamina);

        var justShort = StaminaNaturalRecoveryPolicy.Settle(
            current,
            max,
            anchor,
            Anchor.AddSeconds(remaining - 1));
        Assert.True(justShort.Stamina < max);
    }
}
