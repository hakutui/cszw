using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventMissionEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CompletedQ101DoesNotCreateInvisibleNormalMissionBadges(string prefix)
    {
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"));
        var group = Assert.Single(closure.Groups, candidate => candidate.EventGroupId == 1);
        var releases = new InMemoryContentReleaseStore();
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group);
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var deployment = await PublishEventAsync(factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString, group.EventGroupId, group.Stages.Select(stage => stage.StageId).ToArray(), now);
        await releases.PublishContentReleaseAsync($"native-mission-badge-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"), now.AddMinutes(-10), CancellationToken.None,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SeedCompletedStageAsync(scope.ConnectionString, userId, FirstNormalStageSettlementPolicy.StageId, 1, now);
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_stage_progress SET mission_mask = 7 WHERE user_id = @user_id AND stage_id = @stage_id;", connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("stage_id", FirstNormalStageSettlementPolicy.StageId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        var listing = await ListAsync(protocol, prefix, session);
        var normal = listing["missions"]!["normal_missions"]!.AsArray();
        Assert.DoesNotContain(normal, row => RequiredString(row!.AsObject(), "mission_id") is "20011" or "20012" or "20013");
        foreach (var route in new[] { "/user/preload", "/user/home" })
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}{route}", session.CryptoKey,
                new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            var notification = Assert.Single(body["notifications"]!.AsArray(), row =>
                RequiredString(row!.AsObject(), "type") == NotificationProtocolProjection.MissionType);
            var badge = Assert.Single(notification!["data"]!.AsArray(), row => RequiredString(row!.AsObject(), "category") == "2");
            Assert.Equal(normal.Count(row => RequiredString(row!.AsObject(), "status") == "2").ToString(CultureInfo.InvariantCulture),
                RequiredString(badge!.AsObject(), "count"));
        }
        // Listing affects projection only; the persisted star evidence survives.
        var progress = await factory.Services.GetRequiredService<IStageMissionProgressReader>()
            .GetStageProgressAsync(userId, FirstNormalStageSettlementPolicy.StageId, CancellationToken.None);
        Assert.Equal(7, progress!.MissionMask);
    }
}
