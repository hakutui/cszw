using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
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
    public async Task OrdinaryActivityTicketMissionGrantsUniversalTicketAndPreservesOldReceipts(string prefix)
    {
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"))
            .Groups.Single(g => g.EventGroupId == 1);
        var releases = new InMemoryContentReleaseStore();
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group);
        var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var deployment = await PublishEventAsync(factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString, group.EventGroupId, group.Stages.Select(s => s.StageId).ToArray(), now);
        await releases.PublishContentReleaseAsync($"ticket-mission-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"), now.AddMinutes(-5), CancellationToken.None,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
                VALUES(@user,1,1500,1500,@now);
                INSERT INTO launch_event_mission_claims(claim_id,user_id,mission_id,event_group_id,claim_date,
                    catalog_revision,deployment_id,progress,rewards_json,claimed_at)
                VALUES(gen_random_uuid(),@user,500110115,1,DATE '1970-01-01',@revision,@deployment,1000,'[]',@now);
                """, c);
            cmd.Parameters.AddWithValue("user", user);
            cmd.Parameters.AddWithValue("now", now);
            cmd.Parameters.AddWithValue("revision", LaunchEventMissionCatalog.Revision);
            cmd.Parameters.AddWithValue("deployment", deployment.DeploymentId);
            await cmd.ExecuteNonQueryAsync();
        }
        var response = await ClaimAsync(protocol, prefix, session, [500110116], "ordinary-ticket-claim");
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        var first = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Contains(first["rewards"]!.AsArray(), r => r!["any_type"]!.ToString() == "2201" && r["any_id"]!.ToString() == "5000001");
        var replay = await ClaimAsync(protocol, prefix, session, [500110116], "ordinary-ticket-claim");
        Assert.True(JsonNode.DeepEquals(first, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT amount FROM player_asset_balances WHERE user_id=@user AND assortment_type=2201 AND asset_id=5000001;", c);
            cmd.Parameters.AddWithValue("user", user);
            Assert.Equal(1L, await cmd.ExecuteScalarAsync());
        }
        Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, user, 500110116));
    }
}
