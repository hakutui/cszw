using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRescueConquestFlowTests
{
    [Fact]
    public async Task RescueAndConquestCompleteWithDurableReplaySafeRewards()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var connectionString = scope.ConnectionString;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:LostFlag"] = connectionString,
                ["Storage:Provider"] = "Postgres"
            })
            .Build();

        const long requester = 1001;
        const long helper = 1002;
        await SeedPlayerAsync(connectionString, requester, "token-1001", "session-1001", "device-1001");
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,101); " +
            "INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1); " +
            "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101);", requester);
        await SeedPlayerAsync(connectionString, helper, "token-1002", "session-1002", "device-1002");

        var rescue = new RescueFlowService(configuration);
        var requesterSession = new FriendSession(requester, "token-1001", "session-1001", "device-1001");
        var helperSession = new FriendSession(helper, "token-1002", "session-1002", "device-1002");
        var now = DateTimeOffset.UtcNow;
        var posted = await rescue.ExecuteAsync(
            requesterSession,
            "post_request",
            new JsonObject
            {
                ["target_event_id"] = 1,
                ["target_battle_category"] = 1,
                ["target_battle_id"] = 2001,
                ["target_battle_level"] = 3,
                ["rescue_battle_type"] = 1
            },
            "rescue-post-1", now, CancellationToken.None);
        var authId = posted["auth_id"]!.GetValue<string>();

        await rescue.ExecuteAsync(helperSession, "accept",
            new JsonObject { ["request_auth_id"] = int.Parse(authId), ["request_user_id"] = requester },
            "rescue-accept-1", now, CancellationToken.None);
        await rescue.ExecuteAsync(helperSession, "save_decks",
            new JsonObject { ["request_auth_id"] = int.Parse(authId), ["user_decks"] = NativeDecks((1, 101, 0)) },
            "rescue-save-decks-1", now, CancellationToken.None);
        var startBody = new JsonObject { ["request_auth_id"] = int.Parse(authId), ["request_user_id"] = requester };
        var starts = await Task.WhenAll(
            rescue.ExecuteAsync(helperSession, "battle_start", startBody,
                null, now, CancellationToken.None),
            rescue.ExecuteAsync(helperSession, "battle_start", startBody,
                null, now, CancellationToken.None));
        Assert.Equal(starts[0].ToJsonString(), starts[1].ToJsonString());

        var finishBody = new JsonObject { ["request_auth_id"] = int.Parse(authId), ["battle_result_type"] = 1 };
        var finishes = await Task.WhenAll(
            rescue.ExecuteAsync(helperSession, "battle_finish", finishBody,
                null, now, CancellationToken.None),
            rescue.ExecuteAsync(helperSession, "battle_finish", finishBody,
                null, now, CancellationToken.None));
        Assert.Equal(finishes[0].ToJsonString(), finishes[1].ToJsonString());
        var committed = await rescue.ExecuteAsync(helperSession, "commit_rescue_result",
            new JsonObject { ["auth_id"] = authId }, null, now, CancellationToken.None);
        var replay = await rescue.ExecuteAsync(helperSession, "commit_rescue_result",
            new JsonObject { ["auth_id"] = authId }, null, now, CancellationToken.None);
        Assert.Equal("1", committed["reward_committed"]!.GetValue<string>());
        Assert.Equal(committed.ToJsonString(), replay.ToJsonString());

        using var services = new ServiceCollection()
            .AddSingleton(new PostgresPlayerAssetStore(configuration))
            .BuildServiceProvider();
        var conquest = new ConquestFlowService(configuration, services);
        var order = await conquest.ExecuteAsync(requesterSession, "temporary_order_request",
            new JsonObject { ["target_user_id"] = helper, ["target_stage_id"] = 301, ["order_type"] = 1 },
            "conquest-create-1", now, CancellationToken.None);
        var orderId = order["order_id"]!.GetValue<string>();
        var conquestAuthId = order["auth_id"]!.GetValue<string>();
        var received = await conquest.ExecuteAsync(helperSession, "conquest_orders_received", new JsonObject(), null, now, CancellationToken.None);
        Assert.Equal(conquestAuthId, received["conquest_orders"]!.AsArray()[0]!["auth_id"]!.GetValue<string>());
        var locked = await conquest.ExecuteAsync(helperSession, "temporary_order_request",
            new JsonObject { ["auth_id"] = conquestAuthId }, "conquest-lock-1", now, CancellationToken.None);
        Assert.Equal("1", locked["conquest"]!["status"]!.GetValue<string>());
        var finished = await conquest.ExecuteAsync(helperSession, "conquest_finish",
            new JsonObject { ["auth_id"] = conquestAuthId, ["battle_result_type"] = 1 }, "conquest-finish-1", now, CancellationToken.None);
        var finishedReplay = await conquest.ExecuteAsync(helperSession, "conquest_finish",
            new JsonObject { ["auth_id"] = conquestAuthId, ["battle_result_type"] = 1 }, "conquest-finish-1", now, CancellationToken.None);
        Assert.Equal("1", finished["reward_conquest_point"]!.GetValue<string>());
        Assert.Null(finished["conquest_request_id"]);
        Assert.Equal("0", finished["add_drop_count"]!.GetValue<string>());
        Assert.Equal(finished.ToJsonString(), finishedReplay.ToJsonString());
        var listedAfterFinish = await conquest.ExecuteAsync(
            requesterSession, "conquest_request_list", new JsonObject(), null, now, CancellationToken.None);
        Assert.All(new[] { 1, 2, 3, 4 }, type =>
            Assert.Empty(listedAfterFinish["conquests"]!["conquest_request_type_" + type]!.AsArray()));

        await using (var connection = new NpgsqlConnection(connectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT (SELECT rescue_point FROM player_rescue_profiles WHERE user_id=1002), (SELECT amount FROM player_asset_balances WHERE user_id=1002 AND assortment_type=5000 AND asset_id=0);",
                connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(100L, reader.GetInt64(0));
            Assert.Equal(1L, reader.GetInt64(1));
        }
    }

    [Fact]
    public async Task RaidAndTotalWarPersistSnapshotsRewardsAndReplayAcrossRebuild()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var connectionString = scope.ConnectionString;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:LostFlag"] = connectionString, ["Storage:Provider"] = "Postgres",
            ["GameplayPublication:RaidId"] = "17", ["GameplayPublication:TotalWarId"] = "5"
        }).Build();
        const long user = 2001;
        await SeedPlayerAsync(connectionString, user, "token-2001", "session-2001", "device-2001");
        await scope.ExecuteAsync("""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3),(@user_id,301,4,3);
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,100,100,0,NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000941,10,NOW());
            """, user);
        var flow = CreateSpecializedFlow(configuration);
        var player = new FriendSession(user, "token-2001", "session-2001", "device-2001");
        var now = DateTimeOffset.UtcNow;
        var decks = NativeDecks((1, 101, 0), (2, 201, 0), (3, 301, 0));
        var canonicalDecks = DeckFlowService.BuildUserDecks(SpecializedDeckPolicy.Parse(decks));
        JsonObject RaidStart(int phase) => new()
        {
            ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
            ["deck_id"] = phase, ["decks"] = decks.DeepClone()
        };
        JsonObject RaidFinish(int phase, bool won = true) => new()
        {
            ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
            ["boss_info"] = new JsonObject
            {
                ["hp"] = won ? 0 : 1, ["berserk_level"] = 0, ["berserk_gauge"] = 0,
                ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray()
            }
        };
        var raidStarted = await flow.ExecuteAsync(player, "raid_battle_start", RaidStart(1), "raid-start-2001-1", now, CancellationToken.None);
        Assert.Equal("17", raidStarted["user_raid_boss_battle"]!["raid_id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(canonicalDecks, raidStarted["user_raid_boss_battle"]!["temporary_decks"]));
        var raidTopDuringRun = await flow.ExecuteAsync(player, "raid_top", new JsonObject(), null, now, CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(canonicalDecks, raidTopDuringRun["user_raid_boss_battle"]!["temporary_decks"]));
        JsonObject? raidFinished = null;
        for (var phase = 1; phase <= 3; phase++)
        {
            if (phase > 1) await flow.ExecuteAsync(player, "raid_battle_start", RaidStart(phase), "raid-start-2001-" + phase, now, CancellationToken.None);
            raidFinished = await flow.ExecuteAsync(player, "raid_battle_finish", RaidFinish(phase), "raid-finish-2001-" + phase, now, CancellationToken.None);
            var raidReplay = await flow.ExecuteAsync(player, "raid_battle_finish", RaidFinish(phase), "raid-finish-2001-" + phase, now, CancellationToken.None);
            Assert.Equal(raidFinished.ToJsonString(), raidReplay.ToJsonString());
        }
        Assert.Equal("30", raidFinished!["user_raid_boss_battle"]!["status"]!.GetValue<string>());
        Assert.Equal("420", raidFinished["extends_rewards"]!["event_point"]!["base_reward"]!.GetValue<string>());
        await flow.ExecuteAsync(player, "raid_battle_start", RaidStart(1), "raid-start-2001-failed", now, CancellationToken.None);
        var failedRaid = await flow.ExecuteAsync(player, "raid_battle_finish", RaidFinish(1, false), "raid-finish-2001-failed", now, CancellationToken.None);
        Assert.Equal("0", failedRaid["extends_rewards"]!["event_point"]!["base_reward"]!.GetValue<string>());
        await flow.ExecuteAsync(player, "raid_battle_retire", new JsonObject { ["raid_id"] = 17, ["is_use_ticket"] = 0 }, "raid-retire-2001-failed", now, CancellationToken.None);
        Assert.Equal(420L, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=94;", user));
        foreach (var (stage, unit) in new[] { (42, 101), (43, 201) })
        {
            var deck = NativeDecks((1, unit, 0))[0]!.DeepClone();
            var start = new JsonObject { ["totalwar_id"] = 5, ["event_phase"] = 1, ["stage_id"] = stage, ["deck"] = deck };
            var started = await flow.ExecuteAsync(player, "totalwar_battle_start", start, "totalwar-start-2001-" + stage, now, CancellationToken.None);
            Assert.Empty(started);
            var top = await flow.ExecuteAsync(player, "totalwar_top", new JsonObject(), null, now, CancellationToken.None);
            Assert.Equal(stage.ToString(), top["user_totalwar_battle"]!["stage_id"]!.GetValue<string>());
            var canonicalDeck = DeckFlowService.BuildUserDecks(SpecializedDeckPolicy.Parse(new JsonArray(deck.DeepClone())))[0];
            Assert.True(JsonNode.DeepEquals(canonicalDeck, top["user_totalwar_battle"]!["decks"]));
            var finish = new JsonObject
            {
                ["totalwar_id"] = 5, ["event_phase"] = 1, ["stage_id"] = stage, ["boss_level"] = 1,
                ["score"] = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = stage },
                ["in_battle_detail"] = new JsonObject { ["remaining_time_limit"] = 0, ["mvp_unit_id"] = unit }
            };
            var finished = await flow.ExecuteAsync(player, "totalwar_battle_finish", finish, "totalwar-finish-2001-" + stage, now, CancellationToken.None);
            var replay = await flow.ExecuteAsync(player, "totalwar_battle_finish", finish, "totalwar-finish-2001-" + stage, now, CancellationToken.None);
            Assert.Equal(finished.ToJsonString(), replay.ToJsonString());
            Assert.Equal("50", finished["user_totalwar_stage"]!["status"]!.GetValue<string>());
        }
        var commitBody = new JsonObject { ["totalwar_id"] = 5, ["event_phase"] = 1 };
        var committed = await flow.ExecuteAsync(player, "totalwar_commit_score", commitBody, "totalwar-commit-2001", now, CancellationToken.None);
        var rebuilt = CreateSpecializedFlow(configuration);
        var commitReplay = await rebuilt.ExecuteAsync(player, "totalwar_commit_score", commitBody, "totalwar-commit-2001", now, CancellationToken.None);
        Assert.Equal(committed.ToJsonString(), commitReplay.ToJsonString());
        var topAfterRebuild = await rebuilt.ExecuteAsync(player, "totalwar_top", new JsonObject(), null, now, CancellationToken.None);
        Assert.Null(topAfterRebuild["user_totalwar_battle"]);
        Assert.Equal("85", topAfterRebuild["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.GetValue<string>());
        Assert.Equal(2L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NOT NULL;", user));
        Assert.Equal(2L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND (result_json->>'reward_committed')::boolean=TRUE;", user));
        Assert.True(await scope.ScalarAsync("SELECT COALESCE(SUM(delta),0) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind IN ('raid','totalwar');", user) > 0);
    }

    [Fact]
    public async Task RescueAcceptorSnapshotReservesIntegerEquipmentIds()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var connectionString = scope.ConnectionString;
        const long requester = 3001;
        const long helper = 3002;
        await SeedPlayerAsync(connectionString, requester, "token-3001", "session-3001", "device-3001");
        await SeedPlayerAsync(connectionString, helper, "token-3002", "session-3002", "device-3002");
        var requesterSession = new FriendSession(requester, "token-3001", "session-3001", "device-3001");
        var helperSession = new FriendSession(helper, "token-3002", "session-3002", "device-3002");
        var mirrors = await scope.SeedAsync(requester);
        await scope.ExecuteAsync("INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1) ON CONFLICT DO NOTHING; " +
            "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101) " +
            "ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=101;", requester);
        var acceptorDeck = NativeDecks((1, 101, mirrors[0]));
        using var factory = scope.Factory();
        var rescue = factory.Services.GetRequiredService<RescueFlowService>();
        var posted = await rescue.ExecuteAsync(requesterSession, "post_request",
            new JsonObject
            {
                ["target_event_id"] = 1,
                ["target_battle_category"] = 1,
                ["target_battle_id"] = 3001
            }, "rescue-post-3001", DateTimeOffset.UtcNow, CancellationToken.None);
        var authId = posted["auth_id"]!.GetValue<string>();
        await rescue.ExecuteAsync(helperSession, "accept",
            new JsonObject { ["request_auth_id"] = int.Parse(authId), ["request_user_id"] = requester },
            "rescue-accept-3001", DateTimeOffset.UtcNow, CancellationToken.None);
        await rescue.ExecuteAsync(helperSession, "save_decks",
            new JsonObject { ["request_auth_id"] = int.Parse(authId), ["user_decks"] = acceptorDeck.DeepClone() },
            "rescue-save-decks-3001", DateTimeOffset.UtcNow, CancellationToken.None);

        // Borrowed mirrors belong to the requester. Query the acceptor reservation directly
        // so ownership validation in another mode cannot mask integer snapshot IDs.
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET acceptor_snapshot=" +
            "jsonb_set(acceptor_snapshot,'{decks,0,positions,0,equipments,0,auth_id}',to_jsonb(@auth_id)) " +
            "WHERE accepted_user_id=@user_id;", helper, mirrors[0]);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT " + PostgresEquipmentUsageGuard.ExistsFor("@auth_id") + ";", connection);
        command.Parameters.AddWithValue("user_id", helper);
        command.Parameters.AddWithValue("auth_id", mirrors[0]);
        PostgresEquipmentUsageGuard.BindTime(command, DateTimeOffset.UtcNow);
        Assert.True((bool)(await command.ExecuteScalarAsync())!);
    }

    private static SpecializedGameplayFlowService CreateSpecializedFlow(IConfiguration configuration)
    {
        // This fixture tests settlement durability. Disable only random drops in its
        // private catalogs, keeping native fees, phases, growth and event points.
        var raid = JsonNode.Parse(File.ReadAllText(Path.Combine(ServerContentRoot, "Content", RecoveredRaidCatalog.FileName)))!.AsObject();
        foreach (var row in raid["drop_success_groups"]!.AsArray().OfType<JsonObject>().Where(row => row["raid_id"]!.GetValue<string>() == "17"))
            foreach (var key in new[] { "phase_1_pick_num", "phase_2_pick_num", "phase_3_pick_num" })
                row[key] = "0";
        var totalWar = JsonNode.Parse(File.ReadAllText(Path.Combine(ServerContentRoot, "Content", RecoveredTotalWarCatalog.FileName)))!.AsObject();
        foreach (var row in totalWar["stages"]!.AsArray().OfType<JsonObject>().Where(row => row["id"]!.GetValue<string>() is "42" or "43"))
            row["reward_drop_num"] = "0";
        var services = new ServiceCollection()
            .AddSingleton(new PostgresPlayerAssetStore(configuration))
            .AddSingleton(AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot))
            .AddRankingSnapshots(ServerContentRoot)
            .AddSingleton(BattleGrowthCatalog.LoadFromContentRoot(ServerContentRoot))
            .BuildServiceProvider();
        return new SpecializedGameplayFlowService(
            configuration,
            new RecoveredRaidCatalog(raid),
            new RecoveredTotalWarCatalog(totalWar),
            services);
    }

    private static JsonArray NativeDecks(params (int DeckId, int UnitId, int EquipmentAuthId)[] rows) => new(
        rows.Select(row => (JsonNode?)new JsonObject
        {
            ["deck_id"] = row.DeckId, ["ruin_id"] = 0, ["auto_settings"] = null,
            ["positions"] = new JsonArray(new JsonObject
            {
                ["pos"] = 1, ["unit_id"] = row.UnitId,
                ["equipments"] = row.EquipmentAuthId == 0 ? new JsonArray() :
                    new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = row.EquipmentAuthId })
            })
        }).ToArray());

    private static async Task SeedPlayerAsync(string connectionString, long user, string token,
        string sessionId, string device)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created) " +
            "VALUES(@user,@device,@alias,@name,@key,@token,@session,TRUE) ON CONFLICT(user_id) DO UPDATE SET " +
            "device_uuid=EXCLUDED.device_uuid,access_token=EXCLUDED.access_token,session_id=EXCLUDED.session_id,is_created=TRUE;",
            connection);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("device", device);
        command.Parameters.AddWithValue("alias", "alias-" + user);
        command.Parameters.AddWithValue("name", "Specialized " + user);
        command.Parameters.AddWithValue("key", "key-" + user);
        command.Parameters.AddWithValue("token", token);
        command.Parameters.AddWithValue("session", sessionId);
        await command.ExecuteNonQueryAsync();
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        var roots = new List<string> { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        var configuredRoot = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(configuredRoot))
            roots.Insert(0, configuredRoot);

        foreach (var root in roots)
            for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                    return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }
}

[CollectionDefinition("Postgres specialized gameplay", DisableParallelization = true)]
public sealed class PostgresSpecializedGameplayCollection;
