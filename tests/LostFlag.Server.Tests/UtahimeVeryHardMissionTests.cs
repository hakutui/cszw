using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UtahimeVeryHardMissionTests
{
    [Theory]
    [InlineData(500910801, 1, 3)]
    [InlineData(500910703, 0, 50)]
    public void EveryVeryHardMissionIncludesThePublishedFifthStage(int id, int reset, long target)
    {
        var mission = Assert.Single(LaunchEventMissionCatalog.Load().Missions, m => m.MissionId == id);
        Assert.Equal(302, mission.ConditionType);
        Assert.Equal(reset, mission.ResetType);
        Assert.Equal(target, mission.ConditionTarget);
        Assert.Equal(new[] { 5009113, 5009114, 5009115, 5009116, 5009117 }, mission.ConditionStageIds);
    }

    [Theory]
    [InlineData(500910801, 3, 900, 3)]
    [InlineData(500910801, 75, 148, 75)]
    [InlineData(500910801, 0, 148, 0)]
    [InlineData(500910703, 0, 50, 50)]
    [InlineData(500910703, 75, 148, 148)]
    public void FifthStageUsesTheExistingDailyOrLifetimeEvidence(int id, long daily, long lifetime, long expected)
    {
        var mission = Assert.Single(LaunchEventMissionCatalog.Load().Missions, m => m.MissionId == id);
        Assert.Equal(expected, Resolve(mission, new() { [5009117] = lifetime }, new() { [5009117] = daily }));
    }

    [Theory]
    [InlineData(500910801)]
    [InlineData(500910703)]
    public void CombinesAllFiveVeryHardStagesAndExcludesHardAndRerun(int id)
    {
        var mission = Assert.Single(LaunchEventMissionCatalog.Load().Missions, m => m.MissionId == id);
        var counts = new Dictionary<int, long>
        {
            [5009113] = 1, [5009114] = 2, [5009115] = 3, [5009116] = 4, [5009117] = 5,
            [5009112] = 100, [5023117] = 100
        };
        Assert.Equal(15, Resolve(mission, counts, counts));
    }

    [Fact]
    public void RerunVeryHardMissionsRetainTheirOwnStageIdentity()
    {
        var missions = LaunchEventMissionCatalog.Load().Missions
            .Where(m => m.EventGroupId == 23 && m.ConditionType == 302).ToArray();
        Assert.NotEmpty(missions);
        Assert.All(missions, mission =>
        {
            Assert.DoesNotContain(5009117, mission.ConditionStageIds);
            Assert.Equal(0, Resolve(mission, new() { [5009117] = 75 }, new() { [5009117] = 75 }));
        });
    }

    private static long Resolve(LaunchEventMission mission, Dictionary<int, long> stages, Dictionary<int, long> daily) =>
        PostgresLaunchEventMissionStore.ResolveConditionProgress(mission, stages, new Dictionary<int, long>(),
            new Dictionary<int, long>(), daily,
            new Dictionary<int, SpecializedGameplayMissionService.FeaturedUnitProgress>(),
            Array.Empty<SpecializedGameplayMissionService.FeaturedVictory>(), DateTimeOffset.UnixEpoch);
}
