using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionBattleEquipmentTests
{
    [Theory]
    [InlineData("/api", false, false)]
    [InlineData("/api0000", false, false)]
    [InlineData("/api", false, true)]
    [InlineData("/api0000", false, true)]
    [InlineData("/api", true, false)]
    [InlineData("/api0000", true, false)]
    [InlineData("/api", true, true)]
    [InlineData("/api0000", true, true)]
    public async Task ExpeditionMirrorsRemainPlayableAndBorrowableWithoutChangingFrozenRuns(
        string prefix, bool ownMirrorInExpedition, bool claimable)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder => Configure(builder, clock));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ownMirror = (await scope.SeedAsync(borrower.Id))[0];
        var supportMirror = (await scope.SeedAsync(owner.Id))[0];

        await Dispatch(owner, 201, supportMirror);
        if (ownMirrorInExpedition) await Dispatch(borrower, 101, ownMirror);
        if (claimable) clock.Now += TimeSpan.FromHours(3);
        await Ok(owner, "expedition/list", new());
        if (ownMirrorInExpedition) await Ok(borrower, "expedition/list", new());
        var ownerBefore = await FrozenRun(owner);
        var borrowerBefore = ownMirrorInExpedition ? await FrozenRun(borrower) : null;
        Assert.Equal(claimable ? 50 : 30, await scope.ScalarAsync(
            "SELECT status FROM player_expeditions WHERE user_id=@user_id AND deck_id=3;", owner.Id));

        var supportStore = factory.Services.GetRequiredService<IMercenarySupportStore>();
        MercenarySupportSelection[] selections = [new(1, 201, [new(1, supportMirror)])];
        var saved = await supportStore.SaveAsync(new(owner.StoreSession, selections, "publish-during-expedition",
            MercenarySupportPolicy.Fingerprint(selections), clock.Now),
            rows => MercenarySupportFlowService.BuildResponse(owner.Id, rows, true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, saved.Status);
        var support = Assert.Single((await supportStore.ReadAsync(owner.StoreSession, CancellationToken.None))!);
        var directory = await Ok(borrower, "friend/mercenary_list", new());
        Assert.Contains(directory["friend_datas"]!.AsArray(), row => row!["user_id"]!.ToString() == owner.UserId);

        var stage = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>().Phases(1)[0].StageIds[0];
        var deck = ExpeditionDeckPolicyTests.Deck(1, 101, ownMirror);
        deck.Remove("ruin_id");
        var startBody = new JsonObject
        {
            ["stage_id"] = stage, ["deck"] = deck,
            ["mercenary_use_info"] = new JsonObject
                { ["user_id"] = owner.Id, ["mercenary_id"] = 1, ["auth_id"] = support.AuthId, ["pos"] = 2 },
            ["mercenary_info"] = new JsonObject { ["unit_id"] = 201 }
        };
        var started = await Ok(borrower, "totalwar/battle_start", startBody, "start-with-expedition-mirrors");
        Assert.True(JsonNode.DeepEquals(started,
            await Ok(borrower, "totalwar/battle_start", startBody, "start-with-expedition-mirrors")));
        var score = new JsonObject { ["chunk_36_25"] = 0L, ["chunk_24_13"] = 0L, ["chunk_12_1"] = 15000000L };
        var finished = await Ok(borrower, "totalwar/battle_finish", new()
        {
            ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage, ["boss_level"] = 1,
            ["score"] = score.DeepClone(), ["in_battle_detail"] = new JsonObject
                { ["score"] = score, ["boss_level"] = 1, ["used_cost"] = 0, ["remaining_time_limit"] = 0, ["mvp_unit_id"] = 201 }
        });
        var frozenDeck = finished["user_totalwar_stage_deck_info"]!["deck"]!;
        var guest = Assert.Single(frozenDeck["positions"]!.AsArray(), p => p!["mercenary"] is not null)!["mercenary"]!;
        Assert.Equal("201", guest["mercenary_info"]!["unit_id"]!.ToString());
        Assert.Equal("11001", guest["mercenary_info"]!["equipments"]![0]!["equipment_id"]!.ToString());
        Assert.Equal(ownerBefore, await FrozenRun(owner));
        if (ownMirrorInExpedition) Assert.Equal(borrowerBefore, await FrozenRun(borrower));

        using var rebuilt = scope.Factory(builder => Configure(builder, clock));
        var reloadedProtocol = new ProtocolTestClient(rebuilt.CreateClient());
        var reloaded = await MercenarySupportTestScope.LoginAsync(reloadedProtocol, prefix, borrower.Uuid);
        var top = PostgresEquipmentUsageLifecycleTests.Ok(reloadedProtocol, reloaded,
            await PostgresEquipmentUsageLifecycleTests.Post(reloadedProtocol, prefix, reloaded, "totalwar/top", new()));
        Assert.True(JsonNode.DeepEquals(frozenDeck, Assert.Single(top["user_totalwar_stage_deck_infos"]!.AsArray())!["deck"]));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", borrower.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));

        if (!claimable) clock.Now += TimeSpan.FromHours(3);
        var finishBody = new JsonObject { ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(owner.Id) };
        var claimed = await Ok(owner, "expedition/finish", finishBody, "claim-owner-expedition");
        Assert.True(JsonNode.DeepEquals(claimed, await Ok(owner, "expedition/finish", finishBody, "claim-owner-expedition")));
        Assert.Equal(60, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND deck_id=3;", owner.Id));
        Assert.Equal(ownerBefore, await FrozenRun(owner));

        async Task Dispatch(SupportTestSession player, int unit, int mirror) =>
            await Ok(player, "expedition/accept", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(player.Id), ["deck_id"] = 3,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, unit, mirror))
            });

        async Task<JsonObject> Ok(SupportTestSession player, string route, JsonObject body, string? operation = null)
        {
            var response = await PostgresEquipmentUsageLifecycleTests.Post(protocol, prefix, player, route, body, operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, player.Key);
        }

        async Task<string> FrozenRun(SupportTestSession player)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT deck_json::text FROM player_expeditions WHERE user_id=@user AND deck_id=3;", connection);
            command.Parameters.AddWithValue("user", player.Id);
            return Assert.IsType<string>(await command.ExecuteScalarAsync());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ActiveBattleStillBlocksMirrorEvenWhenItIsAlsoInExpedition(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder => Configure(builder, clock));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var player = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var mirror = (await scope.SeedAsync(player.Id))[0];
        var dispatched = await PostgresEquipmentUsageLifecycleTests.Post(protocol, prefix, player, "expedition/accept", new()
        {
            ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(player.Id), ["deck_id"] = 3,
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, 201, mirror))
        });
        Assert.Equal(HttpStatusCode.OK, dispatched.StatusCode);
        var master = factory.Services.GetRequiredService<EquipmentCatalogService>().FindBattleMasterItem(11001)!;
        BattleDeckPositionSnapshot[] ordinaryDeck = [new(1, 101)
        {
            Equipments = [new(1, mirror)
            {
                EquipmentId = 11001, Level = 1, MasterRevision = master.MasterRevision,
                BasicMaxHp = master.BasicMaxHp, BasicAttack = master.BasicAttack,
                GrowthMaxHp = master.GrowthMaxHp, GrowthAttack = master.GrowthAttack,
                SkillIds = master.SkillIds.ToArray()
            }]
        }];
        var ordinary = await factory.Services.GetRequiredService<PostgresBattleSettlementStore>().StartAsync(
            player.Id, player.SessionId, FirstNormalStageSettlementPolicy.StageId, ordinaryDeck,
            "ordinary-during-expedition", clock.Now, CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, ordinary.Status);
        var stage = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>().Phases(1)[0].StageIds[0];
        var deck = ExpeditionDeckPolicyTests.Deck(1, 101, mirror);
        deck.Remove("ruin_id");
        var request = new JsonObject { ["stage_id"] = stage, ["deck"] = deck };
        var blocked = await PostgresEquipmentUsageLifecycleTests.Post(protocol, prefix, player, "totalwar/battle_start", request);
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("equipment_in_use", blocked.Envelope["error"]!["code"]!.ToString());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.Id));
        await scope.ExecuteAsync("UPDATE battle_tickets SET state='expired',expired_at=NOW() WHERE user_id=@user_id;", player.Id);
        var allowed = await PostgresEquipmentUsageLifecycleTests.Post(protocol, prefix, player, "totalwar/battle_start", request);
        Assert.True(allowed.StatusCode == HttpStatusCode.OK, allowed.Envelope["error"]?.ToJsonString());
        Assert.Equal(30, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND deck_id=3;", player.Id));
    }

    private static void Configure(IWebHostBuilder builder, Clock clock)
    {
        PostgresEquipmentUsageLifecycleTests.EnableExpeditions(builder);
        builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
        builder.UseSetting("GameplayPublication:EnforceWindow", "true");
        builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
        builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
        builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
        builder.UseSetting("GameplayPublication:TotalWarId", "1");
        builder.UseSetting("Mercenary:EnableDailyBorrowLimit", "false");
        builder.ConfigureServices(services => { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock); });
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 1, 1, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
