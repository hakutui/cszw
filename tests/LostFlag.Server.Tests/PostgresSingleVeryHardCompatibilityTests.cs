using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;
using BattleScope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

public sealed class PostgresSingleVeryHardCompatibilityTests
{
    private const int EventGroupId = 15;
    private const int EventTopGroupId = 1501;
    private const int FirstVeryHardStageId = 5015108;
    private const int FifthVeryHardStageId = 5015112;
    private static readonly int[] StageIds = Enumerable.Range(5015101, 12).ToArray();
    private static readonly (int Position, int UnitId)[] Deck = [(1, 101), (2, 801), (3, 201), (4, 1001)];

    [Fact]
    public async Task CompatibilityMigrationDefersHistoryScanAndSupportsOnlineValidation()
    {
        await using var scope = await BattleScope.CreateAsync();
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        const string constraints = "'ck_battle_tickets_stage_id','ck_player_stage_progress_stage_id'," +
            "'ck_battle_reward_ledger_stage_id','ck_battle_tickets_event_combat_snapshot','ck_battle_tickets_drop_snapshot'";
        await using (var pending = new NpgsqlCommand($"SELECT count(*) FROM pg_constraint WHERE connamespace=current_schema()::regnamespace AND conname IN ({constraints}) AND NOT convalidated", connection))
            Assert.Equal(5L, await pending.ExecuteScalarAsync());
        foreach (var (table, name) in new[]
        {
            ("battle_tickets", "ck_battle_tickets_stage_id"),
            ("player_stage_progress", "ck_player_stage_progress_stage_id"),
            ("battle_reward_ledger", "ck_battle_reward_ledger_stage_id"),
            ("battle_tickets", "ck_battle_tickets_event_combat_snapshot"),
            ("battle_tickets", "ck_battle_tickets_drop_snapshot")
        })
        {
            await using var validate = new NpgsqlCommand($"ALTER TABLE {table} VALIDATE CONSTRAINT {name}", connection);
            await validate.ExecuteNonQueryAsync();
        }
        await using var validated = new NpgsqlCommand($"SELECT count(*) FROM pg_constraint WHERE connamespace=current_schema()::regnamespace AND conname IN ({constraints}) AND convalidated", connection);
        Assert.Equal(5L, await validated.ExecuteScalarAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ActualVeryHardBattlesUnlockAllFiveAtEventStartAndPersistFinishAndSkipReplay(string prefix)
    {
        await using var scope = await BattleScope.CreateAsync();
        // Whole seconds survive PostgreSQL timestamp precision without moving
        // the historical phase a fraction of a tick past the activity start.
        var clock = new FrozenClock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        var random = new ControlledEventDropRandom();
        SessionCredentials session;
        JsonObject fifthFinish = null!;
        string fifthResponse = null!;
        string frozenDrop = null!;
        string frozenCombat = null!;
        SingleVeryHardState afterFifth = null!;
        long userId;
        Guid fifthTicketId = default;

        using (var factory = CreateFactory(scope, clock, random))
        {
            var services = factory.Services;
            var catalog = services.GetRequiredService<RecoveredEventCatalog>();
            var group = Assert.Single(catalog.Groups, group => group.EventGroupId == EventGroupId);
            Assert.Equal(StageIds, group.Stages.Select(stage => stage.StageId));
            var deploymentId = await PublishAtActivityStartAsync(services, group, clock.GetUtcNow());
            var phase = await services.GetRequiredService<EventCompatibilityTimeResolver>()
                .ResolveAsync(CancellationToken.None);
            Assert.Equal(MasterTime(group.RootEvent.Window.Start).DateTime, phase.HistoricalPhaseTime.DateTime);
            var settlement = services.GetRequiredService<IBattleSettlementStore>();
            Assert.IsType<PostgresBattleSettlementStore>(settlement);
            Assert.Same(settlement, services.GetRequiredService<IStageProgressReader>());

            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await PreparePlayerAsync(services, scope, session, clock.GetUtcNow());
            await AssertStageAvailabilityAsync(protocol, session, prefix, clearedVeryHardCount: 0);

            for (var stageId = FirstVeryHardStageId; stageId <= FifthVeryHardStageId; stageId++)
            {
                var stage = Assert.Single(group.Stages, stage => stage.StageId == stageId);
                // The future stage is in the published phase, but its actual
                // prerequisite battle has not cleared. Rejection must be inert.
                if (stageId < FifthVeryHardStageId)
                {
                    var lockedBefore = await ReadStateAsync(services, scope, userId, stageId + 1);
                    AssertError(await Post(protocol, session, prefix, "/quest/battle_start",
                        StartBody(session, stageId + 1)), "battle_start_stage_locked");
                    Assert.Equal(lockedBefore, await ReadStateAsync(services, scope, userId, stageId + 1));
                }

                await scope.RefillStaminaAsync(userId);
                var pointsBefore = await settlement.GetEventProgressAsync(userId, EventGroupId, CancellationToken.None);
                var start = await Post(protocol, session, prefix, "/quest/battle_start", StartBody(session, stageId));
                AssertSuccess(start);
                var ticket = await settlement.GetTicketAsync(userId, session.SessionId, clock.GetUtcNow(), CancellationToken.None);
                Assert.NotNull(ticket);
                Assert.Equal(stageId, ticket!.StageId);
                Assert.Equal(EventGroupId, ticket.EventGroupId);
                Assert.Equal(stage.Cost, ticket.StaminaCost);
                var combat = Assert.IsType<EventBattleCombatSnapshot>(ticket.EventCombatSnapshot);
                Assert.Equal(deploymentId, combat.ActivityDeploymentId);
                Assert.Equal(stage.EnemyDeck.EnemyDeckId, combat.EnemyDeckId);
                Assert.Equal(stage.EnemyDeck.Slots.Select(slot => (slot.Slot, slot.EnemyId)),
                    combat.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)));
                Assert.NotNull(ticket.DropSnapshot);
                Assert.True(EventBattleDropSnapshotPolicy.IsComplete(ticket.DropSnapshot!, stageId,
                    services.GetRequiredService<EventBattleDropCatalog>()));

                var finishBody = FinishBody(session, stage);
                if (stageId == FifthVeryHardStageId)
                {
                    Assert.Equal(new BattleStageRewardSnapshot(126, 1000, 126, 10), ticket.RewardSnapshot);
                    Assert.Equal(102, ticket.EventPointDelta);
                    Assert.Equal(102, combat.BaseEventPoint);
                    Assert.Equal(0, combat.BonusEventPoint);
                    Assert.Equal(new[] { 1, 2, 3, 4, 6 }, combat.EnemySlots.Where(slot => slot.EnemyId != 0).Select(slot => slot.Position));
                    frozenDrop = JsonSerializer.Serialize(ticket.DropSnapshot);
                    frozenCombat = JsonSerializer.Serialize(combat);
                    fifthTicketId = ticket.TicketId;
                    fifthFinish = finishBody;
                    // Finishing/replaying must use the already frozen draw.
                    random.RejectRolls = true;
                }

                var finish = await Post(protocol, session, prefix, "/quest/battle_finish", finishBody);
                AssertSuccess(finish);
                var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
                Assert.Equal("1", body["is_first_clear"]!.GetValue<string>());
                Assert.Equal(new[] { "50", "50", "50" }, body["stage_mission_statuses"]!.AsArray()
                    .Select(value => value!.GetValue<string>()));
                Assert.Equal(stageId < FifthVeryHardStageId ? new[] { (stageId + 1).ToString(CultureInfo.InvariantCulture) } : [],
                    body["released_stage_ids"]!.AsArray().Select(value => value!.GetValue<string>()));
                Assert.Equal(new BattleStageProgressState(stageId, 1, 7),
                    await settlement.GetStageProgressAsync(userId, stageId, CancellationToken.None));
                var pointsAfter = await settlement.GetEventProgressAsync(userId, EventGroupId, CancellationToken.None);
                Assert.NotNull(pointsAfter);
                Assert.Equal((pointsBefore?.EventPoint ?? 0) + ticket.EventPointDelta, pointsAfter!.EventPoint);
                Assert.Equal((pointsBefore?.TotalEventPoint ?? 0) + ticket.EventPointDelta, pointsAfter.TotalEventPoint);
                await AssertStageAvailabilityAsync(protocol, session, prefix, stageId - FirstVeryHardStageId + 1);

                if (stageId == FifthVeryHardStageId)
                {
                    Assert.Equal("1126", body["reward"]!["user_exp"]!.GetValue<string>());
                    Assert.Equal("126", body["reward"]!["unit_exp"]!.GetValue<string>());
                    Assert.Equal("10", body["reward"]!["skill_point"]!.GetValue<string>());
                    Assert.Equal("102", body["extends_rewards"]!["event_point"]!["stage_reward"]!.GetValue<string>());
                    fifthResponse = body.ToJsonString();
                    afterFifth = await ReadStateAsync(services, scope, userId, FifthVeryHardStageId);
                    await AssertFifthTicketAsync(settlement, userId, session, clock, fifthTicketId,
                        frozenDrop, frozenCombat, fifthResponse);
                    var replay = await Post(protocol, session, prefix, "/quest/battle_finish", fifthFinish);
                    AssertSuccess(replay);
                    Assert.Equal(fifthResponse, protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
                    Assert.Equal(afterFifth, await ReadStateAsync(services, scope, userId, FifthVeryHardStageId));
                }
            }

            Assert.Equal(5, await scope.CountAsync("SELECT count(*) FROM battle_tickets WHERE user_id=@user_id AND state='completed';", userId));
            Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM event_point_ledger WHERE user_id=@user_id AND stage_id=5015112;", userId));
        }

        string skipResponse;
        SingleVeryHardState afterSkip;
        const string skipOperation = "single-vh-vh5-skip-once";
        using (var rebuilt = CreateFactory(scope, clock, random))
        {
            using var client = rebuilt.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var services = rebuilt.Services;
            var settlement = services.GetRequiredService<IBattleSettlementStore>();
            await AssertFifthTicketAsync(settlement, userId, session, clock, fifthTicketId,
                frozenDrop, frozenCombat, fifthResponse);
            Assert.Equal(afterFifth, await ReadStateAsync(services, scope, userId, FifthVeryHardStageId));
            var replay = await Post(protocol, session, prefix, "/quest/battle_finish", fifthFinish);
            AssertSuccess(replay);
            Assert.Equal(fifthResponse, protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            Assert.Equal(afterFifth, await ReadStateAsync(services, scope, userId, FifthVeryHardStageId));

            await GrantSkipTicketAsync(services, userId, clock.GetUtcNow());
            await scope.RefillStaminaAsync(userId);
            var beforeSkip = await ReadStateAsync(services, scope, userId, FifthVeryHardStageId);
            var ticketBalance = (await settlement.GetAssetsAsync(userId, CancellationToken.None)).Items
                .Single(item => item.ItemId == OrdinaryBattleSkipPolicy.SkipTicketItemId).Amount;
            random.RejectRolls = false;
            var skipped = await Post(protocol, session, prefix, "/quest/battle_skip", SkipBody(), skipOperation);
            AssertSuccess(skipped);
            var skippedBody = protocol.DecryptResponseBody(skipped, session.CryptoKey);
            Assert.Equal("126", skippedBody["reward"]!["user_exp"]!.GetValue<string>());
            Assert.Equal("126", skippedBody["reward"]!["unit_exp"]!.GetValue<string>());
            Assert.Equal("102", skippedBody["extends_rewards"]!["event_point"]!["stage_reward"]!.GetValue<string>());
            skipResponse = skippedBody.ToJsonString();
            afterSkip = await ReadStateAsync(services, scope, userId, FifthVeryHardStageId);
            Assert.Equal(new BattleStageProgressState(FifthVeryHardStageId, 2, 7), afterSkip.Progress);
            Assert.Equal(beforeSkip.Stamina.CurrentStamina - 21, afterSkip.Stamina.CurrentStamina);
            Assert.Equal(beforeSkip.EventProgress!.EventPoint + 102, afterSkip.EventProgress!.EventPoint);
            Assert.Equal(ticketBalance - 1, (await settlement.GetAssetsAsync(userId, CancellationToken.None)).Items
                .SingleOrDefault(item => item.ItemId == OrdinaryBattleSkipPolicy.SkipTicketItemId)?.Amount ?? 0);
            random.RejectRolls = true;
            var skipReplay = await Post(protocol, session, prefix, "/quest/battle_skip", SkipBody(), skipOperation);
            AssertSuccess(skipReplay);
            Assert.Equal(skipResponse, protocol.DecryptResponseBody(skipReplay, session.CryptoKey).ToJsonString());
            Assert.Equal(afterSkip, await ReadStateAsync(services, scope, userId, FifthVeryHardStageId));
        }

        using var finalFactory = CreateFactory(scope, clock, random);
        using var finalClient = finalFactory.CreateClient();
        var finalProtocol = new ProtocolTestClient(finalClient);
        var durableSkipReplay = await Post(finalProtocol, session, prefix, "/quest/battle_skip", SkipBody(), skipOperation);
        AssertSuccess(durableSkipReplay);
        Assert.Equal(skipResponse, finalProtocol.DecryptResponseBody(durableSkipReplay, session.CryptoKey).ToJsonString());
        Assert.Equal(afterSkip, await ReadStateAsync(finalFactory.Services, scope, userId, FifthVeryHardStageId));
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM ordinary_battle_skip_operations WHERE user_id=@user_id;", userId));
        Assert.Equal(1, await scope.CountAsync("SELECT count(*) FROM ordinary_battle_skip_runs r JOIN ordinary_battle_skip_operations o USING(operation_id) WHERE o.user_id=@user_id;", userId));
        Assert.Equal(2, await scope.CountAsync("SELECT count(*) FROM event_point_ledger WHERE user_id=@user_id AND stage_id=5015112;", userId));
        Assert.Equal(6, await scope.CountAsync("SELECT count(*) FROM battle_tickets WHERE user_id=@user_id AND state='completed';", userId));
    }

    private static WebApplicationFactory<Program> CreateFactory(BattleScope scope, TimeProvider clock,
        IEventBattleDropRandomSource random) => scope.CreateLaunchFactory(EventGroupId, EventTopGroupId, StageIds)
        .WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.UseSetting("Quest:EnableBattleSkip", "true");
            builder.UseSetting("Story:EnableEventStoryArchive", "false");
            builder.UseSetting("Story:EnableDirectEventStoryArchiveViewing", "false");
            builder.UseSetting("Story:EnableAllEventStoryArchiveViewing", "false");
            builder.UseSetting("Story:EnableEventStoryArchiveBattles", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton(clock);
                services.RemoveAll<IEventBattleDropRandomSource>();
                services.AddSingleton(random);
            });
        });

    private static async Task<Guid> PublishAtActivityStartAsync(IServiceProvider services,
        RecoveredEventGroup group, DateTimeOffset now)
    {
        var releases = services.GetRequiredService<IEventReleaseStore>();
        Assert.Equal("Postgres", releases.ProviderName);
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(EventGroupId, now.AddMinutes(-10),
            CancellationToken.None, publishedStageIds: StageIds,
            publishedExhibitionStageIds: group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToArray(),
            publishedEpisodeIds: group.Episodes.Select(episode => episode.EpisodeId).ToArray());
        // Keep the original Master dates intact and preserve their duration.
        // The production compatibility resolver maps this deployment start to
        // the original group-13 historical phase.
        var duration = MasterTime(group.RootEvent.Window.End) - MasterTime(group.RootEvent.Window.Start);
        var deployment = await releases.PublishAsync(revision.RevisionId, now, now.Add(duration),
            now, CancellationToken.None);
        await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "single-vh-vh5-protocol", revision.RevisionId.ToString("D"), now.AddMinutes(-5), CancellationToken.None,
            rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var active = await services.GetRequiredService<EventReleaseProjectionService>().GetActiveAsync(CancellationToken.None);
        Assert.NotNull(active);
        Assert.Equal(deployment.DeploymentId, active!.DeploymentId);
        Assert.Equal(EventUnlockPolicy.Prerequisites, active.UnlockPolicy);
        return deployment.DeploymentId;
    }

    private static async Task PreparePlayerAsync(IServiceProvider services, BattleScope scope,
        SessionCredentials session, DateTimeOffset now)
    {
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(userId, session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint, CancellationToken.None));
        await scope.GrantUnitsAsync(userId, 801, 1001);
        Assert.NotNull(await players.ReplaceNormalDecksAsync(userId, session.AccessToken, session.SessionId,
            [new PlayerDeckRecord(1, Deck.Select(unit => new PlayerDeckPositionRecord(unit.Position, unit.UnitId)).ToArray())],
            CancellationToken.None));
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_stage_progress
                (user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at,updated_at)
            SELECT @user_id,stage_id,1,TRUE,7,@now,@now,@now
            FROM generate_series(5015101,5015107) AS stage_id;
            """, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("now", now);
        Assert.Equal(7, await command.ExecuteNonQueryAsync());
    }

    private static async Task AssertStageAvailabilityAsync(ProtocolTestClient protocol, SessionCredentials session,
        string prefix, int clearedVeryHardCount)
    {
        var top = await Post(protocol, session, prefix, "/event/top",
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["event_top_group_id"] = EventTopGroupId
            });
        AssertSuccess(top);
        var stages = protocol.DecryptResponseBody(top, session.CryptoKey)["user_stages"]!.AsArray();
        var lastOpenedStage = Math.Min(FifthVeryHardStageId, FirstVeryHardStageId + clearedVeryHardCount);
        Assert.Equal(StageIds.Where(stageId => stageId <= lastOpenedStage),
            stages.Select(stage => int.Parse(stage!["stage_id"]!.GetValue<string>(),
            CultureInfo.InvariantCulture)).Order());
        for (var stageId = FirstVeryHardStageId; stageId <= lastOpenedStage; stageId++)
        {
            var row = Assert.Single(stages, stage => stage!["stage_id"]!.GetValue<string>() ==
                stageId.ToString(CultureInfo.InvariantCulture))!;
            Assert.Equal("1", row["is_opened"]!.GetValue<string>());
            Assert.Equal(stageId < FirstVeryHardStageId + clearedVeryHardCount ? "1" : "0",
                row["is_cleared"]!.GetValue<string>());
        }
    }

    private static async Task AssertFifthTicketAsync(IBattleSettlementStore settlement, long userId,
        SessionCredentials session, TimeProvider clock, Guid ticketId, string drop, string combat, string response)
    {
        var ticket = await settlement.GetTicketAsync(userId, session.SessionId, clock.GetUtcNow(), CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.Equal(ticketId, ticket!.TicketId);
        Assert.True(ticket.IsCompleted);
        Assert.Equal(drop, JsonSerializer.Serialize(ticket.DropSnapshot));
        Assert.Equal(combat, JsonSerializer.Serialize(ticket.EventCombatSnapshot));
        var storedBody = JsonNode.Parse(ticket.StoredResponseJson!)!.AsObject();
        var publicBody = JsonNode.Parse(response)!.AsObject();
        // The protocol executor adds this current-publication projection after
        // the settlement store has frozen the actual battle response.
        if (!storedBody.ContainsKey("opened_event_ids")) publicBody.Remove("opened_event_ids");
        Assert.True(JsonNode.DeepEquals(publicBody, storedBody));
    }

    private static async Task<SingleVeryHardState> ReadStateAsync(IServiceProvider services, BattleScope scope, long userId, int stageId)
    {
        var settlement = services.GetRequiredService<IBattleSettlementStore>();
        var player = (await services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(userId, CancellationToken.None))!;
        var assets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        return new SingleVeryHardState(await settlement.GetStageProgressAsync(userId, stageId, CancellationToken.None),
            await settlement.GetStaminaAsync(userId, CancellationToken.None),
            JsonSerializer.Serialize(assets with { Items = assets.Items.OrderBy(item => item.ItemId).ToArray() }),
            player.UserRank, player.UserExp, player.Units.Sum(unit => (long)unit.Exp),
            await settlement.GetEventProgressAsync(userId, EventGroupId, CancellationToken.None),
            await scope.ReadSettlementCountsAsync(userId));
    }

    private static async Task GrantSkipTicketAsync(IServiceProvider services, long userId, DateTimeOffset now)
    {
        const string operation = "single-vh-vh5-skip-ticket-seed";
        var result = await services.GetRequiredService<IPlayerAssetTransactionStore>().TransactAsync(
            new PlayerAssetTransactionCommand(userId, operation, operation, "single-vh_protocol_test_seed", 1,
                [new PlayerAssetMutation(OrdinaryBattleSkipPolicy.SkipTicketAssortmentType,
                    OrdinaryBattleSkipPolicy.SkipTicketItemId, 1)], "{}", now), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SessionCredentials session,
        string prefix, string route, JsonObject body, string? operationId = null) =>
        protocol.PostEncryptedAsync(prefix + route, session.CryptoKey, body, session.UserId,
            session.AccessToken, session.SessionId, operationId: operationId);

    private static JsonObject StartBody(SessionCredentials session, int stageId) => new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture), ["uuid"] = session.DeviceUuid,
        ["stage_id"] = stageId, ["prologue_unit_id"] = 101,
        ["deck"] = new JsonArray(Deck.Select(unit => (JsonNode)new JsonObject
        {
            ["pos"] = unit.Position, ["unit_id"] = unit.UnitId, ["mercenary"] = null,
            ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot => (JsonNode)new JsonObject
                { ["slot"] = slot, ["auth_id"] = 0 }).ToArray())
        }).ToArray())
    };

    private static JsonObject FinishBody(SessionCredentials session, RecoveredEventStage stage) => new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture), ["uuid"] = session.DeviceUuid,
        ["battle_result_type"] = 1, ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
        ["units"] = new JsonArray(Deck.Select(unit => (JsonNode)new JsonObject
            { ["unit_id"] = unit.UnitId, ["pos"] = unit.Position, ["hp"] = 1, ["life"] = 0 }).ToArray()),
        ["enemies"] = new JsonArray(stage.EnemyDeck.Slots.Where(slot => slot.EnemyId != 0)
            .Select(slot => (JsonNode)new JsonObject { ["pos"] = slot.Slot, ["hp"] = 0 }).ToArray()),
        ["summoned_units"] = new JsonArray()
    };

    private static JsonObject SkipBody() => new() { ["stage_id"] = FifthVeryHardStageId, ["deck_id"] = 1, ["skip_num"] = 1 };
    private static DateTimeOffset MasterTime(string value) => new(DateTime.ParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), TimeSpan.FromHours(9));
    private static void AssertSuccess(ProtocolHttpResponse response) =>
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
    private static void AssertError(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private sealed record SingleVeryHardState(BattleStageProgressState? Progress, BattleStaminaState Stamina,
        string Assets, int Rank, long Experience, long UnitExperience, PlayerEventProgressState? EventProgress,
        EventStageBattlePostgresIntegrationTests.SettlementCounts Counts);

    private sealed class FrozenClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ControlledEventDropRandom : IEventBattleDropRandomSource
    {
        public bool RejectRolls { get; set; }
        public int GetInt32(int exclusiveUpperBound) => RejectRolls
            ? throw new InvalidOperationException("A completed SingleVeryHard ticket or skip must replay its frozen draw.")
            : 0;
    }
}
