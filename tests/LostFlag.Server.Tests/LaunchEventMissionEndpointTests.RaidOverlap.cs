using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventMissionEndpointTests
{
    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task SuzuneDailyDrawingMixedWithRaidOverlapPaysOnceAndReplays(string prefix, bool partiallyPaid)
    {
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"))
            .Groups.Single(g => g.EventGroupId == 5);
        var releases = new InMemoryContentReleaseStore();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group, clock).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", clock.Now.AddDays(-1).ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", clock.Now.AddDays(-1).AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:RaidSequenceStartAtUtc", clock.Now.AddDays(-1).ToString("O"));
        });
        // In-assembly catalogs exercise claims; actual resource publication has separate gates.
        var anchor = clock.Now.AddDays(-1);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        config["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
        config["GameplayPublication:RaidSequenceStartAtUtc"] = anchor.ToString("O");
        foreach (var options in new[]
        {
            factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value,
            factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue
        })
        {
            options.EnableRaidMonthlyCalendar = true;
            options.RaidSequenceStartAtUtc = anchor;
        }
        var deployment = await PublishEventAsync(factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString, 5, group.Stages.Select(s => s.StageId).ToArray(), clock.Now);
        await releases.PublishContentReleaseAsync($"suzune-overlap-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"), clock.Now.AddMinutes(-10), CancellationToken.None,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SeedSuzuneDailyClearsAsync(scope.ConnectionString, user, 60, clock.Now);
        var listed = await ListAsync(protocol, prefix, session);
        Assert.Single(listed["missions"]!["daily_missions"]!.AsArray(), row => row!["mission_id"]!.ToString() == "501510501");
        // Reject malformed mixed requests before the specialized batch can commit.
        foreach (var invalid in new[]
        {
            new JsonObject { ["mission_ids"] = new JsonArray(500510401, 501510501, 1) },
            new JsonObject { ["mission_ids"] = new JsonArray(500510401, 501510501, 501510501) },
            new JsonObject { ["mission_ids"] = new JsonArray(500510401, 501510501), ["extra"] = 1 },
            new JsonObject { ["mission_ids"] = new JsonArray(500510401, 501510501, 500110101) }
        })
        {
            var rejected = await protocol.PostEncryptedAsync(prefix + "/mission/reward_gain", session.CryptoKey,
                invalid, session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
        Assert.Equal(0, await CountClaimsAsync(scope.ConnectionString, user, 500510401));
        Assert.Equal(0, await scope.CountAsync("SELECT count(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id=501510501", user));
        if (partiallyPaid)
            Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(protocol, prefix, session, [501510501])).StatusCode);

        var claim = await ClaimAsync(protocol, prefix, session, [500510401, 501510501]);
        Assert.True(claim.StatusCode == HttpStatusCode.OK, claim.Envelope.ToJsonString());
        var body = protocol.DecryptResponseBody(claim, session.CryptoKey);
        var drawing = Assert.Single(body["rewards"]!.AsArray(), r => r!["any_type"]!.ToString() == "2202")!;
        Assert.Equal("13000003", drawing["any_id"]!.ToString());
        Assert.Equal("1", drawing["any_num"]!.ToString());
        Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, user, 500510401));
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM player_expeditions WHERE user_id=@user_id AND source_mission_claim_id IS NOT NULL", user));
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id=501510501", user));
        Assert.Equal(0, await CountClaimsAsync(scope.ConnectionString, user, 501510501));
        var replay = await ClaimAsync(protocol, prefix, session, [500510401, 501510501]);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM player_expeditions WHERE user_id=@user_id AND source_mission_claim_id IS NOT NULL", user));

        Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, user, 500510401));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task Group15DailyBoardAndClaimAllUseRaidOwner(string prefix)
    {
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"), "launch-event-stage-closure-followup-v1.json")
            .Groups.Single(g => g.EventGroupId == 15);
        var releases = new InMemoryContentReleaseStore();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group, clock).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", clock.Now.AddDays(-1).ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", clock.Now.AddDays(-1).AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:RaidSequenceStartAtUtc", clock.Now.AddDays(-1).ToString("O"));
        });
        // In-assembly catalogs exercise claims; actual resource publication has separate gates.
        var anchor = clock.Now.AddDays(-1);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        config["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
        config["GameplayPublication:RaidSequenceStartAtUtc"] = anchor.ToString("O");
        foreach (var options in new[]
        {
            factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value,
            factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue
        })
        {
            options.EnableRaidMonthlyCalendar = true;
            options.RaidSequenceStartAtUtc = anchor;
        }
        var deployment = await PublishEventAsync(factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString, 15, group.Stages.Select(s => s.StageId).ToArray(), clock.Now);
        await releases.PublishContentReleaseAsync($"raid-board-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"), clock.Now.AddMinutes(-10), CancellationToken.None,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var launch = factory.Services.GetRequiredService<PostgresLaunchEventMissionStore>();
        Assert.Contains(await launch.ListAsync(user, deployment, clock.Now, default), r => r.Mission.MissionId == 501510501);
        var board = await ListAsync(protocol, prefix, session);
        var daily = board["missions"]!["daily_missions"]!.AsArray();
        var ids = daily.Select(r => int.Parse(r!["mission_id"]!.ToString(), CultureInfo.InvariantCulture)).ToArray();
        Assert.Single(ids, id => id == 501510501);
        Assert.Equal(ids.Length, ids.Distinct().Count());
        var claim = await ClaimAsync(protocol, prefix, session, ids);
        Assert.True(claim.StatusCode == HttpStatusCode.OK, claim.Envelope.ToJsonString());
        var body = protocol.DecryptResponseBody(claim, session.CryptoKey);
        var ticket = Assert.Single(body["rewards"]!.AsArray(), r => r!["any_id"]!.ToString() == "19000161");
        Assert.Equal("3", ticket!["any_num"]!.ToString());
        Assert.Equal(HttpStatusCode.OK, (await ClaimAsync(protocol, prefix, session, ids)).StatusCode);
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id=501510501", user));
        Assert.Equal(0, await CountClaimsAsync(scope.ConnectionString, user, 501510501));
    }

    private static async Task SeedSuzuneDailyClearsAsync(string connectionString, long user, int count, DateTimeOffset now)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        await using var seed = new NpgsqlCommand("""
            WITH tickets AS (
                INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,
                    started_at,stamina_cost,state,event_group_id,event_point_delta)
                SELECT gen_random_uuid(),@user,'fixture',5005113,'[]','fixture',@now,1,'expired',5,1
                FROM generate_series(1,@count) RETURNING ticket_id)
            INSERT INTO event_point_ledger(ticket_id,user_id,event_group_id,stage_id,source_kind,base_points,created_at)
                SELECT ticket_id,@user,5,5005113,'stage_clear',1,@now FROM tickets;
            """, c);
        seed.Parameters.AddWithValue("user", user);
        seed.Parameters.AddWithValue("count", count);
        seed.Parameters.AddWithValue("now", now);
        await seed.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData("explicit")]
    [InlineData("legacy")]
    [InlineData("candidate")]
    public async Task OverlappingLaunchCompletedReceiptSurvivesExclusivePartition(string kind)
    {
        var group = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"))
            .Groups.Single(g => g.EventGroupId == 5);
        var releases = new InMemoryContentReleaseStore();
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group, clock);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, "/api");
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var deployment = await PublishEventAsync(factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString, 5, group.Stages.Select(s => s.StageId).ToArray(), clock.Now);
        var catalog = factory.Services.GetRequiredService<LaunchEventMissionCatalog>();
        var store = factory.Services.GetRequiredService<PostgresLaunchEventMissionStore>();
        var oldMissions = catalog.Missions.Where(m => m.MissionId is 501510101 or 501510501).OrderBy(m => m.MissionId).ToArray();
        Assert.Equal(2, oldMissions.Length);
        var operation = kind == "candidate"
            ? PostgresLaunchEventMissionStore.BuildBulkOperationId(oldMissions,
                oldMissions.Select(m => new LaunchMissionProgress(m, m.ConditionType == 1 ? 1 : 0, true)).ToArray(), clock.Now)
            : "mixed-preupgrade:launch";
        var frozen = new JsonObject { ["rewards"] = new JsonArray(), ["user_missions"] = new JsonArray(), ["old_receipt"] = kind };
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            foreach (var m in oldMissions)
            {
                await using var seed = new NpgsqlCommand("""
                    INSERT INTO launch_event_mission_claims(claim_id,user_id,mission_id,event_group_id,claim_date,
                        catalog_revision,deployment_id,progress,rewards_json,claimed_at)
                    VALUES(gen_random_uuid(),@user,@mission,15,@day,@revision,@deployment,@progress,'[]',@now);
                    """, c, t);
                seed.Parameters.AddWithValue("user", user);
                seed.Parameters.AddWithValue("mission", m.MissionId);
                seed.Parameters.AddWithValue("day", LaunchEventMissionCatalog.ClaimDate(m, clock.Now));
                seed.Parameters.AddWithValue("revision", LaunchEventMissionCatalog.Revision);
                seed.Parameters.AddWithValue("deployment", deployment.DeploymentId);
                seed.Parameters.AddWithValue("progress", m.ConditionTarget);
                seed.Parameters.AddWithValue("now", clock.Now);
                await seed.ExecuteNonQueryAsync();
            }
            Assert.Equal(PostgresPlayerOperationClaimStatus.Started, (await PostgresPlayerOperationStore.ClaimAsync(
                c,t,user,"launch_mission/reward_gain",operation,"501510101,501510501",clock.Now,CancellationToken.None)).Status);
            await PostgresPlayerOperationStore.CompleteAsync(c,t,user,"launch_mission/reward_gain",operation,
                "501510101,501510501",frozen.ToJsonString(),clock.Now,CancellationToken.None);
            await t.CommitAsync();
        }
        // No deployment remains: only an exact completed receipt may bypass availability.
        var replay = await store.ClaimAsync(user, [501510101], kind == "explicit" ? operation : null, null,
            clock.Now, CancellationToken.None, isBulkClaim: true,
            legacyReceiptOperation: kind == "legacy" ? operation : null, legacyReceiptIds: [501510101,501510501]);
        Assert.True(JsonNode.DeepEquals(frozen, replay));
        Assert.Equal(2, await scope.CountAsync("SELECT count(*) FROM launch_event_mission_claims WHERE user_id=@user_id",user));
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM player_operations WHERE user_id=@user_id AND route='launch_mission/reward_gain'",user));
        Assert.Equal(0, await scope.CountAsync("SELECT count(*) FROM player_expeditions WHERE user_id=@user_id AND source_mission_claim_id IS NOT NULL",user));
    }
}
