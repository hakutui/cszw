using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventMissionClaimSelectionTests
{
    private readonly LaunchEventMissionCatalog catalog = LaunchEventMissionCatalog.Load();

    [Fact]
    public void BulkCandidatesPayOnlyAchievedUnclaimedPrerequisiteClosure()
    {
        var missions = new[] { Mission(500110107), Mission(500110106), Mission(500110105), Mission(500110104) };
        var progress = new[]
        {
            new LaunchMissionProgress(missions[0], 50, false),
            new LaunchMissionProgress(missions[1], 24, false),
            new LaunchMissionProgress(missions[2], 8, false),
            new LaunchMissionProgress(missions[3], 8, true)
        }.ToDictionary(row => row.Mission.MissionId);
        var prior = new HashSet<int> { 500110104 };

        var selected = PostgresLaunchEventMissionStore.SelectClaims(missions, progress, prior, isBulkClaim: true);

        Assert.Equal(new[] { 500110105 }, selected.Select(row => row.Mission.MissionId));
        Assert.Equal(new[] { 500110104 }, prior);
        Assert.Empty(PostgresLaunchEventMissionStore.SelectClaims([missions[3]], progress, prior, isBulkClaim: true));
    }

    [Fact]
    public void SingleClaimStillRejectsPaidUnfinishedAndMissingPrerequisites()
    {
        var mission = Mission(500110105);
        var prior = new HashSet<int>();
        var progress = new Dictionary<int, LaunchMissionProgress> { [mission.MissionId] = new(mission, 8, false) };
        Assert.Equal("mission_not_completed", Assert.Throws<ProtocolException>(() =>
            PostgresLaunchEventMissionStore.SelectClaims([mission], progress, prior, false)).Code);
        prior.Add(500110104);
        progress[mission.MissionId] = new(mission, 7, false);
        Assert.Equal("mission_not_completed", Assert.Throws<ProtocolException>(() =>
            PostgresLaunchEventMissionStore.SelectClaims([mission], progress, prior, false)).Code);
        prior.Add(mission.MissionId);
        Assert.Equal("mission_already_claimed", Assert.Throws<ProtocolException>(() =>
            PostgresLaunchEventMissionStore.SelectClaims([mission], progress, prior, false)).Code);
    }

    [Fact]
    public void LegacyBulkReceiptSurvivesClaimFlagChangesButAdvancesWithNewAchievement()
    {
        var missions = new[] { Mission(500110101), Mission(500110104) };
        var now = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);
        var progress = missions.Select(m => new LaunchMissionProgress(m, 1, false)).ToArray();
        var operation = PostgresLaunchEventMissionStore.BuildBulkOperationId(missions, progress, now);
        Assert.True(PlayerOperationIdPolicy.IsValid(operation));
        Assert.Equal(operation, PostgresLaunchEventMissionStore.BuildBulkOperationId(
            missions.Reverse().ToArray(), progress.Select(p => p with { Claimed = true }).ToArray(), now));
        Assert.NotEqual(operation, PostgresLaunchEventMissionStore.BuildBulkOperationId(
            missions, progress.Select(p => p with { Progress = 3 }).ToArray(), now));
    }

    private LaunchEventMission Mission(int id)
    {
        Assert.True(catalog.TryGet(id, out var mission));
        return mission!;
    }
}
