using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventMissionOperationIdTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ShortLegacyBatchUsesAnAllowedSeparator()
    {
        var missions = LaunchEventMissionCatalog.Load().Missions
            .Where(mission => mission.MissionId is 500110101 or 500110104).ToArray();

        var operation = PostgresLaunchEventMissionStore.BuildOperationId(missions, null, Now);

        Assert.Equal("legacy:500110101:19700101_500110104:19700101", operation);
        Assert.True(PlayerOperationIdPolicy.IsValid(operation));
    }

    [Fact]
    public void LongLegacyBatchKeepsThePreviouslyPersistedHash()
    {
        var missions = LaunchEventMissionCatalog.Load().Missions
            .Where(mission => mission.EventGroupId == 1)
            .OrderBy(mission => mission.MissionId).Take(7).ToArray();
        var originalKey = "legacy:" + string.Join(',', missions.Select(mission =>
            $"{mission.MissionId}:{LaunchEventMissionCatalog.ClaimDate(mission, Now):yyyyMMdd}"));
        Assert.True(originalKey.Length > PlayerOperationIdPolicy.MaxLength);
        var originalOperation = "batch:" + JsonSemanticFingerprint.Compute(
            new JsonObject { ["key"] = originalKey });

        var operation = PostgresLaunchEventMissionStore.BuildOperationId(missions, null, Now);

        Assert.Equal(originalOperation, operation);
        Assert.True(PlayerOperationIdPolicy.IsValid(operation));
    }

    [Fact]
    public void SupportedBatchSizesProduceValidOrderIndependentIds()
    {
        foreach (var group in LaunchEventMissionCatalog.Load().Missions.GroupBy(mission => mission.EventGroupId))
        {
            var missions = group.OrderBy(mission => mission.MissionId).ToArray();
            for (var count = 1; count <= missions.Length; count++)
            {
                var batch = missions.Take(count).ToArray();
                var operation = PostgresLaunchEventMissionStore.BuildOperationId(batch, null, Now);

                Assert.True(PlayerOperationIdPolicy.IsValid(operation), operation);
                Assert.Equal(operation, PostgresLaunchEventMissionStore.BuildOperationId(
                    batch.Reverse().ToArray(), null, Now));
            }
        }
    }

    [Fact]
    public void SingleMissionIdsKeepPermanentAndDailyReplayScopes()
    {
        var catalog = LaunchEventMissionCatalog.Load();
        var permanent = Assert.Single(catalog.Missions, mission => mission.MissionId == 500110101);
        var daily = Assert.Single(catalog.Missions, mission => mission.MissionId == 500110301);
        var beforeReset = new DateTimeOffset(2026, 9, 30, 4, 59, 59, TimeSpan.FromHours(9));
        var atReset = beforeReset.AddSeconds(1);

        Assert.Equal("legacy:500110101:19700101",
            PostgresLaunchEventMissionStore.BuildOperationId([permanent], null, beforeReset));
        Assert.Equal("legacy:500110101:19700101",
            PostgresLaunchEventMissionStore.BuildOperationId([permanent], null, atReset));
        Assert.Equal("legacy:500110301:20260929",
            PostgresLaunchEventMissionStore.BuildOperationId([daily], null, beforeReset));
        Assert.Equal("legacy:500110301:20260930",
            PostgresLaunchEventMissionStore.BuildOperationId([daily], null, atReset));
    }

    [Fact]
    public void ExplicitOperationIdRemainsUnchangedAcrossDailyRollover()
    {
        var missions = LaunchEventMissionCatalog.Load().Missions
            .Where(mission => mission.EventGroupId == 1).ToArray();
        const string operation = "client.retry_01:step-2";

        Assert.Equal(operation, PostgresLaunchEventMissionStore.BuildOperationId(missions, operation, Now));
        Assert.Equal(operation, PostgresLaunchEventMissionStore.BuildOperationId(missions, operation, Now.AddDays(1)));
    }
}
