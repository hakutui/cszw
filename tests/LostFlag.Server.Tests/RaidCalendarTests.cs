using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RaidCalendarTests
{
    [Fact]
    public void ExtendedFirstPeriodPreservesOpeningAndUsesCompleteBeijingMonthsAfterNovember()
    {
        var options = Options();
        options.RaidSequenceStartAtUtc = new(2026, 10, 19, 14, 39, 41, TimeSpan.Zero);
        options.RaidFirstBattleEndAtUtc = new(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
        Assert.True(options.HasValidRaidCalendar());
        var first = RaidCalendar.Window(options, 1);
        Assert.Equal(options.RaidSequenceStartAtUtc, first.Start);
        Assert.Equal(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.FromHours(8)), first.BattleEnd);
        for (var id = 2; id <= 17; id++)
        {
            var previous = RaidCalendar.Window(options, id - 1);
            var current = RaidCalendar.Window(options, id);
            Assert.Equal(previous.BattleEnd, current.Start);
            Assert.Equal(current.Start.ToOffset(TimeSpan.FromHours(8)).AddMonths(1), current.BattleEnd);
            Assert.Equal(1, current.Start.ToOffset(TimeSpan.FromHours(8)).Day);
            Assert.Equal(id, RaidCalendar.CurrentId(options, current.Start));
            Assert.Equal(new[] { id - 1, id }, RaidCalendar.Visible(options, current.Start).Select(w => w.Id));
            Assert.True(previous.IsGrace(current.Start));
            Assert.False(previous.IsCombat(current.Start));
            Assert.False(previous.IsVisible(previous.ExchangeEnd));
        }
        options.RaidFirstBattleEndAtUtc = first.Start;
        Assert.False(options.HasValidRaidCalendar());
        options.RaidFirstBattleEndAtUtc = first.BattleEnd.ToOffset(TimeSpan.FromHours(8));
        Assert.False(options.HasValidRaidCalendar());
    }

    private static GameplayPublicationOptions Options() => new()
    {
        EnforceWindow = true, EnableRaid = true, EnableRaidMonthlyCalendar = true,
        RaidSequenceStartAtUtc = new(2027, 1, 31, 5, 0, 0, TimeSpan.Zero)
    };

    [Fact]
    public void SeventeenMonthsKeepNativeOrderAvoidMonthEndDriftAndNeverRepeat()
    {
        var options = Options(); var start = options.RaidSequenceStartAtUtc;
        Assert.True(options.HasValidRaidCalendar());
        Assert.Empty(RaidCalendar.Visible(options, start.AddTicks(-1)));
        for (var id = 1; id <= 17; id++)
        {
            var window = RaidCalendar.Window(options, id);
            Assert.Equal(start.AddMonths(id - 1), window.Start);
            Assert.Equal(start.AddMonths(id), window.BattleEnd);
            Assert.Equal(id, SpecializedGameplayPublicationResolver.CurrentRaidId(options, window.Start, Enumerable.Range(1, 17).ToArray()));
            Assert.True(window.IsCombat(window.Start));
            Assert.False(window.IsCombat(window.BattleEnd));
            Assert.True(window.IsGrace(window.BattleEnd));
            Assert.False(window.IsVisible(window.ExchangeEnd));
            Assert.Equal(id == 17 ? 11 : 7, (window.ExchangeEnd - window.BattleEnd).TotalDays);
        }
        Assert.Equal(new[] { 1, 2 }, RaidCalendar.Visible(options, start.AddMonths(1)).Select(w => w.Id));
        Assert.Empty(RaidCalendar.Visible(options, start.AddMonths(17).AddDays(11)));
        Assert.False(options.IsPublished(GameplayMode.Raid, start.AddYears(10)));
    }

    [Fact]
    public void EveryPeriodHasNativeDailyTicketAndOwnRewardIdentitiesAndClaimGrace()
    {
        var catalog = SpecializedGameplayMissionCatalog.Load();
        var options = Options();
        var raids = new RecoveredRaidCatalog(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "Content", RecoveredRaidCatalog.FileName)))!.AsObject());
        foreach (var id in Enumerable.Range(1, 17))
        {
            var window = RaidCalendar.Window(options, id);
            var missions = catalog.Missions.Where(m => m.EventRaidId == id).ToArray();
            var daily = Assert.Single(missions, m => m.ResetType == 1);
            Assert.Equal(new LaunchMissionReward(2201, raids.Raid(id).BattleTicketItemId, 3), Assert.Single(daily.Rewards));
            Assert.All(missions, m => Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(m, options, window.Start)));
            Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(daily, options, window.BattleEnd));
            var victory = missions.First(m => m.ConditionType == 1303);
            Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(victory, options, window.BattleEnd));
            var grace = id == 17 ? 11 : 1;
            Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(victory, options, window.BattleEnd.AddDays(grace).AddTicks(-1)));
            Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(victory, options, window.BattleEnd.AddDays(grace)));
            Assert.All(catalog.Missions.Where(m => m.EventRaidId > id),
                m => Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(m, options, window.Start)));
            Assert.Equal("event:" + window.Start.UtcTicks, SpecializedGameplayMissionCatalog.ScopeKey(daily, options));
        }
    }

    [Fact]
    public void MonthlyModeRequiresExplicitUtcAnchorAndEnforcedWindow()
    {
        var options = Options();
        options.RaidSequenceStartAtUtc = default; Assert.False(options.HasValidRaidCalendar());
        options = Options(); options.EnforceWindow = false; Assert.False(options.HasValidRaidCalendar());
        options = Options(); options.RaidSequenceStartAtUtc = options.RaidSequenceStartAtUtc.ToOffset(TimeSpan.FromHours(9));
        Assert.False(options.HasValidRaidCalendar());
    }
}
