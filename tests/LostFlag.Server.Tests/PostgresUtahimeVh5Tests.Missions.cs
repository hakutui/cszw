using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using LostFlag.Server.Application;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;
using BattleScope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresUtahimeVh5Tests
{
    private const int VhDailyMission = 500910801;
    private const int VhTotalMission = 500910703;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FifthVeryHardRealSkipsReachDailyThreeAndTotalFiftyWithoutOtherStageLeakage(string prefix)
    {
        await using var scope = await BattleScope.CreateAsync();
        var clock = new MissionClock(new DateTimeOffset(2026, 10, 24, 19, 59, 0, TimeSpan.Zero));
        using var factory = CreateFactory(scope, clock, new ControlledEventDropRandom());
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var group = Assert.Single(factory.Services.GetRequiredService<RecoveredEventCatalog>().Groups, g => g.EventGroupId == EventGroupId);
        await PublishAtActivityStartAsync(factory.Services, group, clock.Now.AddDays(-20));
        await AssertMissionReleaseReady(factory.Services, clock.Now);
        var session = await EstablishSessionAsync(protocol, prefix);
        await PreparePlayerAsync(factory.Services, scope, session, clock.Now);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SeedMissionEvidence(scope, user, 5009101, 50, 3, clock.Now);
        await AssertMissionCounters(protocol, session, prefix, 0, 0);
        for (var stage = FirstVeryHardStageId; stage < FifthVeryHardStageId; stage++)
            await SeedMissionEvidence(scope, user, stage, 1, 0, clock.Now);
        await SeedMissionEvidence(scope, user, FifthVeryHardStageId, 43, 0, clock.Now);
        await AssertMissionCounters(protocol, session, prefix, 0, 47);
        await factory.Services.GetRequiredService<IBattleSettlementStore>().GetStaminaAsync(user, CancellationToken.None);
        var ticketGrant = await factory.Services.GetRequiredService<IPlayerAssetTransactionStore>().TransactAsync(
            new PlayerAssetTransactionCommand(user, "vh5-mission-three-tickets", "vh5-mission-three-tickets", "utahime_protocol_test_seed", 1,
                [new PlayerAssetMutation(OrdinaryBattleSkipPolicy.SkipTicketAssortmentType,
                    OrdinaryBattleSkipPolicy.SkipTicketItemId, 3)], "{}", clock.Now), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, ticketGrant.Status);
        for (var i = 0; i < 3; i++)
        {
            await scope.RefillStaminaAsync(user);
            AssertSuccess(await Post(protocol, session, prefix, "/quest/battle_skip", SkipBody(), "vh5-mission-skip-" + i));
        }
        var listed = await MissionList(protocol, session, prefix);
        Assert.Equal("3", Mission(listed, VhDailyMission)["progress"]!.ToString());
        Assert.Equal("50", Mission(listed, VhTotalMission)["progress"]!.ToString());
        Assert.Equal("2", Mission(listed, VhDailyMission)["status"]!.ToString());
        Assert.Equal("2", Mission(listed, VhTotalMission)["status"]!.ToString());
        clock.Now = clock.Now.AddMinutes(2);
        await AssertMissionCounters(protocol, session, prefix, 0, 50);
        Assert.Equal("1", Mission(await MissionList(protocol, session, prefix), VhDailyMission)["status"]!.ToString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FifthVeryHardHistoricalEvidenceClaimsOnceAcrossRebuildAndDailyBoundary(string prefix)
    {
        await using var scope = await BattleScope.CreateAsync();
        var clock = new MissionClock(new DateTimeOffset(2026, 10, 24, 19, 59, 0, TimeSpan.Zero));
        SessionCredentials session;
        string paidAssets;
        var receipts = new Dictionary<int, string>();
        var replayReceipts = new Dictionary<int, string>();
        using (var factory = CreateFactory(scope, clock, new ControlledEventDropRandom()))
        {
            var group = Assert.Single(factory.Services.GetRequiredService<RecoveredEventCatalog>().Groups, g => g.EventGroupId == EventGroupId);
            await PublishAtActivityStartAsync(factory.Services, group, clock.Now.AddDays(-20));
            await AssertMissionReleaseReady(factory.Services, clock.Now);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            await PreparePlayerAsync(factory.Services, scope, session, clock.Now);
            var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SeedMissionEvidence(scope, user, FifthVeryHardStageId, 50, 3, clock.Now.AddMinutes(-30));
            await AssertMissionCounters(protocol, session, prefix, 3, 50);
            foreach (var id in new[] { VhDailyMission, VhTotalMission })
            {
                Assert.Equal("2", Mission(await MissionList(protocol, session, prefix), id)["status"]!.ToString());
                var response = await Post(protocol, session, prefix, "/mission/reward_gain", MissionBody(id), "vh5-claim-" + id);
                AssertSuccess(response);
                var body = protocol.DecryptResponseBody(response, session.CryptoKey);
                Assert.NotEmpty(body["rewards"]!.AsArray());
                receipts[id] = body.ToJsonString();
                var replay = await Post(protocol, session, prefix, "/mission/reward_gain", MissionBody(id), "vh5-claim-" + id);
                AssertSuccess(replay);
                Assert.Equal(receipts[id], protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            }
            foreach (var id in new[] { VhDailyMission, VhTotalMission })
            {
                var replay = await Post(protocol, session, prefix, "/mission/reward_gain", MissionBody(id), "vh5-claim-" + id);
                AssertSuccess(replay);
                replayReceipts[id] = protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString();
            }
            paidAssets = (await ReadStateAsync(factory.Services, scope, user, FifthVeryHardStageId)).Assets;
        }
        using var rebuilt = CreateFactory(scope, clock, new ControlledEventDropRandom());
        using var rebuiltClient = rebuilt.CreateClient();
        var durable = new ProtocolTestClient(rebuiltClient);
        foreach (var id in new[] { VhDailyMission, VhTotalMission })
        {
            Assert.Equal("3", Mission(await MissionList(durable, session, prefix), id)["status"]!.ToString());
            var replay = await Post(durable, session, prefix, "/mission/reward_gain", MissionBody(id), "vh5-claim-" + id);
            AssertSuccess(replay);
            Assert.Equal(replayReceipts[id], durable.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            var duplicate = await Post(durable, session, prefix, "/mission/reward_gain", MissionBody(id), "vh5-new-claim-" + id);
            AssertError(duplicate, "mission_already_claimed");
        }
        Assert.Equal(paidAssets, (await ReadStateAsync(rebuilt.Services, scope, long.Parse(session.UserId), FifthVeryHardStageId)).Assets);
        clock.Now = clock.Now.AddMinutes(2);
        await AssertMissionCounters(durable, session, prefix, 0, 50);
        Assert.Equal("1", Mission(await MissionList(durable, session, prefix), VhDailyMission)["status"]!.ToString());
        Assert.Equal("3", Mission(await MissionList(durable, session, prefix), VhTotalMission)["status"]!.ToString());
    }

    private static JsonObject MissionBody(int id) => new() { ["mission_ids"] = new JsonArray(id) };
    private static async Task AssertMissionReleaseReady(IServiceProvider services, DateTimeOffset now)
    {
        var resolution = await services.GetRequiredService<ContentReleaseRequestSnapshotResolver>().ResolveAsync(CancellationToken.None);
        Assert.NotNull(resolution.Revision);
        Assert.Equal(LaunchEventMissionCatalog.ReleaseRevision, resolution.Revision!.Snapshot.MissionRevision);
        Assert.Equal(now, resolution.ResolvedAtUtc);
        var current = await services.GetRequiredService<IEventReleaseStore>().GetCurrentAsync(now, CancellationToken.None);
        Assert.NotNull(current);
        Assert.True(services.GetRequiredService<LaunchEventStageCatalog>().IsPublishedStageSetClosed(EventGroupId, StageIds));
        var revision = await services.GetRequiredService<IEventReleaseStore>().GetRevisionAsync(current!.RevisionId, CancellationToken.None);
        Assert.True(EventReleasePolicy.IsReadyForProjection(revision!));
        Assert.NotNull(services.GetRequiredService<LaunchEventMissionService>());
    }
    private static JsonObject Mission(JsonObject body, int id)
    {
        var rows = body["missions"]!.AsObject().SelectMany(row => row.Value!.AsArray()).OfType<JsonObject>().ToArray();
        var found = rows.Where(row => row["mission_id"]!.ToString() == id.ToString(CultureInfo.InvariantCulture)).ToArray();
        Assert.True(found.Length == 1, $"Missing mission {id}; listed: {string.Join(',', rows.Select(r => r["mission_id"]!.ToString()))}");
        return found[0];
    }
    private static async Task<JsonObject> MissionList(ProtocolTestClient protocol, SessionCredentials session, string prefix)
    {
        var response = await Post(protocol, session, prefix, "/mission/list", new JsonObject());
        AssertSuccess(response);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }
    private static async Task AssertMissionCounters(ProtocolTestClient protocol, SessionCredentials session, string prefix, int daily, int total)
    {
        var body = await MissionList(protocol, session, prefix);
        Assert.Equal(daily.ToString(CultureInfo.InvariantCulture), Mission(body, VhDailyMission)["progress"]!.ToString());
        Assert.Equal(total.ToString(CultureInfo.InvariantCulture), Mission(body, VhTotalMission)["progress"]!.ToString());
    }
    private static async Task SeedMissionEvidence(BattleScope scope, long user, int stage, int clears, int daily, DateTimeOffset now)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at,updated_at)
            VALUES(@user,@stage,@clears,TRUE,7,@now,@now,@now)
            ON CONFLICT(user_id,stage_id) DO UPDATE SET clear_count=EXCLUDED.clear_count,mission_mask=7;
            WITH tickets AS (
                INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json,request_fingerprint,started_at,stamina_cost,state,event_group_id,event_point_delta)
                SELECT gen_random_uuid(),@user,'historical-fixture',@stage,'[]','historical-fixture',@now,1,'expired',9,1
                FROM generate_series(1,@daily) RETURNING ticket_id)
            INSERT INTO event_point_ledger(ticket_id,user_id,event_group_id,stage_id,source_kind,base_points,created_at)
            SELECT ticket_id,@user,9,@stage,'stage_clear',1,@now FROM tickets;
            """, c);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("stage", stage);
        command.Parameters.AddWithValue("clears", clears);
        command.Parameters.AddWithValue("daily", daily);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync();
    }
    private sealed class MissionClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
