using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventDisplayCalendarClockTests
{
    [Fact]
    public async Task RaidFallbackClockSurvivesResolverRestartAndAdvancesOneSecondPerSecond()
    {
        var anchor = DateTimeOffset.Parse("2026-11-01T05:00:00Z");
        var origin = DateTimeOffset.Parse("2024-01-01T00:00:00+09:00");
        var clock = new MutableClock { Now = anchor.AddMonths(12).AddSeconds(23) };
        EventCompatibilityTimeResolver Create() => new(null!, null!, Options.Create(new EventOptions
            { EnablePublishedEvents = false }), Options.Create(new LostFlagOptions
            { CompatibilityServerTime = origin }), clock, gameplayOptionsAccessor: Options.Create(
                new GameplayPublicationOptions { EnforceWindow = true, EnableRaidMonthlyCalendar = true,
                    RaidSequenceStartAtUtc = anchor }));
        var resolver = Create();
        var first = await resolver.ResolveAsync(CancellationToken.None);
        Assert.Equal(origin + (clock.Now - anchor), first.ServerTime);
        clock.Now = clock.Now.AddSeconds(19);
        Assert.Equal(first.ServerTime.AddSeconds(19), (await resolver.ResolveAsync(CancellationToken.None)).ServerTime);
        Assert.Equal(first.ServerTime.AddSeconds(19), (await Create().ResolveAsync(CancellationToken.None)).ServerTime);
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void DisplayClockAdvancesAtRealSpeedWhileHistoricalPhaseKeepsItsScale()
    {
        var start = new DateTimeOffset(2026, 10, 22, 15, 52, 43, TimeSpan.Zero);
        var end = new DateTimeOffset(2026, 10, 29, 16, 0, 0, TimeSpan.Zero);
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), 9,
            start, end, start, null, null);
        var historicalStart = new DateTimeOffset(2020, 7, 31, 17, 0, 0, TimeSpan.FromHours(8));
        var historicalEnd = new DateTimeOffset(2020, 8, 31, 13, 59, 59, TimeSpan.FromHours(8));
        var first = EventCompatibilityTimeResolver.ProjectDisplayTime(historicalStart, historicalEnd, deployment, start);
        var now = start.AddDays(3).AddSeconds(17);
        var display = EventCompatibilityTimeResolver.ProjectDisplayTime(historicalStart, historicalEnd, deployment, now);
        var projectedEnd = first + (end - start);
        Assert.Equal(now - start, display - first);
        Assert.Equal(end - now, projectedEnd - display);
        Assert.NotEqual(display, EventCompatibilityTimeResolver.ProjectDeploymentTime(
            historicalStart, historicalEnd, deployment, now));
        Assert.Equal(TimeSpan.FromDays(1), EventCompatibilityTimeResolver.ProjectDisplayTime(
            historicalStart, historicalEnd, deployment, end.AddDays(1)) - projectedEnd);
        Assert.Equal(first, EventCompatibilityTimeResolver.ProjectDisplayTime(
            historicalStart, historicalEnd, deployment, start.AddTicks(-1)));
    }

    [Fact]
    public void PhaseTimeIsIndependentFromDisplayAndLegacySnapshotsRemainCompatible()
    {
        var display = DateTimeOffset.Parse("2020-08-17T12:00:00+08:00");
        var phase = DateTimeOffset.Parse("2020-08-01T12:00:00+08:00");
        var snapshot = new EventCompatibilitySnapshot(display, null, PhaseTime: phase);
        Assert.Equal(display, snapshot.ServerTime);
        Assert.Equal(phase, snapshot.HistoricalPhaseTime);
        Assert.Equal(display, new EventCompatibilitySnapshot(display, null).HistoricalPhaseTime);
    }
}
