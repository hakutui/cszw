using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NotificationProtocolProjectionTests
{
    [Fact]
    public void ExpeditionOnlySnapshotDoesNotOverwriteOtherNativeBadges()
    {
        var notifications = NotificationProtocolProjection.Build([]);

        var expedition = Assert.Single(notifications)!;
        Assert.Equal("30", expedition["type"]!.GetValue<string>());
        Assert.Equal("0", expedition["data"]![0]!["count"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(1, "1")]
    [InlineData(2, "2")]
    [InlineData(100, "100")]
    public void ExpeditionBadgeReportsTheExactClaimableCount(int claimable, string expected)
    {
        var states = Enumerable.Range(0, claimable)
            .Select(index => State(index, ExpeditionLifecycleStatus.Claimable))
            .ToArray();

        var notifications = NotificationProtocolProjection.Build(states);

        Assert.Equal(expected, notifications[0]!["data"]![0]!["count"]!.GetValue<string>());
        Assert.Equal("-1", notifications[0]!["data"]![0]!["category"]!.GetValue<string>());
        Assert.Equal("0", notifications[0]!["data"]![0]!["is_full"]!.GetValue<string>());
    }

    [Fact]
    public void RunningBeforeDiscardedAndClaimedRequestsAreNotClaimable()
    {
        var states = new[]
        {
            State(1, ExpeditionLifecycleStatus.Running),
            State(2, ExpeditionLifecycleStatus.Before),
            State(3, ExpeditionLifecycleStatus.Discarded),
            State(4, ExpeditionLifecycleStatus.Claimed),
            State(5, ExpeditionLifecycleStatus.Claimable)
        };

        var notifications = NotificationProtocolProjection.Build(states);

        Assert.Equal("1", notifications[0]!["data"]![0]!["count"]!.GetValue<string>());
    }

    [Fact]
    public void NativeMissionAndPresentBadgesCountOnlyClaimableState()
    {
        var board = new JsonObject
        {
            ["missions"] = new JsonObject
            {
                ["daily_missions"] = Rows("1", "2", "3"),
                ["normal_missions"] = Rows("2", "2"),
                ["campaign_missions"] = Rows("3"),
                ["event_missions"] = Rows("2", "3")
            }
        };
        var notifications = NotificationProtocolProjection.Build(
            [], board, 104, new Dictionary<int, int> { [201] = 2, [202] = 0 });

        Assert.Equal("3", CountFor(notifications, "10"));
        var tabs = notifications.Single(row => row!["type"]!.GetValue<string>() == "10")!["data"]!.AsArray();
        Assert.Equal(["1", "2", "3"], tabs.Select(row => row!["category"]!.GetValue<string>()));
        Assert.Equal(["1", "2", "0"], tabs.Select(row => row!["count"]!.GetValue<string>()));
        Assert.Equal("1", CountFor(notifications, "11"));
        Assert.Equal("104", CountFor(notifications, "20"));
        var character = notifications.Single(row => row!["type"]!.GetValue<string>() == "12")!;
        Assert.Equal("201", character["data"]![0]!["category"]!.GetValue<string>());
        Assert.Equal("2", character["data"]![0]!["count"]!.GetValue<string>());
        Assert.Equal("202", character["data"]![1]!["category"]!.GetValue<string>());
        Assert.Equal("0", character["data"]![1]!["count"]!.GetValue<string>());

        board["missions"]!["daily_missions"] = Rows("3", "3", "3");
        board["missions"]!["normal_missions"] = Rows("3", "3");
        board["missions"]!["event_missions"] = Rows("3", "3");
        var claimed = NotificationProtocolProjection.Build([], board, 0);
        Assert.Equal("0", CountFor(claimed, "10"));
        Assert.Equal("0", CountFor(claimed, "11"));
        Assert.Equal("0", CountFor(claimed, "20"));
    }

    [Fact]
    public void CharacterBadgeUsesProgressAndTheDurableClaimSet()
    {
        var catalog = CharacterMissionCatalog.LoadJson(
            """
            {
              "revision": "lf-character-missions-v1",
              "groups": [{ "groupId": 4020101, "unitId": 201, "missions": [
                { "missionId": 402010101, "sortNo": 1, "description": "level", "conditionType": 202,
                  "conditionValue": 5, "rewardType": 2201, "rewardId": 30000006, "rewardNum": 1 },
                { "missionId": 402010102, "sortNo": 2, "description": "wins", "conditionType": 311,
                  "conditionValue": 1, "rewardType": 2201, "rewardId": 30000006, "rewardNum": 1 },
                { "missionId": 402010103, "sortNo": 3, "description": "pending", "conditionType": 202,
                  "conditionValue": 99, "rewardType": 2201, "rewardId": 30000006, "rewardNum": 1 }
              ] }]
            }
            """);
        var unit = new PlayerUnitRecord(201, DateTimeOffset.UnixEpoch, 5, 0, 0, 0, 0, false, 0, 0);
        var counters = new CharacterMissionCounters(1, 0, new HashSet<int>());

        Assert.Equal(1, MissionFlowService.CountClaimableCharacterMissions(
            catalog, unit, counters, new HashSet<int> { 402010101 }));
        Assert.Equal(0, MissionFlowService.CountClaimableCharacterMissions(
            catalog, unit, counters, new HashSet<int> { 402010101, 402010102 }));
    }

    private static JsonArray Rows(params string[] statuses) => new(
        statuses.Select(status => (JsonNode?)new JsonObject { ["status"] = status }).ToArray());

    private static string CountFor(JsonArray notifications, string type) =>
        notifications.Single(row => row!["type"]!.GetValue<string>() == type)!
            ["data"]!.AsArray().Sum(row => int.Parse(row!["count"]!.GetValue<string>())).ToString();

    private static ExpeditionRequestState State(int id, ExpeditionLifecycleStatus status) =>
        new(
            UserId: 1,
            AuthId: id,
            RunId: Guid.NewGuid(),
            RequestRevision: "test",
            RewardRevision: "test",
            Status: status,
            Position: id,
            EventId: 0,
            RequestId: id,
            DeckId: 0,
            Strength: 0,
            OrderAvailableAtUtc: DateTimeOffset.UnixEpoch,
            ReceivedAtUtc: DateTimeOffset.UnixEpoch,
            EndAtUtc: DateTimeOffset.UnixEpoch,
            DurationSeconds: 1,
            ReducedTime: 0,
            IsExpired: false,
            DeckJson: "[]",
            AcceptFingerprint: null,
            FinishFingerprint: null,
            FinishResponseJson: null);
}
