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

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidPassiveExplorationEquipmentTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PassiveExplorationMirrorCanEnterRaidWithoutChangingFrozenExploration(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder => Configure(builder, clock));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var player = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var mirror = (await scope.SeedAsync(player.Id))[0];
        await SeedExploration(scope, player.Id, mirror);
        var explorationBefore = await Exploration(scope, player.Id);
        // Exploration alone must still reserve the mirror against disposal.
        Assert.True(await IsReserved(scope, player.Id, mirror, clock.Now));

        var started = await PostgresEquipmentUsageLifecycleTests.Post(protocol, prefix, player,
            "raidboss/battle_start", StartBody(mirror), "raid-passive-exploration");
        var body = PostgresEquipmentUsageLifecycleTests.Ok(protocol, player, started);
        Assert.Equal("17", body["user_raid_boss_battle"]!["raid_id"]!.ToString());
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND raid_id=17
              AND status=10 AND temporary_decks_json->0->'positions'->0->'equipments'->0->>'auth_id'=@auth_id::text;
            """, player.Id, mirror));
        Assert.Equal(explorationBefore, await Exploration(scope, player.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ActiveBattleStillBlocksMirrorAlsoFrozenInPassiveExploration(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder => Configure(builder, clock));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var player = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var mirror = (await scope.SeedAsync(player.Id))[0];
        await SeedExploration(scope, player.Id, mirror);
        var explorationBefore = await Exploration(scope, player.Id);
        Assert.True(await IsReserved(scope, player.Id, mirror, clock.Now));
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
            "ordinary-with-passive-exploration", clock.Now, CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, ordinary.Status);
        var ticketsBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id;", player.Id);
        var ledgerBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.Id);
        var transactionsBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id;", player.Id);

        var blocked = await PostgresEquipmentUsageLifecycleTests.Post(protocol, prefix, player,
            "raidboss/battle_start", StartBody(mirror), "raid-active-equipment-blocked");
        Assert.Equal(HttpStatusCode.BadRequest, blocked.StatusCode);
        Assert.Equal("equipment_in_use", blocked.Envelope["error"]!["code"]!.ToString());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.Id));
        Assert.Equal(ticketsBefore, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id;", player.Id));
        Assert.Equal(ledgerBefore, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.Id));
        Assert.Equal(transactionsBefore, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id;", player.Id));
        Assert.Equal(10, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=19000941;", player.Id));
        Assert.Equal(explorationBefore, await Exploration(scope, player.Id));
    }

    private static JsonObject StartBody(int mirror) => new()
    {
        ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = 1,
        ["deck"] = new JsonObject { ["deck_group_id"] = 1, ["deck_id"] = 1 },
        ["decks"] = new JsonArray(new JsonObject
        {
            ["deck_id"] = 1, ["auto_settings"] = null,
            ["positions"] = new JsonArray(new JsonObject
            {
                ["pos"] = 1, ["unit_id"] = 101,
                ["equipments"] = new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = mirror })
            })
        })
    };

    private static Task SeedExploration(MercenarySupportTestScope scope, long user, int mirror) =>
        scope.ExecuteAsync("""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000941,10,NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10;
            INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,
                started_at,completed_at,result_type,start_request,start_response,snapshot,finish_response)
            VALUES('fe000000-0000-0000-0000-000000000001',@user_id,'fixture',1,1,'fixture',
                '2026-10-01','2026-10-01',1,'{}','{}','{}','{}');
            INSERT INTO player_ruin_explorations(user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,
                revision,started_at,end_at,reward_at,deck_json,reward_json)
            VALUES(@user_id,1,'fe000000-0000-0000-0000-000000000002','fe000000-0000-0000-0000-000000000001',1,1,
                'fixture','2026-10-01','2026-12-01','2026-10-01',
                jsonb_build_object('units',jsonb_build_array(jsonb_build_object('unit_id','101',
                    'equipments',jsonb_build_array(jsonb_build_object('slot','1','auth_id',@auth_id::text))))),'[]');
            """, user, mirror);

    private static async Task<string> Exploration(MercenarySupportTestScope scope, long user)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT to_jsonb(exploration)::text FROM player_ruin_explorations exploration WHERE user_id=@user_id;", connection);
        query.Parameters.AddWithValue("user_id", user);
        return (string)(await query.ExecuteScalarAsync())!;
    }

    private static async Task<bool> IsReserved(MercenarySupportTestScope scope, long user, int mirror, DateTimeOffset now)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand($"SELECT {PostgresEquipmentUsageGuard.ExistsForAny()};", connection);
        query.Parameters.AddWithValue("user_id", user);
        query.Parameters.AddWithValue("auth_ids", new long[] { mirror });
        PostgresEquipmentUsageGuard.BindTime(query, now);
        return (bool)(await query.ExecuteScalarAsync())!;
    }

    private static void Configure(IWebHostBuilder builder, Clock clock)
    {
        builder.UseSetting("GameplayPublication:EnforceWindow", "false");
        builder.UseSetting("GameplayPublication:EnableRaid", "true");
        builder.UseSetting("GameplayPublication:RaidId", "17");
        builder.UseSetting("GameplayPublication:EnableRaidMonthlyCalendar", "false");
        builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
        builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
        builder.ConfigureServices(services => { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock); });
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; } = new(2026, 10, 20, 17, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
