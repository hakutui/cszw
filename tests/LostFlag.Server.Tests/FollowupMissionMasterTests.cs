using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FollowupMissionMasterTests
{
    [Fact]
    public void EveryRecoveredMissionRetainsOriginalConditionGroupAndPrerequisite()
    {
        using var stream = typeof(LaunchEventMissionCatalog).Assembly.GetManifestResourceStream("LostFlag.FollowupEventMissions")!;
        using var document = JsonDocument.Parse(stream);
        var catalog = LaunchEventMissionCatalog.Load();
        foreach (var row in document.RootElement.GetProperty("missions").EnumerateArray())
        {
            var original = row.GetProperty("source");
            var raw = original.GetProperty("mission");
            var condition = original.GetProperty("condition");
            var group = original.GetProperty("mission_group");
            Assert.True(catalog.TryGet(int.Parse(raw.GetProperty("id").GetString()!), out var m));
            Assert.Equal(int.Parse(condition.GetProperty("condition_type").GetString()!), m!.ConditionType);
            Assert.Equal(int.Parse(condition.GetProperty("condition_id").GetString()!), m.ConditionId);
            Assert.Equal(int.Parse(condition.GetProperty("sub_condition_type").GetString()!), m.SubConditionType);
            Assert.Equal(int.Parse(condition.GetProperty("sub_condition").GetString()!), m.SubCondition);
            Assert.Equal(long.Parse(raw.GetProperty("condition_value").GetString()!), m.ConditionTarget);
            Assert.Equal(int.Parse(group.GetProperty("reset_type").GetString()!), m.ResetType);
            Assert.Equal(int.Parse(group.GetProperty("mission_category").GetString()!), m.Category);
            Assert.Equal(raw.GetProperty("unlock_condition_type").GetString() == "4401"
                ? int.Parse(raw.GetProperty("unlock_condition_id").GetString()!) : (int?)null, m.PrerequisiteMissionId);
        }
    }

    [Fact]
    public void AreaClearConditionsKeepExactVhStagesAndSourceReset()
    {
        var catalog = LaunchEventMissionCatalog.Load();
        Assert.True(catalog.TryGet(500710115, out var cumulative));
        Assert.True(catalog.TryGet(500710301, out var daily));
        Assert.Equal(50071103, cumulative!.ConditionId);
        Assert.Equal(new[] { 5007113, 5007114, 5007115, 5007116, 5007117 }, cumulative.ConditionStageIds);
        Assert.Equal(cumulative.ConditionStageIds, daily!.ConditionStageIds);
        var totals = new Dictionary<int, long> { [5007113] = 7, [5007114] = 4, [5007101] = 100 };
        var today = new Dictionary<int, long> { [5007113] = 2, [5007101] = 90 };
        Assert.Equal(0, cumulative.ResetType);
        Assert.Equal(1, daily.ResetType);
        Assert.Equal(11, Progress(cumulative, totals, today));
        Assert.Equal(2, Progress(daily, totals, today));
    }

    [Fact]
    public void CorrectedOnceOnlyMissionKeepsItsEarlierMistakenDailyClaim()
    {
        var catalog = LaunchEventMissionCatalog.Load();
        Assert.True(catalog.TryGet(500710115, out var once));
        Assert.True(catalog.TryGet(500710301, out var daily));
        var now = new DateTimeOffset(2026, 10, 12, 14, 0, 0, TimeSpan.FromHours(9));
        var yesterday = LaunchEventMissionCatalog.BusinessDate(now).AddDays(-1);
        Assert.True(PostgresLaunchEventMissionStore.IsClaimCurrent(once!, yesterday, now));
        Assert.False(PostgresLaunchEventMissionStore.IsClaimCurrent(daily!, yesterday, now));
        Assert.True(PostgresLaunchEventMissionStore.IsClaimCurrent(daily!, LaunchEventMissionCatalog.BusinessDate(now), now));
    }

    [Fact]
    public void FeaturedWinsUseUnitAndOpeningTimeAndPreserveSkipCounts()
    {
        var opened = new DateTimeOffset(2026, 10, 12, 0, 0, 0, TimeSpan.Zero);
        var m = new LaunchEventMission(1, 15, 1, 311, 0, 30, null, 0, 3, 0, 1000,
            [new(1002, 0, 100)], null) { SubConditionType = 2, SubCondition = 6101 };
        var victories = new[] {
            new SpecializedGameplayMissionService.FeaturedVictory(6101, opened.AddSeconds(-1), 100),
            new SpecializedGameplayMissionService.FeaturedVictory(6101, opened, 1),
            new SpecializedGameplayMissionService.FeaturedVictory(6101, opened.AddSeconds(1), 5),
            new SpecializedGameplayMissionService.FeaturedVictory(6102, opened.AddSeconds(1), 100) };
        Assert.Equal(6, Progress(m, new Dictionary<int, long>(), new Dictionary<int, long>(), victories, opened));
        var units = new Dictionary<int, SpecializedGameplayMissionService.FeaturedUnitProgress> {
            [6101] = new(4, 13), [6102] = new(5, 15) };
        Assert.Equal(4, Progress(m with { ConditionType = 203, ConditionId = 6101 },
            new Dictionary<int, long>(), new Dictionary<int, long>(), units: units));
        Assert.Equal(13, Progress(m with { ConditionType = 204, ConditionId = 6101 },
            new Dictionary<int, long>(), new Dictionary<int, long>(), units: units));
    }

    [Fact]
    public void StoryRewardsHaveDirectBindingsOrVerifiedAbsenceAndBundlesStayExpanded()
    {
        var missions = LaunchEventMissionCatalog.Load().Missions.Where(m => m.EventGroupId >= 7).ToArray();
        Assert.Contains(missions, m => m.Rewards.Count > 1);
        Assert.All(missions, m => Assert.DoesNotContain(m.Rewards, r => r.AnyType == 101));
        var stories = missions.Where(m => m.Rewards.Any(r => r.AnyType == 4204)).ToArray();
        Assert.Equal(139, stories.Count(m => m.UnlocksEpisodeId is not null));
        Assert.Equal(119, stories.Count(m => m.UnlocksEpisodeId is null));
        Assert.All(stories, m => {
            Assert.NotNull(m.StoryUnlockEvidence);
            Assert.Equal(m.UnlocksEpisodeId is int id ? new[] { id } : [], m.StoryUnlockEvidence!.EpisodeIds);
            Assert.Equal(m.UnlocksEpisodeId is null ? "no_episode_gate_in_original_master" : "direct_master_dependency",
                m.StoryUnlockEvidence.State);
        });
        Assert.True(LaunchEventMissionCatalog.Load().TryGet(508010484, out var mainStory));
        Assert.Equal(10120017, mainStory!.UnlocksEpisodeId);
    }

    private static long Progress(LaunchEventMission mission, IReadOnlyDictionary<int, long> totals,
        IReadOnlyDictionary<int, long> daily,
        IReadOnlyList<SpecializedGameplayMissionService.FeaturedVictory>? victories = null,
        DateTimeOffset from = default,
        IReadOnlyDictionary<int, SpecializedGameplayMissionService.FeaturedUnitProgress>? units = null) =>
        PostgresLaunchEventMissionStore.ResolveConditionProgress(mission, totals, new Dictionary<int, long>(),
            new Dictionary<int, long>(), daily,
            units ?? new Dictionary<int, SpecializedGameplayMissionService.FeaturedUnitProgress>(), victories ?? [], from);
}
