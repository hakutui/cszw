using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRescueCompatibilityTests
{
    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    public async Task BossPublicAndFriendRequestsHaveNativeParseableDatesIncludingLegacyReplay(string prefix, int publicType)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        var low = Math.Min(requester.Id, helper.Id);
        var high = Math.Max(requester.Id, helper.Id);
        await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) VALUES({low},{high},TRUE,'friend-relationships-local/v1');", requester.Id);
        var body = Post(); body["public_type"] = publicType;
        async Task<JsonObject> Rescue(SupportTestSession user, string route, JsonObject request, string? op = null) =>
            await OkAsync(protocol, prefix + "/rescue/" + route, user, request, op);
        var post = await Rescue(requester, "post_request", body, "date-post");
        AssertNativeRequestDates(post["user_rescue_request"]!.AsObject(), false);
        var auth = post["auth_id"]!.DeepClone();
        // Simulate responses and snapshots persisted by the released version.
        await scope.ExecuteAsync("""
            UPDATE player_rescue_requests SET requester_snapshot=jsonb_set(requester_snapshot,'{last_sos_time}','"0"'::jsonb)
            WHERE requester_user_id=@user_id;
            UPDATE player_operations SET response_json=jsonb_set(jsonb_set(response_json::jsonb,
                '{user_rescue_request,last_sos_time}','"0"'::jsonb),'{rescue_request,last_sos_time}','"0"'::jsonb)::text
            WHERE user_id=@user_id AND route='rescue/post_request';
            """, requester.Id);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/post_request' AND response_json::jsonb->'user_rescue_request'->>'last_sos_time'='0';", requester.Id));
        var replay = await Rescue(requester, "post_request", body, "date-post");
        AssertNativeRequestDates(replay["user_rescue_request"]!.AsObject(), false);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id;", requester.Id));
        var filter = Filter(); filter["filter_condition"]!["public_types"] = new JsonArray(publicType);
        var available = await Rescue(helper, "acceptable_request_list", filter);
        AssertNativeRequestDates(Assert.Single(available["rescue_requests"]!.AsArray())!.AsObject(), false);
        Assert.Equal(publicType == 1 ? 1 : 0, (await Rescue(stranger, "acceptable_request_list", filter))["rescue_requests"]!.AsArray().Count);
        var relogged = await MercenarySupportTestScope.LoginAsync(protocol, prefix, requester.Uuid);
        foreach (var route in new[] { "/user/preload", "/user/home" })
        {
            var startup = await OkAsync(protocol, prefix + route, relogged, new());
            AssertNativeRequestDates(Assert.Single(startup["user_rescue_requests"]!.AsArray())!.AsObject(), false);
        }
        await scope.ExecuteAsync("""
            UPDATE player_rescue_requests SET created_at=
                GREATEST(NOW()-INTERVAL '23 hours 59 minutes',
                    date_trunc('day',NOW()-INTERVAL '20 hours','UTC')+INTERVAL '20 hours'-INTERVAL '1 second')
            WHERE requester_user_id=@user_id;
            """, requester.Id);
        var sos = await Rescue(relogged, "sos", new() { ["auth_ids"] = new JsonArray(auth.DeepClone()) }, "date-sos");
        AssertNativeRequestDates(Assert.Single(sos["user_rescue_requests"]!.AsArray())!.AsObject(), true);
        var details = await Rescue(relogged, "requested_request_detail", new() { ["auth_ids"] = new JsonArray(auth.DeepClone()) });
        AssertNativeRequestDates(Assert.Single(details["rescue_requests"]!.AsArray())!.AsObject(), true);
        await Rescue(relogged, "cancel_request", new() { ["auth_id"] = auth }, "date-cancel");
    }

    private static void AssertNativeRequestDates(JsonObject request, bool hasSos)
    {
        foreach (var field in new[] { "last_updated_time", "last_sos_time" })
        {
            var value = request[field]!.GetValue<string>();
            // Match the native IsNullOrEmpty guard followed by ParseExact.
            if (!string.IsNullOrEmpty(value))
                DateTime.ParseExact(value, ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
        }
        Assert.Equal(hasSos, !string.IsNullOrEmpty(request["last_sos_time"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task CurrentEventNativeCycleRestoresStartupAndRequesterCopiesSuccessfulDeck(string prefix, bool nativeCopy)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        await scope.ExecuteAsync("INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at) VALUES(@user_id,100,100,0,CURRENT_TIMESTAMP) ON CONFLICT(user_id) DO UPDATE SET current_stamina=100;", helper.Id);
        async Task<JsonObject> Rescue(SupportTestSession user, string route, JsonObject body, string? op = null) =>
            await OkAsync(protocol, prefix + "/rescue/" + route, user, body, op);
        var post = await Rescue(requester, "post_request", Post(), "post");
        Assert.Equal("31", post["rescue_request"]!["target_event_id"]!.GetValue<string>());
        Assert.Equal("0", post["rescue_request"]!["target_battle_level"]!.GetValue<string>());
        Assert.Equal("95003115", post["user_rescue_request_record"]!["rescue_request_setting_id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(post, await Rescue(requester, "post_request", Post(), "post")));
        var auth = post["auth_id"]!.GetValue<string>();
        var list = await Rescue(helper, "acceptable_request_list", Filter(95003115));
        Assert.Equal(auth, Assert.Single(list["rescue_requests"]!.AsArray())!["auth_id"]!.GetValue<string>());
        Assert.Empty((await Rescue(helper, "acceptable_request_list", Filter(95003112)))["rescue_requests"]!.AsArray());
        Assert.Single((await Rescue(helper, "search_request", new() { ["rescue_code"] = post["rescue_code"]!.DeepClone() }))["rescue_requests"]!.AsArray());
        var identity = new JsonObject { ["request_auth_id"] = int.Parse(auth), ["request_user_id"] = requester.Id };
        await Rescue(helper, "accept", identity, "accept");
        Assert.NotNull((await Rescue(helper, "accepted_request_detail", identity))["request_user_units"]);
        await Rescue(helper, "mercenary_list_for_accept", new());
        var decks = new JsonArray(new JsonObject { ["deck_id"] = 1, ["positions"] = new JsonArray(
            new JsonObject { ["pos"] = 2, ["unit_id"] = 101, ["equipments"] = new JsonArray() }), ["auto_settings"] = null });
        await Rescue(helper, "save_decks", new() { ["decks"] = decks }, "decks");
        var reloggedRequester = await MercenarySupportTestScope.LoginAsync(protocol, prefix, requester.Uuid);
        var preload = await OkAsync(protocol, prefix + "/user/preload", reloggedRequester, new());
        Assert.Contains(preload["user_rescue_requests"]!.AsArray(), row => row!["auth_id"]!.GetValue<string>() == auth);
        var reloggedHelper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
        var home = await OkAsync(protocol, prefix + "/user/home", reloggedHelper, new());
        Assert.Equal(auth, home["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!["auth_id"]!.GetValue<string>());
        var restoredStatus = home["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!.AsObject();
        var restoredIdentity = new JsonObject
        {
            ["request_auth_id"] = int.Parse(restoredStatus["request_auth_id"]!.GetValue<string>()),
            ["request_user_id"] = long.Parse(restoredStatus["request_user_id"]!.GetValue<string>())
        };
        Assert.Equal(5003115, int.Parse(restoredStatus["target_battle_id"]!.GetValue<string>()));
        Assert.Equal("31", restoredStatus["target_event_id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(home["suspended_rescue_accept_info"]!["decks"], restoredStatus["deck_info"]!["decks"]));
        var restoredDetail = await Rescue(reloggedHelper, "accepted_request_detail", restoredIdentity);
        Assert.True(JsonNode.DeepEquals(restoredStatus["deck_info"]!["decks"], restoredDetail["decks"]));
        Assert.Single(home["suspended_rescue_accept_info"]!["decks"]![0]!["positions"]!.AsArray().OfType<JsonObject>(),
            position => position["pos"]!.GetValue<string>() == "2" && position["unit_id"]!.GetValue<string>() == "101");
        var startBody = new JsonObject { ["stage_id"] = 5003115, ["deck_id"] = 1, ["prologue_unit_id"] = 101 };
        var starts = await Task.WhenAll(
            Rescue(reloggedHelper, "battle_start", startBody, "start"),
            Rescue(reloggedHelper, "battle_start", startBody, "start"));
        Assert.True(JsonNode.DeepEquals(starts[0], starts[1]));
        Assert.Equal("2", starts[0]["prologues"]!["ally"]!["pos"]!.GetValue<string>());
        Assert.Equal("101", starts[0]["prologues"]!["ally"]!["unit_id"]!.GetValue<string>());
        Assert.Equal("100101", starts[0]["prologues"]!["ally"]!["prologue_performance_id"]!.GetValue<string>());
        // An already-started production receipt must be repaired without
        // replacing its frozen battle/deck or settling a second operation.
        await scope.ExecuteAsync("""
            UPDATE player_operations SET response_json=(response_json::jsonb-'prologues')::text
            WHERE user_id=@user_id AND route='rescue/battle_start';
            """, helper.Id);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/battle_start' AND NOT response_json::jsonb ? 'prologues';", helper.Id));
        Assert.True(JsonNode.DeepEquals(starts[0], await Rescue(reloggedHelper, "battle_start", startBody, "start")));
        // A fresh login intentionally abandons a started battle (c90098f).
        // Reconnect within the accepted session to verify battle resumption.
        await OkAsync(protocol, prefix + "/user/preload", reloggedHelper, new());
        var interrupted = await OkAsync(protocol, prefix + "/user/home", reloggedHelper, new());
        Assert.Equal(auth, interrupted["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!["request_auth_id"]!.GetValue<string>());
        Assert.Equal("30", interrupted["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!["status"]!.GetValue<string>());
        Assert.NotNull(await Rescue(reloggedHelper, "accepted_request_detail", restoredIdentity));
        var resumed = await Rescue(reloggedHelper, "battle_start", startBody, "resume");
        Assert.Equal(starts[0]["battle_id"]!.GetValue<string>(), resumed["battle_id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(starts[0]["decks"], resumed["decks"]));
        Assert.True(JsonNode.DeepEquals(starts[0]["prologues"], resumed["prologues"]));
        var resultList = await Rescue(reloggedRequester, "request_result_list", new() { ["auth_id"] = int.Parse(auth) });
        Assert.Equal("0", resultList["user_friend_info"]!["friend_num"]!.GetValue<string>());
        Assert.Equal("0", resultList["user_friend_info"]!["friend_requested_num"]!.GetValue<string>());
        var copiedPositions = starts[0]["decks"]![0]!["positions"]!.DeepClone().AsArray();
        var before = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", helper.Id);
        Assert.Equal(100L, before);
        var finish = await Rescue(reloggedHelper, "battle_finish", new()
        {
            ["battle_result_type"] = 1, ["units"] = new JsonArray(copiedPositions.OfType<JsonObject>().Select(position => (JsonNode?)new JsonObject
                { ["pos"] = position["pos"]!.DeepClone(), ["unit_id"] = position["unit_id"]!.DeepClone(), ["hp"] = 1 }).ToArray()),
            ["summoned_units"] = new JsonArray(), ["boss_info"] = new JsonObject()
        }, "finish");
        Assert.Equal("0", finish["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal(before, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", helper.Id));
        var commits = await Task.WhenAll(Rescue(reloggedHelper, "commit_rescue_result", new(), "report"),
            Rescue(reloggedHelper, "commit_rescue_result", new(), "report"));
        Assert.True(JsonNode.DeepEquals(commits[0], commits[1]));
        Assert.Equal(100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal("100", commits[0]["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        // Repair released top-level-only receipts using the current balance.
        await scope.ExecuteAsync("""
            UPDATE player_operations SET response_json=(response_json::jsonb-'updated_user_data')::text
            WHERE user_id=@user_id AND route='rescue/commit_rescue_result';
            UPDATE player_asset_balances SET amount=40 WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;
            """, helper.Id);
        var oldCommit = await Rescue(reloggedHelper, "commit_rescue_result", new(), "report");
        Assert.Equal("40", oldCommit["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        Assert.Equal(40L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='rescue_stage';", helper.Id));
        const string frozenEmptyParameters = """
            SELECT COUNT(*) FROM player_rescue_requests r,
            LATERAL jsonb_array_elements(r.acceptor_snapshot->'decks') d,
            LATERAL jsonb_array_elements(d->'positions') p,
            LATERAL jsonb_array_elements(p->'equipments') e
            WHERE r.requester_user_id=@user_id AND r.auth_id=@auth_id
              AND e->>'auth_id'='0' AND e->'additional_parameters'='null'::jsonb;
            """;
        var emptySlots = await scope.ScalarAsync(frozenEmptyParameters, requester.Id, int.Parse(auth));
        Assert.True(emptySlots > 0);
        var results = await Rescue(reloggedRequester, "request_result_list", new() { ["auth_id"] = auth });
        Assert.Single(results["rescue_results"]!.AsArray());
        Assert.Single(results["accept_user_infos"]!.AsArray());
        var resultPositions = results["rescue_results"]![0]!["deck_info"]!["decks"]![0]!["positions"]!.AsArray().OfType<JsonObject>().ToArray();
        Assert.Equal(Enumerable.Range(1, 9), resultPositions.Select(position => int.Parse(position["pos"]!.GetValue<string>())).Order());
        Assert.Single(resultPositions, position => position["unit_id"]!.GetValue<string>() == "101" && position["pos"]!.GetValue<string>() == "2");
        Assert.Equal(8, resultPositions.Count(position => position["unit_id"]!.GetValue<string>() == "0"));
        var resultGears = results["rescue_results"]![0]!["deck_info"]!["decks"]!.AsArray().OfType<JsonObject>()
            .SelectMany(deck => deck["positions"]!.AsArray().OfType<JsonObject>())
            .SelectMany(position => position["equipments"]!.AsArray().OfType<JsonObject>()).ToArray();
        Assert.Equal(emptySlots, resultGears.LongCount(gear => gear["auth_id"]!.GetValue<string>() == "0"));
        Assert.All(resultGears, gear =>
        {
            var parameters = Assert.IsType<JsonObject>(gear["additional_parameters"]);
            Assert.True(long.TryParse(parameters["max_hp"]!.GetValue<string>(), out _));
            Assert.True(long.TryParse(parameters["attack"]!.GetValue<string>(), out _));
        });
        Assert.True(JsonNode.DeepEquals(results, await Rescue(reloggedRequester, "request_result_list", new() { ["auth_id"] = auth })));
        Assert.True(JsonNode.DeepEquals(results["rescue_results"], (await Rescue(reloggedHelper, "request_result_list", new() { ["auth_id"] = auth }))["rescue_results"]));
        Assert.Equal(emptySlots, await scope.ScalarAsync(frozenEmptyParameters, requester.Id, int.Parse(auth)));
        Assert.Equal(40L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        var rescueInfo = new JsonObject { ["request_auth_id"] = nativeCopy ? 0 : int.Parse(auth), ["accept_user_id"] = helper.Id, ["is_assured"] = 1 };
        var requesterStart = new JsonObject
        {
            ["user_id"] = requester.Id, ["uuid"] = requester.Uuid, ["stage_id"] = 5003115, ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray(copiedPositions.OfType<JsonObject>().Select(position => (JsonNode?)new JsonObject
            {
                ["pos"] = int.Parse(position["pos"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                ["unit_id"] = int.Parse(position["unit_id"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                ["mercenary"] = position["mercenary"]?.DeepClone(),
                ["equipments"] = new JsonArray(position["equipments"]!.AsArray().OfType<JsonObject>().Select(gear => (JsonNode?)new JsonObject
                    { ["slot"] = int.Parse(gear["slot"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                      ["auth_id"] = int.Parse(gear["auth_id"]!.GetValue<string>(), CultureInfo.InvariantCulture) }).ToArray())
            }).ToArray()),
            ["rescue_info"] = rescueInfo.DeepClone()
        };
        await OkAsync(protocol, prefix + "/quest/battle_start", reloggedRequester, requesterStart, "requester-start");
        var ticket = await factory.Services.GetRequiredService<IBattleSettlementStore>().GetTicketAsync(
            requester.Id, reloggedRequester.SessionId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.True(ticket.Deck[0].RescueCompletion!.IsAssured);
        Assert.Equal(long.Parse(auth, CultureInfo.InvariantCulture), ticket.Deck[0].RescueCompletion!.RequestAuthId);
        var requestFinish = new JsonObject
        {
            ["user_id"] = requester.Id, ["uuid"] = requester.Uuid, ["battle_result_type"] = 2,
            ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(copiedPositions.OfType<JsonObject>().Select(position => (JsonNode?)new JsonObject
                { ["unit_id"] = int.Parse(position["unit_id"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                  ["pos"] = int.Parse(position["pos"]!.GetValue<string>(), CultureInfo.InvariantCulture), ["hp"] = 0, ["life"] = 0 }).ToArray()),
            ["enemies"] = new JsonArray(new[] { 2 }.Select(pos => (JsonNode?)new JsonObject { ["pos"] = pos, ["hp"] = 1 }).ToArray()),
            ["summoned_units"] = new JsonArray(), ["skip_stage_ids"] = new JsonArray(), ["rescue_info"] = rescueInfo.DeepClone()
        };
        var settled = await OkAsync(protocol, prefix + "/quest/battle_finish", reloggedRequester, requestFinish, "requester-finish");
        Assert.Equal("1", settled["is_first_clear"]!.GetValue<string>());
        Assert.Equal(1L, await scope.ScalarAsync("SELECT clear_count FROM player_stage_progress WHERE user_id=@user_id AND stage_id=5003115;", requester.Id));
        Assert.True(JsonNode.DeepEquals(settled, await OkAsync(protocol, prefix + "/quest/battle_finish", reloggedRequester, requestFinish, "requester-finish")));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InterruptedBossCanCancelAndReacceptWithoutStaleBattleOrReward(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        async Task<JsonObject> Do(SupportTestSession user, string route, JsonObject body, string? op = null) =>
            await OkAsync(protocol, prefix + "/rescue/" + route, user, body, op);
        var post = await Do(requester, "post_request", Post(), "post");
        var auth = post["auth_id"]!.GetValue<string>();
        var identity = new JsonObject { ["request_auth_id"] = int.Parse(auth), ["request_user_id"] = requester.Id };
        foreach (var invalidSessionBody in new[]
        {
            new JsonObject { ["user_id"] = stranger.Id, ["uuid"] = helper.Uuid },
            new JsonObject { ["user_id"] = helper.Id, ["uuid"] = stranger.Uuid }
        })
        {
            var invalid = await protocol.PostEncryptedAsync(prefix + "/rescue/mercenary_list_for_accept", helper.Key,
                invalidSessionBody, helper.UserId, helper.Token, helper.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("invalid_rescue_session_body", invalid.Envelope["error"]!["code"]!.GetValue<string>());
        }
        await Do(helper, "accept", identity, "accept");
        var startBody = new JsonObject { ["stage_id"] = 5003115, ["deck_id"] = 1 };
        var started = await Do(helper, "battle_start", startBody, "start");
        var denied = await protocol.PostEncryptedAsync(prefix + "/rescue/cancel_accept", stranger.Key,
            identity.DeepClone().AsObject(), stranger.UserId, stranger.Token, stranger.SessionId, operationId: "denied");
        Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
        // Keep the battle's session: fresh login intentionally retires status 2.
        await Do(helper, "cancel_accept", new(), "cancel");
        var preload = await OkAsync(protocol, prefix + "/user/home", helper, new());
        Assert.Null(preload["suspended_rescue_accept_info"]);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND (accepted_user_id IS NOT NULL OR battle_id IS NOT NULL);", requester.Id));
        var lateFinish = await protocol.PostEncryptedAsync(prefix + "/rescue/battle_finish", helper.Key,
            new JsonObject { ["request_auth_id"] = int.Parse(auth), ["battle_result_type"] = 1 },
            helper.UserId, helper.Token, helper.SessionId, operationId: "late-finish");
        Assert.Equal(HttpStatusCode.BadRequest, lateFinish.StatusCode);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        await Do(helper, "accept", identity, "reaccept");
        var restarted = await Do(helper, "battle_start", startBody, "restart");
        Assert.NotEqual(started["battle_id"]!.GetValue<string>(), restarted["battle_id"]!.GetValue<string>());
        await Do(helper, "cancel_accept", new(), "cancel-again");
    }

    [Theory]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    public async Task RestartDialogCanDiscardUnreportedResultWithoutRewardAndReaccept(string prefix, int result)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        var posted = await OkAsync(protocol, prefix + "/rescue/post_request", requester, Post(), "post");
        var auth = posted["auth_id"]!.GetValue<string>();
        var identity = new JsonObject { ["request_auth_id"] = int.Parse(auth), ["request_user_id"] = requester.Id };
        await OkAsync(protocol, prefix + "/rescue/accept", helper, identity, "accept");
        var startBody = new JsonObject { ["stage_id"] = 5003115, ["deck_id"] = 1 };
        var started = await OkAsync(protocol, prefix + "/rescue/battle_start", helper, startBody, "start");
        await OkAsync(protocol, prefix + "/rescue/battle_finish", helper,
            new() { ["battle_result_type"] = result }, "finish");

        // Login into a rebuilt application, as when this dialog restores an old battle.
        using var rebuilt = scope.Factory(Enable);
        using var rebuiltClient = rebuilt.CreateClient();
        var restoredProtocol = new ProtocolTestClient(rebuiltClient);
        helper = await MercenarySupportTestScope.LoginAsync(restoredProtocol, prefix, helper.Uuid);
        var home = await OkAsync(restoredProtocol, prefix + "/user/home", helper, new());
        Assert.NotNull(home["suspended_rescue_accept_info"]);
        var assets = rebuilt.Services.GetRequiredService<IPlayerAssetReader>();
        var before = JsonSerializer.Serialize(await assets.GetAssetsAsync(helper.Id, CancellationToken.None));
        static void AssertVoidResponse(JsonObject response)
        {
            // The protocol executor adds this common cache field to all replies.
            Assert.IsType<JsonArray>(response["opened_event_ids"]);
            response.Remove("opened_event_ids");
            Assert.IsType<JsonArray>(response["notifications"]);
            response.Remove("notifications");
            Assert.Empty(response);
        }

        // Native RescueCancelAccept sends only the session fields; the route resolves
        // its current accepted request and generates the operation identity itself.
        var cancelled = await OkAsync(restoredProtocol, prefix + "/rescue/cancel_accept", helper, new());
        AssertVoidResponse(cancelled);
        AssertVoidResponse(await OkAsync(restoredProtocol, prefix + "/rescue/cancel_accept", helper, new()));
        Assert.Null((await OkAsync(restoredProtocol, prefix + "/user/home", helper, new()))["suspended_rescue_accept_info"]);
        Assert.Equal(before, JsonSerializer.Serialize(await assets.GetAssetsAsync(helper.Id, CancellationToken.None)));
        Assert.Equal(1L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id
            AND status=0 AND accepted_user_id IS NULL AND accepted_at IS NULL AND acceptor_snapshot IS NULL
            AND battle_id IS NULL AND result_json IS NULL AND completed_at IS NULL AND NOT reward_committed;
            """, requester.Id));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        var lateCommit = await restoredProtocol.PostEncryptedAsync(prefix + "/rescue/commit_rescue_result", helper.Key,
            identity.DeepClone().AsObject(), helper.UserId, helper.Token, helper.SessionId, operationId: "late-commit");
        Assert.Equal(HttpStatusCode.BadRequest, lateCommit.StatusCode);
        Assert.Equal("rescue_result_unavailable", lateCommit.Envelope["error"]!["code"]!.GetValue<string>());

        await OkAsync(restoredProtocol, prefix + "/rescue/accept", helper, identity, "reaccept");
        var restarted = await OkAsync(restoredProtocol, prefix + "/rescue/battle_start", helper, startBody, "restart");
        Assert.NotEqual(started["battle_id"]!.GetValue<string>(), restarted["battle_id"]!.GetValue<string>());
        AssertVoidResponse(await OkAsync(restoredProtocol, prefix + "/rescue/cancel_accept", helper, new()));
        Assert.Null((await OkAsync(restoredProtocol, prefix + "/user/home", helper, new()))["suspended_rescue_accept_info"]);
    }

    [Fact]
    public async Task IndependentRequestsForSameStageEachRewardOnceAndRetriesProjectCurrentBalance()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        Task<JsonObject> Do(SupportTestSession user, string route, JsonObject body, string? op = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body.DeepClone().AsObject(), op, DateTimeOffset.UtcNow, CancellationToken.None);
        var identities = new List<JsonObject>();
        for (var index = 0; index < 4; index++)
        {
            var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
            await SeedAsync(scope, requester);
            var post = await Do(requester, "post_request", Post(), "same-stage-post-" + index);
            var identity = new JsonObject { ["auth_id"] = post["auth_id"]!.DeepClone() };
            identities.Add(identity);
            await Do(helper, "accept", identity, "same-stage-accept-" + index);
            await Do(helper, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "same-stage-start-" + index);
            await Do(helper, "battle_finish", new() { ["battle_result_type"] = index == 3 ? 2 : 1 }, "same-stage-finish-" + index);
            var claim = await Do(helper, "commit_rescue_result", identity, "same-stage-claim-" + index);
            var expected = Math.Min(index + 1, 3) * 100L;
            Assert.Equal(expected.ToString(CultureInfo.InvariantCulture),
                claim["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
            Assert.Equal(expected, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
            Assert.Equal((long)Math.Min(index + 1, 3), await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
            if (index == 0)
            {
                // A migrated stage-level claim must not suppress later independent requests.
                await scope.ExecuteAsync("""
                    INSERT INTO player_rescue_rewarded_stages
                        (user_id,target_battle_category,target_battle_id,target_battle_level,request_auth_id,rewarded_at)
                    SELECT user_id,target_battle_category,target_battle_id,target_battle_level,request_auth_id,rewarded_at
                    FROM player_rescue_rewarded_requests WHERE user_id=@user_id;
                    """, helper.Id);
            }
        }
        Assert.Equal(4, identities.Select(identity => identity["auth_id"]!.GetValue<string>()).Distinct().Count());
        foreach (var (identity, operation) in new[]
        {
            (identities[0], "same-stage-claim-0"), // replay an old operation after later rewards
            (identities[0], "same-request-new-operation"),
            (identities[3], "failed-request-new-operation")
        })
        {
            var retry = await Do(helper, "commit_rescue_result", identity, operation);
            Assert.Equal("300", retry["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
            Assert.Equal("3", retry["updated_user_data"]!["user_rescue_status"]!["reward_received_count"]!.GetValue<string>());
        }
        Assert.Equal(300L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal(3L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(3L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='rescue_stage';", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_stages WHERE user_id=@user_id;", helper.Id));
    }

    [Fact]
    public async Task LimitsFilteringCancelFailureAndRetireAllowSafeRepostWithoutDuplicateRewards()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, requester);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        Task<JsonObject> Do(SupportTestSession user, string route, JsonObject body, string? op = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body.DeepClone().AsObject(), op, DateTimeOffset.UtcNow, CancellationToken.None);
        var auth = (await Do(requester, "post_request", Post(), "post"))["auth_id"]!.DeepClone();
        var identity = new JsonObject { ["auth_id"] = auth };
        Assert.Equal("rescue_request_in_progress", (await Assert.ThrowsAsync<ProtocolException>(() => Do(requester, "post_request", Post(99), "duplicate"))).Code);
        Assert.Equal("invalid_rescue_acceptable_request_list_body", (await Assert.ThrowsAsync<ProtocolException>(() => Do(helper, "acceptable_request_list", Filter(int.MaxValue)))).Code);
        await Do(requester, "cancel_request", identity, "cancel");
        var canceledList = await Do(requester, "request_list", new());
        Assert.Empty(canceledList["rescue_requests"]!.AsArray());
        Assert.Empty(canceledList["user_rescue_requests"]!.AsArray());
        Assert.Equal("1", Assert.Single(canceledList["user_rescue_request_records"]!.AsArray())!["requested_count"]!.GetValue<string>());
        for (var result = 0; result <= 2; result++)
        {
            auth = (await Do(requester, "post_request", Post(result), "post-" + result))["auth_id"]!.DeepClone();
            identity = new JsonObject { ["auth_id"] = auth };
            await Do(helper, "accept", identity, "accept-" + result);
            if (result == 0)
            {
                await Do(helper, "cancel_accept", new(), "cancel-accept");
                await Do(helper, "accept", identity, "reaccept");
            }
            Assert.Equal("rescue_target_mismatch", (await Assert.ThrowsAsync<ProtocolException>(() => Do(helper, "battle_start", new() { ["stage_id"] = 5003112 }, "wrong-stage-" + result))).Code);
            await Do(helper, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "start-" + result);
            if (result == 0) await Do(helper, "battle_retire", new(), "retire");
            else
            {
                await Do(helper, "battle_finish", new() { ["battle_result_type"] = result == 1 ? 2 : 1 }, "finish-" + result);
                await Do(helper, "commit_rescue_result", new(), "report-" + result);
            }
        }
        Assert.Equal("rescue_request_already_succeeded", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Do(requester, "post_request", Post(), "post-after-success"))).Code);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        var records = (await Do(requester, "request_list", new()))["user_rescue_request_records"]!.AsArray();
        Assert.Equal("4", Assert.Single(records)!["requested_count"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CancelCannotDiscardAlreadyReportedResultOrRewards(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        var posted = await OkAsync(protocol, prefix + "/rescue/post_request", requester, Post(), "post");
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        await OkAsync(protocol, prefix + "/rescue/accept", helper, identity, "accept");
        await OkAsync(protocol, prefix + "/rescue/battle_start", helper,
            new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "start");
        await OkAsync(protocol, prefix + "/rescue/battle_finish", helper, new() { ["battle_result_type"] = 1 }, "finish");
        await OkAsync(protocol, prefix + "/rescue/commit_rescue_result", helper, new(), "commit");
        var before = await OkAsync(protocol, prefix + "/rescue/request_result_list", requester, identity);
        var rejected = await protocol.PostEncryptedAsync(prefix + "/rescue/cancel_accept", helper.Key,
            identity.DeepClone().AsObject(), helper.UserId, helper.Token, helper.SessionId, operationId: "cancel");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("rescue_cancel_unavailable", rejected.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(before.ToJsonString(),
            (await OkAsync(protocol, prefix + "/rescue/request_result_list", requester, identity)).ToJsonString());
        Assert.Equal(1L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id
            AND status=3 AND reward_committed AND accepted_user_id IS NOT NULL
            AND battle_id IS NOT NULL AND result_json IS NOT NULL AND completed_at IS NOT NULL;
            """, requester.Id));
        Assert.Equal(100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
    }

    [Fact]
    public async Task LockedWrongEventAndRetiredTargetsRejectNewActionsButAcceptedSnapshotCanFinish()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        Task<JsonObject> Do(RescueFlowService service, SupportTestSession user, string route, JsonObject body, string? op = null) =>
            service.ExecuteAsync(user.StoreSession, route, body.DeepClone().AsObject(), op, DateTimeOffset.UtcNow, CancellationToken.None);
        await SeedAsync(scope, requester);
        var lockedTarget = Post(); lockedTarget["target_battle_id"] = 5003115;
        await scope.ExecuteAsync("DELETE FROM player_stage_progress WHERE user_id=@user_id AND stage_id=5003114;", requester.Id);
        Assert.Equal("rescue_target_locked", (await Assert.ThrowsAsync<ProtocolException>(() => Do(flow, requester, "post_request", lockedTarget, "locked"))).Code);
        await SeedAsync(scope, requester);
        var wrong = Post(); wrong["target_event_id"] = 11;
        Assert.Equal("rescue_target_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => Do(flow, requester, "post_request", wrong, "wrong-event"))).Code);
        var first = await Do(flow, requester, "post_request", Post(), "first");
        await Do(flow, helper, "accept", new() { ["auth_id"] = first["auth_id"]!.DeepClone() }, "accept");
        var otherRequester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, otherRequester);
        var second = await Do(flow, otherRequester, "post_request", Post(), "second");
        await scope.ExecuteAsync("UPDATE event_release_deployments SET retired_at=NOW()-INTERVAL '1 minute' WHERE retired_at IS NULL;", requester.Id);
        using var retired = scope.Factory(b => { Enable(b); b.UseSetting("Events:ScheduleTime", "2026-09-02T00:00:00+08:00"); });
        var retiredFlow = retired.Services.GetRequiredService<RescueFlowService>();
        Assert.Equal("rescue_target_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => Do(retiredFlow, requester, "post_request", Post(), "after-end"))).Code);
        Assert.Empty((await Do(retiredFlow, helper, "acceptable_request_list", Filter()))["rescue_requests"]!.AsArray());
        Assert.Empty((await Do(retiredFlow, helper, "search_request", new() { ["rescue_code"] = second["rescue_code"]!.DeepClone() }))["rescue_requests"]!.AsArray());
        Assert.Equal("rescue_target_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => Do(retiredFlow, helper, "accept", new() { ["auth_id"] = second["auth_id"]!.DeepClone() }, "retired-accept"))).Code);
        await Do(retiredFlow, helper, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "frozen-start");
        await Do(retiredFlow, helper, "battle_finish", new() { ["battle_result_type"] = 1 }, "frozen-finish");
        await Do(retiredFlow, helper, "commit_rescue_result", new(), "frozen-report");
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task NativeSummonResultCompletesRescueAndReplaysWithoutDuplicateRewards(string prefix, bool permanent)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            Enable(builder);
            if (!permanent) return;
            var end = DateTimeOffset.UtcNow.AddDays(-1);
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnablePermanentRescue", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", end.AddMonths(-1).ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", end.ToString("O"));
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, requester);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,4803,5);", requester.Id);
        var post = await OkAsync(protocol, prefix + "/rescue/post_request", requester, Post(), "summon-post");
        await OkAsync(protocol, prefix + "/rescue/accept", helper, new() { ["auth_id"] = post["auth_id"]!.DeepClone() }, "summon-accept");
        await OkAsync(protocol, prefix + "/rescue/save_decks", helper, new() { ["decks"] = new JsonArray(new JsonObject
        { ["deck_id"] = 1, ["positions"] = new JsonArray(new JsonObject
            { ["pos"] = 1, ["unit_id"] = 4803, ["equipments"] = new JsonArray() }), ["auto_settings"] = null }) }, "summon-deck");
        var start = await OkAsync(protocol, prefix + "/rescue/battle_start", helper,
            new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "summon-start");
        var finish = new JsonObject
        {
            ["battle_result_type"] = 1,
            ["units"] = new JsonArray(start["decks"]![0]!["positions"]!.AsArray().OfType<JsonObject>().Select(position =>
                new JsonObject { ["pos"] = position["pos"]!.DeepClone(), ["unit_id"] = position["unit_id"]!.DeepClone(), ["hp"] = 1 }).ToArray()),
            ["summoned_units"] = new JsonArray(new JsonObject { ["summoner_unit_id"] = 4803, ["unit_id"] = 8701, ["hp"] = 0.5, ["life"] = 1 }),
            ["boss_info"] = new JsonObject()
        };
        var result = await OkAsync(protocol, prefix + "/rescue/battle_finish", helper, finish, "summon-finish");
        Assert.True(JsonNode.DeepEquals(result, await OkAsync(protocol, prefix + "/rescue/battle_finish", helper, finish, "summon-finish")));
        var claim = await OkAsync(protocol, prefix + "/rescue/commit_rescue_result", helper, new(), "summon-claim");
        Assert.True(JsonNode.DeepEquals(claim, await OkAsync(protocol, prefix + "/rescue/commit_rescue_result", helper, new(), "summon-claim")));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=8701;", helper.Id));
    }

    private static void Enable(IWebHostBuilder builder)
    {
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        builder.UseSetting("Events:EnableEventStageBattles", "true");
        builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
        builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-events-740-master-candidate-v2.json");
        builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-v1.json");
        builder.UseSetting("Events:ScheduleTime", "2026-08-10T12:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EventTopGroupId", "303");
        builder.UseSetting("Events:Definitions:0:EventGroupId", "3");
        builder.UseSetting("Events:Definitions:0:Key", "two-princesses");
        builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
        builder.UseSetting("Events:Definitions:0:Enabled", "true");
        builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-01T00:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-01T00:00:00+08:00");
        for (var index = 0; index < 15; index++) builder.UseSetting($"Events:Definitions:0:PublishedStageIds:{index}", (5003101 + index).ToString(CultureInfo.InvariantCulture));
        builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "true");
        builder.UseSetting("GameplayPublication:EnableRescue", "true");
        builder.UseSetting("Quest:EnablePublishedStages", "true");
        builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
        builder.UseSetting("Quest:EnableBattleStartBridge", "true");
        builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
        builder.UseSetting("Quest:EnableBattleSettlement", "true");
        builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
    }

    private static async Task SeedAsync(MercenarySupportTestScope scope, SupportTestSession user) => await scope.ExecuteAsync("""
        INSERT INTO event_release_revisions(revision_id,event_group_id,event_top_group_id,root_event_id,root_chapter_id,
            content_state,unlock_policy,published_stage_ids,published_episode_ids,created_at,
            resource_evidence_reference,resource_evidence_verified_at,protocol_evidence_reference,protocol_evidence_verified_at)
        VALUES('32000000-0000-0000-0000-000000000001',3,303,31,300300,40,0,
            ARRAY(SELECT generate_series(5003101,5003115)),ARRAY(SELECT generate_series(30030001,30030022)),NOW()-INTERVAL '30 days',
            'rescue-test-resource',NOW()-INTERVAL '30 days','rescue-test-protocol',NOW()-INTERVAL '30 days')
        ON CONFLICT DO NOTHING;
        INSERT INTO event_release_deployments(deployment_id,revision_id,event_group_id,starts_at,ends_at,published_at)
        VALUES('32000000-0000-0000-0000-000000000002','32000000-0000-0000-0000-000000000001',3,
            NOW()-INTERVAL '30 days',NOW()+INTERVAL '30 days',NOW()-INTERVAL '30 days') ON CONFLICT DO NOTHING;
        UPDATE players SET introduction_checkpoint=20 WHERE user_id=@user_id;
        INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,101,4) ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4;
        INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1) ON CONFLICT DO NOTHING;
        INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101) ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=101;
        INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at,updated_at)
        SELECT @user_id,stage,1,TRUE,0,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP FROM generate_series(5003101,5003114) stage ON CONFLICT DO NOTHING;
        INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
        VALUES(@user_id,100,100,0,CURRENT_TIMESTAMP) ON CONFLICT DO NOTHING;
        """, user.Id);

    private static JsonObject Post(int level = 0) => new() { ["target_battle_category"] = 1, ["target_battle_id"] = 5003115, ["target_battle_level"] = level, ["public_type"] = 1 };
    private static JsonObject Filter(params int[] ids) => new()
    {
        ["target_event_id"] = 31, ["target_battle_category"] = 1,
        ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(1), ["rescue_request_setting_ids"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) }
    };

    private static async Task<JsonObject> OkAsync(ProtocolTestClient protocol, string route, SupportTestSession user, JsonObject body, string? op = null)
    {
        var nativeBody = body.DeepClone().AsObject();
        nativeBody["user_id"] = user.Id;
        nativeBody["uuid"] = user.Uuid;
        var response = await protocol.PostEncryptedAsync(route, user.Key, nativeBody, user.UserId, user.Token, user.SessionId, operationId: op);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, user.Key);
    }
}
