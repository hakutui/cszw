using LostFlag.Server.Storage;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class Event1PointMissionCatalogTests
{
    [Fact]
    public void LoadSolidifiesTheMaster57206V1MissionValues()
    {
        var catalog = Event1PointMissionCatalog.Load();

        Assert.Equal(
            "lostflag-event1-point-missions-master-57206/v1",
            Event1PointMissionCatalog.Revision);
        Assert.Equal(10, catalog.Missions.Count);
        Assert.Equal(
        [
            (500110112, 5001101, 101200001, 100, 2201, 30000006L, 10L, (int?)null),
            (500110113, 5001101, 101200001, 300, 1101, 0L, 30000L, 500110112),
            (500110114, 5001101, 101200001, 500, 2201, 1000004L, 1L, 500110113),
            (500110115, 5001101, 101200001, 1000, 1002, 0L, 100L, 500110114),
            (500110116, 5001101, 101200001, 1500, 2201, 5000001L, 1L, 500110115),
            (500110117, 5001101, 101200001, 2500, 2201, 5000001L, 1L, 500110116),
            (500110118, 5001101, 101200001, 5000, 2201, 5000001L, 1L, 500110117),
            (500110119, 5001101, 101200001, 10000, 2501, 33001L, 1L, 500110118),
            (500110120, 5001101, 101200001, 15000, 2201, 5000001L, 3L, 500110119),
            (500110121, 5001101, 101200001, 20000, 1002, 0L, 1000L, 500110120)
        ],
            catalog.Missions.Select(mission =>
                (
                    mission.MissionId,
                    mission.MissionGroupId,
                    mission.ConditionId,
                    mission.PointThreshold,
                    mission.RewardType,
                    mission.RewardId,
                    mission.RewardNumber,
                    mission.PrerequisiteMissionId)));
    }

    [Fact]
    public void TryGetMissionIndexesKnownIdsAndRejectsUnknownIds()
    {
        var catalog = Event1PointMissionCatalog.Load();

        Assert.True(catalog.TryGetMission(500110119, out var mission));
        Assert.Equal(10000, mission!.PointThreshold);
        Assert.Equal(500110118, mission.PrerequisiteMissionId);
        Assert.False(catalog.TryGetMission(500110111, out _));
        Assert.False(catalog.TryGetMission(500110122, out _));
    }

    [Fact]
    public void LoadKeepsTheFirstAndLastPointThresholdBoundaries()
    {
        var catalog = Event1PointMissionCatalog.Load();

        var first = Assert.IsType<Event1PointMission>(catalog.Missions.First());
        var last = Assert.IsType<Event1PointMission>(catalog.Missions.Last());
        Assert.Equal((500110112, 100, (int?)null),
            (first.MissionId, first.PointThreshold, first.PrerequisiteMissionId));
        Assert.Equal((500110121, 20000, 500110120),
            (last.MissionId, last.PointThreshold, last.PrerequisiteMissionId));
    }

    [Fact]
    public void LoadMatchesTheMaster57206V1DriftBaseline()
    {
        var catalog = Event1PointMissionCatalog.Load();

        Assert.Equal(
            [100, 300, 500, 1000, 1500, 2500, 5000, 10000, 15000, 20000],
            catalog.Missions.Select(mission => mission.PointThreshold));
        Assert.All(catalog.Missions, mission =>
        {
            Assert.Equal(Event1PointMissionCatalog.MissionGroupId, mission.MissionGroupId);
            Assert.Equal(Event1PointMissionCatalog.ConditionId, mission.ConditionId);
            Assert.True(PlayerAssetPolicy.IsSupported(mission.RewardType, mission.RewardId));
        });
    }

    [Fact]
    public void MissionProjectionUsesLifetimePointsAndUnlocksTheNativeChainByClaim()
    {
        var beforeClaim = MissionFlowService.BuildListBody(
            stageProgress: null,
            claimedMissionIds: new HashSet<int>(),
            eventProgress: new PlayerEventProgressState(1, 105, 105),
            eventMissionsAvailable: true,
            eventMissionCatalog: Event1PointMissionCatalog.Load());
        var firstOnly = beforeClaim["missions"]!["event_missions"]!.AsArray();
        var first = Assert.IsType<System.Text.Json.Nodes.JsonObject>(Assert.Single(firstOnly));
        Assert.Equal("500110112", first["mission_id"]!.GetValue<string>());
        Assert.Equal("2", first["status"]!.GetValue<string>());
        Assert.Equal("105", first["progress"]!.GetValue<string>());

        var afterClaim = MissionFlowService.BuildListBody(
            stageProgress: null,
            claimedMissionIds: new HashSet<int> { 500110112 },
            eventProgress: new PlayerEventProgressState(1, 5, 4_201),
            eventMissionsAvailable: true,
            eventMissionCatalog: Event1PointMissionCatalog.Load());
        var visible = afterClaim["missions"]!["event_missions"]!.AsArray();
        Assert.Equal(["500110112", "500110113"], visible
            .Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.Equal(["3", "2"], visible
            .Select(row => row!["status"]!.GetValue<string>()));
        Assert.Equal("1", visible[0]!["chunked_huge_int_progress"]!["progress_24_13"]!
            .GetValue<string>());
        Assert.Equal("105", visible[0]!["chunked_huge_int_progress"]!["progress_12_1"]!
            .GetValue<string>());
    }

    [Fact]
    public void EventMissionPolicyUsesTotalPointsAndRequiresThePreviousClaim()
    {
        var first = new[] { 500110112 };
        var second = new[] { 500110113 };

        Assert.True(MissionRewardClaimPolicy.IsEventPointCompleted(
            new PlayerEventProgressState(1, 0, 300),
            first));
        Assert.False(MissionRewardClaimPolicy.IsEventPointCompleted(
            new PlayerEventProgressState(1, 500, 99),
            first));
        Assert.True(MissionRewardClaimPolicy.AreEventPrerequisitesSatisfied(
            new HashSet<int>(),
            first));
        Assert.False(MissionRewardClaimPolicy.AreEventPrerequisitesSatisfied(
            new HashSet<int>(),
            second));
        Assert.True(MissionRewardClaimPolicy.AreEventPrerequisitesSatisfied(
            new HashSet<int> { 500110112 },
            second));
    }
}
