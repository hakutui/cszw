using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentUsageLifecycleTests
{
    [Theory]
    [InlineData("/api", "expedition-running")]
    [InlineData("/api0000", "expedition-running")]
    [InlineData("/api", "expedition-claimable")]
    [InlineData("/api0000", "expedition-claimable")]
    [InlineData("/api", "support")]
    [InlineData("/api0000", "support")]
    [InlineData("/api", "ruin-battle")]
    [InlineData("/api0000", "ruin-battle")]
    [InlineData("/api", "ruin-exploration")]
    [InlineData("/api0000", "ruin-exploration")]
    public async Task OccupiedMirrorCanBeEnhancedAsTargetButCannotBeConsumed(string prefix, string usage)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableExpeditions);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        if (usage.StartsWith("expedition-", StringComparison.Ordinal))
        {
            Ok(protocol, session, await Post(protocol, prefix, session, "expedition/accept", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id), ["deck_id"] = 3,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, 201, ids[0]))
            }));
            if (usage == "expedition-claimable")
                await scope.ExecuteAsync("UPDATE player_expeditions SET status=50,end_at=received_at WHERE user_id=@user_id;", session.Id);
        }
        else if (usage == "support")
        {
            Ok(protocol, session, await Post(protocol, prefix, session, "mercenary/start",
                PostgresMercenarySupportEndpointTests.Selection((1, 201, ids[0], 0))));
        }
        else
        {
            var ticket = Guid.NewGuid();
            var snapshot = "jsonb_build_object('units',jsonb_build_array(jsonb_build_object('equipments'," +
                "jsonb_build_array(jsonb_build_object('auth_id',@auth_id::text)))))";
            await scope.ExecuteAsync("INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision," +
                "started_at,start_request,start_response,snapshot) VALUES('" + ticket +
                "',@user_id,'fixture',1,1,'fixture',NOW(),'fixture','{}'," + snapshot + ");", session.Id, ids[0]);
            if (usage == "ruin-exploration")
                await scope.ExecuteAsync("UPDATE player_ruin_battles SET completed_at=NOW(),result_type=1,finish_response='{}' WHERE user_id=@user_id; " +
                    "INSERT INTO player_ruin_explorations(user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,revision," +
                    "started_at,end_at,reward_at,deck_json,reward_json) VALUES(@user_id,1,'" + Guid.NewGuid() + "','" + ticket +
                    "',1,1,'fixture',NOW(),NOW()+INTERVAL '1 day',NOW()," + snapshot + ",jsonb_build_object('MaxStack',24));", session.Id, ids[0]);
        }
        var before = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        var usageBit = usage switch { "support" => 2, "ruin-battle" => 32, "ruin-exploration" => 64, _ => 8 };
        Assert.Equal(usageBit, PostgresMirrorInteractionMatrixTests.Mask(before, ids[0], session.Id));
        Assert.Equal(usageBit, PostgresMirrorInteractionMatrixTests.Mask(Ok(protocol, session,
            await Post(protocol, prefix, session, "warehouse/stock_num", new())), ids[0], session.Id));
        AssertBlocked(await Post(protocol, prefix, session, "equipment/enhance",
            DisposalRequest(session, "equipment/enhance", ids), "occupied-material"), "equipment/enhance");
        var afterRejected = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        Assert.True(JsonNode.DeepEquals(before["user_equipments"], afterRejected["user_equipments"]));
        Assert.Equal(before["user_status"]!["ordinary_coin"]!.ToString(), afterRejected["user_status"]!["ordinary_coin"]!.ToString());
        var request = new JsonObject
        {
            ["user_id"] = session.UserId, ["base_auth_id"] = ids[0],
            ["material_auth_ids"] = new JsonArray(ids[2], ids[3]), ["growth_equipment_info"] = new JsonArray()
        };
        var enhanced = Ok(protocol, session, await Post(protocol, prefix, session, "equipment/enhance", request, "occupied-target"));
        Assert.True(JsonNode.DeepEquals(enhanced,
            Ok(protocol, session, await Post(protocol, prefix, session, "equipment/enhance", request, "occupied-target"))));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND auth_id=@auth_id " +
            "AND level>1 AND sold_at IS NULL AND consumed_at IS NULL AND warehouse_id IS NULL;", session.Id, ids[0]));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND consumed_at IS NOT NULL;", session.Id));
    }

    [Theory]
    [InlineData("/api", "equipment/enhance")]
    [InlineData("/api0000", "equipment/enhance")]
    [InlineData("/api", "equipment/extend")]
    [InlineData("/api0000", "equipment/extend")]
    [InlineData("/api", "equipment/sale")]
    [InlineData("/api0000", "equipment/sale")]
    [InlineData("/api", "warehouse/stock")]
    [InlineData("/api0000", "warehouse/stock")]
    public async Task ExpeditionSnapshotBlocksDisposalUntilRealClaimAndKeepsPreset(string prefix, string route)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableExpeditions);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        var authId = PermanentExpeditionPolicy.ResolveAuthId(session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "expedition/accept", new()
        {
            ["auth_id"] = authId, ["deck_id"] = 3,
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, 201, ids[0]))
        }));
        var request = DisposalRequest(session, route, ids);
        var initial = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        foreach (var status in new[] { 30, 50 })
        {
            if (status == 50)
                await scope.ExecuteAsync("UPDATE player_expeditions SET status=50,end_at=received_at WHERE user_id=@user_id;", session.Id);
            var rejected = await Post(protocol, prefix, session, route, request, $"blocked-{status}");
            AssertBlocked(rejected, route);
            Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id " +
                "AND sold_at IS NULL AND consumed_at IS NULL AND warehouse_id IS NULL AND level=1 AND exp=0 AND extended_count=0;", session.Id));
            var home = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
            Assert.True(JsonNode.DeepEquals(initial["user_equipments"], home["user_equipments"]));
            Assert.Equal(initial["user_status"]!["ordinary_coin"]!.GetValue<string>(),
                home["user_status"]!["ordinary_coin"]!.GetValue<string>());
        }
        Ok(protocol, session, await Post(protocol, prefix, session, "expedition/finish", new() { ["auth_id"] = authId }));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=60;", session.Id));
        var afterClaim = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        Assert.Equal(ids[0].ToString(), afterClaim["user_expedition_decks"]![2]!["positions"]![0]!["equipments"]![0]!["auth_id"]!.GetValue<string>());
        var result = Ok(protocol, session, await Post(protocol, prefix, session, route, request, "after-claim"));
        Assert.Equal("201", result["user_expedition_decks"]![2]!["positions"]![0]!["unit_id"]!.GetValue<string>());
        Assert.All(result["user_expedition_decks"]![2]!["positions"]![0]!["equipments"]!.AsArray(),
            gear => Assert.Equal("0", gear!["auth_id"]!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(result,
            Ok(protocol, session, await Post(protocol, prefix, session, route, request, "after-claim"))));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id;", session.Id));
        // Historical snapshots remain intact for replay/audit after equipment is gone.
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id " +
            "AND deck_json::jsonb @> jsonb_build_array(jsonb_build_object('positions',jsonb_build_array(" +
            "jsonb_build_object('equipments',jsonb_build_array(jsonb_build_object('auth_id',@auth_id::text))))));", session.Id, ids[0]));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DiscardedUnstartedOfferDoesNotReserveSavedEquipment(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableExpeditions);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "deck/save_expedition_decks", new()
        {
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, 201, ids[0]))
        }));
        Ok(protocol, session, await Post(protocol, prefix, session, "expedition/discard", new()
        {
            ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id)
        }));
        Ok(protocol, session, await Post(protocol, prefix, session, "equipment/extend",
            DisposalRequest(session, "equipment/extend", ids)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=40;", session.Id));
    }

    [Theory]
    [InlineData(false, "equipment/enhance")]
    [InlineData(false, "equipment/extend")]
    [InlineData(false, "equipment/sale")]
    [InlineData(false, "warehouse/stock")]
    [InlineData(true, "equipment/enhance")]
    [InlineData(true, "equipment/extend")]
    [InlineData(true, "equipment/sale")]
    [InlineData(true, "warehouse/stock")]
    public async Task RuinLiveSnapshotProtectsEquipmentWithoutAnySavedDeck(bool exploration, string route)
    {
        const string prefix = "/api0000";
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        var ticket = Guid.NewGuid();
        var snapshot = "jsonb_build_object('units',jsonb_build_array(jsonb_build_object('equipments'," +
            "jsonb_build_array(jsonb_build_object('auth_id',@auth_id::text)))))";
        await scope.ExecuteAsync("INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision," +
            "started_at,start_request,start_response,snapshot) VALUES('" + ticket +
            "',@user_id,'fixture',1,1,'fixture',NOW(),'fixture','{}'," + snapshot + ");", session.Id, ids[0]);
        if (exploration)
            await scope.ExecuteAsync("UPDATE player_ruin_battles SET completed_at=NOW(),result_type=1,finish_response='{}' WHERE user_id=@user_id; " +
                "INSERT INTO player_ruin_explorations(user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,revision," +
                "started_at,end_at,reward_at,deck_json,reward_json) VALUES(@user_id,1,'" + Guid.NewGuid() + "','" + ticket +
                "',1,1,'fixture',NOW(),NOW()+INTERVAL '1 day',NOW()," + snapshot + ",jsonb_build_object('MaxStack',24));", session.Id, ids[0]);
        var request = DisposalRequest(session, route, ids);
        AssertBlocked(await Post(protocol, prefix, session, route, request, "occupied"), route);
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id " +
            "AND consumed_at IS NULL AND sold_at IS NULL AND warehouse_id IS NULL AND extended_count=0 AND level=1;", session.Id));
        await scope.ExecuteAsync(exploration
            ? "UPDATE player_ruin_explorations SET stopped_at=NOW() WHERE user_id=@user_id;"
            : "UPDATE player_ruin_battles SET completed_at=NOW(),result_type=0,finish_response='{}' WHERE user_id=@user_id;", session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, route, request, "released"));
    }

    [Theory]
    [InlineData("equipment/enhance")]
    [InlineData("equipment/extend")]
    [InlineData("equipment/sale")]
    [InlineData("warehouse/stock")]
    public async Task ActiveBattleSnapshotProtectsOwnedEquipmentUntilExpired(string route)
    {
        const string prefix = "/api0000";
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        await SeedBattleAsync(scope, session.Id, ids[0], false, false);
        Assert.Equal(16, PostgresMirrorInteractionMatrixTests.Mask(Ok(protocol, session,
            await Post(protocol, prefix, session, "warehouse/stock_num", new())), ids[0], session.Id));
        var request = DisposalRequest(session, route, ids);
        AssertBlocked(await Post(protocol, prefix, session, route, request, "battle-active"), route);
        await scope.ExecuteAsync("UPDATE battle_tickets SET state='expired',expired_at=NOW() WHERE user_id=@user_id;", session.Id);
        Assert.Equal(0, PostgresMirrorInteractionMatrixTests.Mask(Ok(protocol, session,
            await Post(protocol, prefix, session, "warehouse/stock_num", new())), ids[0], session.Id));
        Ok(protocol, session, await Post(protocol, prefix, session, route, request, "battle-expired"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredOrBorrowedBattleSnapshotDoesNotReserveOwnedEquipment(bool borrowed)
    {
        const string prefix = "/api";
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        // Equipment IDs in another player's frozen support can collide with our IDs.
        await SeedBattleAsync(scope, session.Id, ids[0], borrowed, !borrowed);
        Ok(protocol, session, await Post(protocol, prefix, session, "equipment/extend",
            DisposalRequest(session, "equipment/extend", ids)));
    }

    [Theory]
    [InlineData("equipment/enhance")]
    [InlineData("equipment/extend")]
    [InlineData("equipment/sale")]
    [InlineData("warehouse/stock")]
    public async Task ConcurrentExpeditionAndDisposalCannotBothUseEquipment(string route)
    {
        const string prefix = "/api0000";
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableExpeditions);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        var results = await Task.WhenAll(
            Post(protocol, prefix, session, "expedition/accept", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id), ["deck_id"] = 3,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, 201, ids[0]))
            }),
            Post(protocol, prefix, session, route, DisposalRequest(session, route, ids), "concurrent-disposal"));
        Assert.Equal(1, results.Count(result => result.StatusCode == HttpStatusCode.OK && result.Envelope["error"] is null));
        Assert.Equal(1, results.Count(result => result.Envelope["error"] is not null));
        var active = await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status IN (30,50);", session.Id);
        var removed = await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND auth_id=@auth_id " +
            "AND (consumed_at IS NOT NULL OR sold_at IS NOT NULL OR warehouse_id IS NOT NULL);", session.Id, ids[0]);
        Assert.Equal(1, active + removed);
        if (active == 1) AssertBlocked(results[1], route);
    }

    private static Task SeedBattleAsync(MercenarySupportTestScope scope, long userId, int authId, bool borrowed, bool old)
    {
        var mercenary = borrowed ? ", 'Mercenary',jsonb_build_object('OwnerUserId',999999)" : "";
        var age = old ? " - INTERVAL '121 minutes'" : "";
        return scope.ExecuteAsync("INSERT INTO battle_tickets(ticket_id,user_id,session_fingerprint,stage_id,deck_json," +
            "request_fingerprint,started_at,stamina_cost,state) VALUES('" + Guid.NewGuid() +
            "',@user_id,'fixture',110110101,jsonb_build_array(jsonb_build_object('Equipments'," +
            "jsonb_build_array(jsonb_build_object('AuthId',@auth_id))" + mercenary + "))," +
            "'fixture',NOW()" + age + ",0,'active');", userId, authId);
    }

    internal static JsonObject DisposalRequest(SupportTestSession session, string route, int[] ids)
    {
        if (route == "warehouse/stock")
            return new() { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(ids[0]) };
        if (route == "equipment/sale")
            return new() { ["user_id"] = session.UserId, ["auth_ids"] = new JsonArray(ids[0]), ["growth_equipment_info"] = new JsonArray() };
        var result = new JsonObject { ["user_id"] = session.UserId, ["base_auth_id"] = ids[1],
            ["material_auth_ids"] = new JsonArray(ids[0], ids[2]), ["growth_equipment_info"] = new JsonArray() };
        if (route == "equipment/extend") result["extended_count"] = 1;
        return result;
    }

    internal static void AssertBlocked(ProtocolHttpResponse response, string route)
    {
        MirrorErrorAssertions.Rejected(response);
        Assert.Equal(route switch
        {
            "equipment/enhance" => "equipment_enhance_material_equipped",
            "equipment/extend" => "equipment_extend_material_equipped",
            "equipment/sale" => "equipment_sale_equipped",
            _ => "warehouse_equipment_equipped"
        }, MirrorErrorAssertions.Reason(response));
    }

    internal static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, string route, JsonObject body, string? operation = null) =>
        protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body.DeepClone().AsObject(),
            session.UserId, session.Token, session.SessionId, operationId: operation);

    internal static JsonObject Ok(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        Assert.Null(response.Envelope["error"]);
        return protocol.DecryptResponseBody(response, session.Key);
    }

    internal static void EnableExpeditions(IWebHostBuilder builder)
    {
        builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
        builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
    }
}
