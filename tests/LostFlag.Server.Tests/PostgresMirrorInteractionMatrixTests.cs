using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresEquipmentUsageLifecycleTests;

namespace LostFlag.Server.Tests;

public sealed class PostgresMirrorInteractionMatrixTests
{
    public static IEnumerable<object[]> Sources() =>
        from prefix in new[] { "/api", "/api0000" }
        from source in new[] { "normal", "ruin-reference", "raid", "totalwar", "rescue-requester", "rescue-acceptor" }
        select new object[] { prefix, source };

    [Theory]
    [MemberData(nameof(Sources))]
    public async Task SelectionProjectionMatchesDisposalAndTargetOperations(string prefix, string source)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        var (seed, clear, snapshot, bit) = Fixture(source);
        if (source == "normal")
            Ok(protocol, session, await Post(protocol, prefix, session, "deck/save_decks", new()
            {
                ["user_decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201, ids[0]))
            }));
        await scope.ExecuteAsync(seed, session.Id, ids[0]);
        var frozen = await ReadSnapshot(scope, session.Id, snapshot);
        var before = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        Assert.Equal(bit, Mask(before, ids[0], session.Id));
        var stock = Ok(protocol, session, await Post(protocol, prefix, session, "warehouse/stock_num", new()));
        Assert.Equal(bit, Mask(stock, ids[0], session.Id));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id);
        foreach (var route in new[] { "equipment/enhance", "equipment/extend", "equipment/sale", "warehouse/stock" })
        {
            var request = DisposalRequest(session, route, ids);
            var response = await Post(protocol, prefix, session, route, request, "blocked-" + route.Replace('/', '-'));
            AssertBlocked(response, route);
            Assert.Equal(bit, Mask(protocol.DecryptResponseBody(response, session.Key), ids[0], session.Id));
            AssertBlocked(await Post(protocol, prefix, session, route, request, "blocked-" + route.Replace('/', '-')), route);
        }
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id));
        var after = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        Assert.True(JsonNode.DeepEquals(before["user_equipments"], after["user_equipments"]));
        Assert.Equal(before["user_status"]!["ordinary_coin"]!.ToString(), after["user_status"]!["ordinary_coin"]!.ToString());

        foreach (var locked in new[] { true, false })
        {
            var lockedBody = Ok(protocol, session, await Post(protocol, prefix, session, "equipment/lock",
                new() { ["user_id"] = session.UserId, ["auth_id"] = ids[0], ["is_lock"] = locked ? 1 : 0 }, "lock-" + locked));
            Assert.Equal(locked ? "2" : "1", lockedBody["user_equipment"]!["status"]!.GetValue<string>());
        }
        var target = new JsonObject { ["user_id"] = session.UserId, ["base_auth_id"] = ids[0],
            ["material_auth_ids"] = new JsonArray(ids[2], ids[3]), ["growth_equipment_info"] = new JsonArray() };
        var enhanced = Ok(protocol, session, await Post(protocol, prefix, session, "equipment/enhance", target, "target-enhance"));
        Assert.True(JsonNode.DeepEquals(enhanced, Ok(protocol, session,
            await Post(protocol, prefix, session, "equipment/enhance", target, "target-enhance"))));
        var fresh = await scope.SeedAsync(session.Id);
        target["material_auth_ids"] = new JsonArray(fresh[0], fresh[1]); target["extended_count"] = 1;
        var extended = Ok(protocol, session, await Post(protocol, prefix, session, "equipment/extend", target, "target-extend"));
        Assert.True(JsonNode.DeepEquals(extended, Ok(protocol, session,
            await Post(protocol, prefix, session, "equipment/extend", target, "target-extend"))));
        Assert.Equal(frozen, await ReadSnapshot(scope, session.Id, snapshot));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id " +
            "AND auth_id=@auth_id AND level>1 AND extended_count=1 AND consumed_at IS NULL", session.Id, ids[0]));

        await scope.ExecuteAsync(clear, session.Id, ids[0]);
        Assert.Equal(0, Mask(Ok(protocol, session, await Post(protocol, prefix, session, "warehouse/stock_num", new())), ids[0], session.Id));
        // Failed operation IDs retain their original rejection after release.
        AssertBlocked(await Post(protocol, prefix, session, "warehouse/stock",
            DisposalRequest(session, "warehouse/stock", ids), "blocked-warehouse-stock"), "warehouse/stock");
        Ok(protocol, session, await Post(protocol, prefix, session, "warehouse/stock",
            DisposalRequest(session, "warehouse/stock", ids), "released-stock"));
        Ok(protocol, session, await Post(protocol, prefix, session, "warehouse/take_out",
            new() { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(ids[0]) }, "takeout"));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id " +
            "AND auth_id=@auth_id AND level>1 AND extended_count=1 AND warehouse_id IS NULL", session.Id, ids[0]));
    }

    [Theory]
    [InlineData("raid")]
    [InlineData("totalwar")]
    [InlineData("rescue-requester")]
    [InlineData("rescue-acceptor")]
    public async Task ExpiredSnapshotIsNeitherDisplayedNorReserved(string source)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        var ids = await scope.SeedAsync(session.Id);
        var (seed, _, _, _) = Fixture(source);
        await scope.ExecuteAsync(seed.Replace("NOW()", "(NOW()-INTERVAL '16 minutes')", StringComparison.Ordinal), session.Id, ids[0]);
        Assert.Equal(0, Mask(Ok(protocol, session, await Post(protocol, "/api0000", session, "warehouse/stock_num", new())), ids[0], session.Id));
        Ok(protocol, session, await Post(protocol, "/api0000", session, "equipment/sale",
            DisposalRequest(session, "equipment/sale", ids), "expired-sale"));
    }

    internal static int Mask(JsonObject body, int auth, long user)
    {
        var parts = body["lostflag_equipment_usage"]!.GetValue<string>().Split('|');
        Assert.Equal("v1", parts[0]); Assert.Equal(user.ToString(), parts[1]);
        Assert.True(long.Parse(parts[2]) > 0);
        return parts[3].Split(';', StringSplitOptions.RemoveEmptyEntries).Select(row => row.Split(','))
            .Where(row => int.Parse(row[0]) == auth).Aggregate(0, (mask, row) => mask | int.Parse(row[1]));
    }

    private static async Task<string?> ReadSnapshot(MercenarySupportTestScope scope, long user, string? sql)
    {
        if (sql is null) return null;
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("user_id", user);
        return (string?)await query.ExecuteScalarAsync();
    }

    private static (string Seed, string Clear, string? Snapshot, int Bit) Fixture(string source)
    {
        const string deck = "jsonb_build_array(jsonb_build_object('positions',jsonb_build_array(jsonb_build_object(" +
            "'equipments',jsonb_build_array(jsonb_build_object('auth_id',@auth_id::text))))))";
        if (source == "normal") return (
            "SELECT 1;",
            "DELETE FROM player_deck_position_equipments WHERE user_id=@user_id AND equipment_auth_id=@auth_id;", null, 1);
        if (source == "ruin-reference") return (
            "INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision) " +
            "VALUES(@user_id,3,1,1,'{\"DeckId\":1,\"Positions\":[]}', 'specialized-decks-local/v1'); " +
            "INSERT INTO player_specialized_deck_equipments(user_id,mode,deck_group_id,deck_id,equipment_auth_id) VALUES(@user_id,3,1,1,@auth_id);",
            "DELETE FROM player_specialized_decks WHERE user_id=@user_id AND mode=3;", null, 4);
        if (source == "raid") return (
            "INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,max_phase_no," +
            "remaining_boss_hp,temporary_decks_json,revision,started_at,updated_at) VALUES('" + Guid.NewGuid() +
            "',@user_id,1,1,1,1,1,1," + deck + ",'fixture',NOW(),NOW());",
            "UPDATE player_raid_boss_battles SET completed_at=NOW(),outcome='retired' WHERE user_id=@user_id;",
            "SELECT temporary_decks_json::text FROM player_raid_boss_battles WHERE user_id=@user_id", 128);
        if (source == "totalwar") return (
            "INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,deck_json,started_at,updated_at) " +
            "VALUES('" + Guid.NewGuid() + "',@user_id,1,1,1,1," + deck + ",NOW(),NOW());",
            "UPDATE player_totalwar_battles SET completed_at=NOW(),outcome='retired' WHERE user_id=@user_id;",
            "SELECT deck_json::text FROM player_totalwar_battles WHERE user_id=@user_id", 256);
        var accepted = source == "rescue-acceptor";
        return (
            "INSERT INTO player_rescue_requests(rescue_code,requester_user_id,target_event_id,target_battle_category,target_battle_id," +
            "target_battle_level,status,requester_snapshot,acceptor_snapshot,accepted_user_id,accepted_at,created_at,updated_at) VALUES('" +
            Guid.NewGuid() + "',@user_id,0,1,1,1,2,jsonb_build_object('units','[]'::jsonb,'equipments','[]'::jsonb,'decks'," +
            (accepted ? "'[]'::jsonb" : deck) + ")," +
            (accepted ? "jsonb_build_object('units','[]'::jsonb,'equipments','[]'::jsonb,'decks'," + deck + "),@user_id,NOW()" : "NULL,NULL,NULL") + ",NOW(),NOW());",
            "UPDATE player_rescue_requests SET status=5,completed_at=NOW(),updated_at=NOW() WHERE requester_user_id=@user_id;",
            "SELECT " + (accepted ? "acceptor_snapshot" : "requester_snapshot") + "::text FROM player_rescue_requests WHERE requester_user_id=@user_id",
            accepted ? 1024 : 512);
    }
}
