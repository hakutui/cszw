using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed partial class PostgresRuinRescueTests
{
    [Theory]
    [InlineData("/api", 0)]
    [InlineData("/api0000", 0)]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    [InlineData("/api", 2)]
    [InlineData("/api0000", 2)]
    [InlineData("/api", 3)]
    [InlineData("/api0000", 3)]
    [InlineData("/api", 4)]
    [InlineData("/api0000", 4)]
    public async Task CommissionDoesNotOccupyAnotherRuinsDirectBattle(string prefix, int status)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Seed(scope, owner);
        var sequence = 0;
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, user.Key, body,
                user.UserId, user.Token, user.SessionId, operationId: operation ?? "cross-ruin-" + ++sequence);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, user.Key);
        }
        var posted = await Run(owner, "rescue/post_request", Post(70));
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        JsonObject? rescueOpening = null;
        if (status >= 1)
        {
            await Run(helper, "rescue/accept", identity);
            await Run(helper, "rescue/save_decks", new() { ["decks"] = Deck(201, 0) });
        }
        if (status >= 2)
            rescueOpening = await Run(helper, "rescue/battle_start", new() { ["deck_id"] = 1 });
        if (status >= 3)
            await Run(helper, "rescue/battle_finish", new() { ["battle_result_type"] = status == 3 ? 1 : 2 });
        Assert.Equal(status, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND reward_committed;", owner.Id));
        var directBody = new JsonObject { ["ruin_id"] = 101, ["ruin_level"] = 1, ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101,
                ["equipments"] = new JsonArray(), ["mercenary"] = null }) };
        if (status != 3)
        {
            var same = directBody.DeepClone().AsObject(); same["ruin_id"] = 107;
            var denied = await protocol.PostEncryptedAsync(prefix + "/ruin/battle_start", owner.Key, same,
                owner.UserId, owner.Token, owner.SessionId);
            Assert.Equal("rescue_request_in_progress", denied.Envelope["error"]!["reason"]!.ToString());
        }
        var direct = await Run(owner, "ruin/battle_start", directBody, "direct-start");
        var replayed = await Run(owner, "ruin/battle_start", directBody, "direct-start");
        Assert.True(JsonNode.DeepEquals(direct["prologues"], replayed["prologues"]));
        Assert.Equal(status == 2 ? 2 : 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));
        var top = await Run(owner, "ruin/top", new());
        Assert.Equal("0", top["is_battle_finished"]!.ToString());
        if (status == 2)
        {
            // Restore the helper after a requester login while both tickets exist.
            owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix, owner.Uuid);
            helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
            var resumed = await Run(helper, "rescue/battle_start", new() { ["deck_id"] = 1 });
            Assert.True(JsonNode.DeepEquals(rescueOpening!["prologues"], resumed["prologues"]));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND snapshot ? 'rescue_auth_id' AND completed_at IS NULL;", owner.Id));
            direct = await Run(owner, "ruin/battle_start", directBody, "direct-restart");
            await Run(helper, "rescue/battle_finish", new() { ["battle_result_type"] = 1 }, "rescue-win");
            await Run(helper, "rescue/commit_rescue_result", identity, "rescue-commit");
            await Run(helper, "rescue/commit_rescue_result", identity, "rescue-commit");
        }
        var win = await Run(owner, "ruin/battle_finish", new() { ["battle_result_type"] = 1 }, "direct-win");
        var replayedWin = await Run(owner, "ruin/battle_finish", new() { ["battle_result_type"] = 1 }, "direct-win");
        Assert.True(JsonNode.DeepEquals(win["first_achieve_rewards"], replayedWin["first_achieve_rewards"]));
        Assert.Equal(win["is_first_clear"]!.ToString(), replayedWin["is_first_clear"]!.ToString());
        await Run(owner, "ruin/exploration_start", new() { ["is_update"] = true });
        Assert.Equal(1, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=101;", owner.Id));
        Assert.Equal(101, await scope.ScalarAsync("SELECT (deck_json->'units'->0->>'unit_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=101;", owner.Id));
        if (status is 2 or 3)
        {
            Assert.Equal(70, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
            Assert.Equal(201, await scope.ScalarAsync("SELECT (deck_json->'units'->0->>'unit_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
        }
        else if (status == 0)
            await Run(owner, "rescue/cancel_request", identity);
        else
            await Run(helper, "rescue/cancel_accept", identity);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id AND ruin_id=101;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DirectVictoryAndRescueCancellationKeepIndependentTickets(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Seed(scope, owner);
        var sequence = 0;
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, user.Key, body,
                user.UserId, user.Token, user.SessionId, operationId: operation ?? "reverse-" + ++sequence);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, user.Key);
        }
        var posted = await Run(owner, "rescue/post_request", Post(70));
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        var body = new JsonObject { ["ruin_id"] = 101, ["ruin_level"] = 1, ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101,
                ["equipments"] = new JsonArray(), ["mercenary"] = null }) };
        await Run(owner, "ruin/battle_start", body);
        await Run(helper, "rescue/accept", identity);
        await Run(helper, "rescue/save_decks", new() { ["decks"] = Deck(201, 0) });
        await Run(helper, "rescue/battle_start", new() { ["deck_id"] = 1 });
        await Run(helper, "rescue/cancel_accept", identity);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL AND NOT(snapshot ? 'rescue_auth_id');", owner.Id));
        await Run(helper, "rescue/accept", identity);
        await Run(helper, "rescue/save_decks", new() { ["decks"] = Deck(201, 0) });
        await Run(helper, "rescue/battle_start", new() { ["deck_id"] = 1 });
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));
        await Run(owner, "ruin/battle_finish", new() { ["battle_result_type"] = 1 });
        var pending = await Run(owner, "ruin/top", new());
        Assert.Equal("101", pending["battle_finished_ruin_id"]!.ToString());
        await Run(helper, "rescue/battle_finish", new() { ["battle_result_type"] = 1 }, "reverse-rescue-win");
        pending = await Run(owner, "ruin/top", new());
        Assert.Equal("101", pending["battle_finished_ruin_id"]!.ToString());
        await Run(owner, "ruin/exploration_start", new() { ["is_update"] = true });
        await Run(helper, "rescue/commit_rescue_result", identity, "reverse-commit");
        await Run(helper, "rescue/commit_rescue_result", identity, "reverse-commit");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type=0 AND snapshot ? 'rescue_auth_id';", owner.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type=1;", owner.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(71, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id;", helper.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PendingCommissionExplainsRuinStartWithoutCreatingBattleOrBorrow(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion:221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        await Seed(scope,owner);
        var flow=factory.Services.GetRequiredService<RescueFlowService>();
        var posted=await flow.ExecuteAsync(owner.StoreSession,"post_request",Post(70),"pending-commission",
            DateTimeOffset.UtcNow,default,supportsRuinRescue:true);
        var body=new JsonObject { ["ruin_id"]=107,["ruin_level"]=1,["prologue_unit_id"]=101,
            ["deck"]=new JsonArray(new JsonObject { ["pos"]=1,["unit_id"]=101,
                ["equipments"]=new JsonArray(),["mercenary"]=null }) };
        var response=await protocol.PostEncryptedAsync(prefix+"/ruin/battle_start",owner.Key,body,
            owner.UserId,owner.Token,owner.SessionId);
        Assert.Equal("4200",response.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("遗迹挑战未开始",response.Envelope["error"]!["cap"]!.ToString());
        Assert.Equal("rescue_request_in_progress",response.Envelope["error"]!["reason"]!.ToString());
        Assert.Equal("50",response.Envelope["error"]!["btns"]![0]!["type"]!.ToString());
        Assert.Equal("这个关卡已有委托，请先完成或取消后再发布。",response.Envelope["error"]!["mes"]!.ToString());
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;",owner.Id));
        Assert.Equal(0,await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;",owner.Id));
        Assert.Equal(1,await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND status=0 AND NOT reward_committed;",owner.Id));
        await flow.ExecuteAsync(owner.StoreSession,"cancel_request",new() { ["auth_id"]=posted["auth_id"]!.DeepClone() },
            "cancel-pending",DateTimeOffset.UtcNow,default,supportsRuinRescue:true);
        var resumed=await protocol.PostEncryptedAsync(prefix+"/ruin/battle_start",owner.Key,body,
            owner.UserId,owner.Token,owner.SessionId);
        Assert.True(resumed.StatusCode==System.Net.HttpStatusCode.OK,resumed.Envelope.ToJsonString());
        var finish=await protocol.PostEncryptedAsync(prefix+"/ruin/battle_finish",owner.Key,
            new() { ["battle_result_type"]=2 },owner.UserId,owner.Token,owner.SessionId);
        Assert.True(finish.StatusCode==System.Net.HttpStatusCode.OK,finish.Envelope.ToJsonString());
        await scope.ExecuteAsync("INSERT INTO player_ruin_progress(user_id,ruin_id,max_level) " +
            "VALUES(@user_id,107,70) ON CONFLICT(user_id,ruin_id) DO UPDATE SET max_level=70;",owner.Id);
        var cleared=await Assert.ThrowsAsync<ProtocolException>(()=>flow.ExecuteAsync(owner.StoreSession,
            "post_request",Post(70),"cleared-commission",DateTimeOffset.UtcNow,default,supportsRuinRescue:true));
        Assert.Equal("rescue_target_already_cleared",cleared.Code);
        Assert.Equal("这个关卡已经通关，不能发布采配委托。",cleared.Message);
        body["ruin_id"]=101;
        var other=await protocol.PostEncryptedAsync(prefix+"/ruin/battle_start",owner.Key,body,
            owner.UserId,owner.Token,owner.SessionId);
        Assert.True(other.StatusCode==System.Net.HttpStatusCode.OK,other.Envelope.ToJsonString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeRuinCategoryGateReachesEncryptedPreload(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            Enable(builder);
            var start = DateTimeOffset.UtcNow.AddDays(-1);
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRuin", "true");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var response = await protocol.PostEncryptedAsync(prefix + "/user/preload", owner.Key,
            new JsonObject(), owner.UserId, owner.Token, owner.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var settings = protocol.DecryptResponseBody(response, owner.Key)["game_settings"]!.AsArray();
        var ruin = Assert.Single(settings, row =>
            row!["key_category"]!.GetValue<string>() == "rescue_category_start_date" &&
            row["key_id"]!.GetValue<string>() == "3")!;
        Assert.Equal("1", ruin["value"]!.GetValue<string>());
        Assert.Single(settings, row => row!["key_category"]!.GetValue<string>() == "rescue_category_start_date" &&
            row["key_id"]!.GetValue<string>() == "0");
        Assert.Equal(settings.Count, settings.Select(row => row!["id"]!.GetValue<string>()).Distinct().Count());
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(2, true, false)]
    [InlineData(1, false, true)]
    [InlineData(2, true, true)]
    public async Task RuinDiscoveryAndAuthAcceptanceRequire197AndKeepPublicFriendPermissions(int publicType, bool friend, bool blocked)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await Seed(scope, owner);
        if (friend || blocked)
            await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,low_user_blocked,revision) VALUES({Math.Min(owner.Id, helper.Id)},{Math.Max(owner.Id, helper.Id)},{(friend && !blocked ? "TRUE" : "FALSE")},{(blocked ? "TRUE" : "FALSE")},'friend-relationships-local/v1');", owner.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow; var sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, bool supports, string? operation = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body, operation ?? "version-" + ++sequence, now, default, supports);
        var post = Post(60); post["public_type"] = publicType;
        var posted = await Run(owner, "post_request", post, true, "posted");
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        var code = new JsonObject { ["rescue_code"] = posted["rescue_request"]!["rescue_code"]!.DeepClone() };
        var filter = new JsonObject { ["target_event_id"] = 661, ["target_battle_category"] = 3,
            ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(publicType),
                ["rescue_request_setting_ids"] = new JsonArray() } };
        Assert.Empty((await Run(helper, "acceptable_request_list", filter, false))["rescue_requests"]!.AsArray());
        Assert.Empty((await Run(helper, "search_request", code, false))["rescue_requests"]!.AsArray());
        Assert.Empty((await Run(owner, "request_list", new(), false))["user_rescue_requests"]!.AsArray());
        Assert.Equal("ruin_rescue_client_required", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(owner, "post_request", post, false, "posted"))).Code);
        Assert.Equal("ruin_rescue_client_required", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(helper, "accept", identity, false))).Code);
        var visible = !blocked && (publicType == 1 || friend);
        Assert.Equal(visible ? 1 : 0, (await Run(helper, "acceptable_request_list", filter, true))["rescue_requests"]!.AsArray().Count);
        var projected = filter.DeepClone().AsObject(); projected["target_event_id"] = 9_001_071;
        Assert.Equal(visible ? 1 : 0, (await Run(helper, "acceptable_request_list", projected, true))["rescue_requests"]!.AsArray().Count);
        projected["filter_condition"]!["rescue_request_setting_ids"] = new JsonArray(
            NativeRescueRequestSettingCatalog.Instance.PublishedSettings(false, true).Single(row =>
                row.BattleCategory == 3 && row.BattleId == 107 && row.LevelMin <= 60 && row.LevelMax >= 60).Id);
        Assert.Equal(visible ? 1 : 0, (await Run(helper, "acceptable_request_list", projected, true))["rescue_requests"]!.AsArray().Count);
        // Actual shipped197 request builder hardcodes friend filter [2] for
        // ruins. Public rows must still appear without exposing private rows.
        projected["filter_condition"]!["public_types"] = new JsonArray(2);
        Assert.Equal(visible ? 1 : 0, (await Run(helper, "acceptable_request_list", projected, true))["rescue_requests"]!.AsArray().Count);
        projected["target_event_id"] = 9_001_081;
        Assert.Empty((await Run(helper, "acceptable_request_list", projected, true))["rescue_requests"]!.AsArray());
        Assert.Equal(visible ? 1 : 0, (await Run(helper, "search_request", code, true))["rescue_requests"]!.AsArray().Count);
        var wrongEvent = filter.DeepClone().AsObject(); wrongEvent["target_event_id"] = 0;
        Assert.Empty((await Run(helper, "acceptable_request_list", wrongEvent, true))["rescue_requests"]!.AsArray());
        var wrongCategory = filter.DeepClone().AsObject(); wrongCategory["target_battle_category"] = 1;
        Assert.Equal(visible ? 1 : 0, (await Run(helper, "acceptable_request_list", wrongCategory, true))["rescue_requests"]!.AsArray().Count);
        if (!visible)
        {
            Assert.Equal("rescue_request_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
                Run(helper, "accept", identity, true))).Code);
            return;
        }
        await Run(helper, "accept", identity, true, "accepted");
        Assert.Equal("ruin_rescue_client_required", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(helper, "accept", identity, false, "accepted"))).Code);
        Assert.NotNull((await Run(helper, "accepted_request_detail", identity, false))["rescue_request"]);
        await Run(helper, "cancel_accept", new(), false);
        Assert.Equal(0, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task Shipped197FriendFilterDiscoversAndAcceptsPublicCommissionsAcrossAll16DeepRuins(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var legacy = new ProtocolTestClient(factory.CreateClient(), clientVersion: 219);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Seed(scope, owner);
        var sequence = 0;
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, ProtocolTestClient? client = null)
        {
            var response = await (client ?? protocol).PostEncryptedAsync(prefix + "/rescue/" + route,
                user.Key, body, user.UserId, user.Token, user.SessionId, operationId: "native-discovery-" + ++sequence);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            return (client ?? protocol).DecryptResponseBody(response, user.Key);
        }
        var targets = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(false, true)
            .Where(row => row.BattleCategory == 3 && row.BattleId is >= 107 and <= 122 &&
                row.LevelMin <= 51 && row.LevelMax >= 51).ToArray();
        Assert.Equal(16, targets.Length);
        foreach (var target in targets)
        {
            var body = Post(51); body["target_battle_id"] = target.BattleId; body["target_event_id"] = target.EventId;
            var posted = await Run(owner, "post_request", body);
            Assert.True(RescueFlowService.IsNativeRescueCode(posted["rescue_code"]!.GetValue<string>()));
            var filter = new JsonObject
            {
                ["target_event_id"] = target.BattleId <= 6 ? 0 : 9_000_001 + target.BattleId * 10,
                ["target_battle_category"] = 3,
                ["filter_condition"] = new JsonObject
                {
                    ["public_types"] = new JsonArray(2),
                    ["rescue_request_setting_ids"] = new JsonArray(target.Id)
                }
            };
            Assert.Empty((await Run(helper, "acceptable_request_list", filter, legacy))["rescue_requests"]!.AsArray());
            var request = Assert.Single((await Run(helper, "acceptable_request_list", filter))["rescue_requests"]!.AsArray())!;
            Assert.Equal(posted["auth_id"]!.ToString(), request["auth_id"]!.ToString());
            Assert.Equal(target.BattleId.ToString(), request["target_battle_id"]!.ToString());
            await Run(helper, "accept", new() { ["auth_id"] = request["auth_id"]!.DeepClone() });
            Assert.Equal(helper.Id, await scope.ScalarAsync("SELECT accepted_user_id FROM player_rescue_requests " +
                $"WHERE auth_id={request["auth_id"]};", owner.Id));
            await Run(helper, "cancel_accept", new());
        }
    }

    [Theory]
    [InlineData(1, 0, 10, "/api")]
    [InlineData(6, 0, 10, "/api0000")]
    [InlineData(101, 451, 10, "/api")]
    [InlineData(102, 491, 10, "/api0000")]
    [InlineData(107, 661, 50, "/api")]
    [InlineData(107, 661, 50, "/api0000")]
    public async Task ShallowTargetsCannotPublishOrBeRediscoveredWhileAcceptedLegacySnapshotsCanFinish(
        int ruin, int eventId, int level, string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Seed(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow; var sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body) =>
            flow.ExecuteAsync(user.StoreSession, route, body, "all-ruin-" + ++sequence, now, default, supportsRuinRescue: true);
        var body = Post(level); body["target_event_id"] = eventId; body["target_battle_id"] = ruin;
        Assert.Equal("rescue_target_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(owner, "post_request", body))).Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));

        // Capture real requester/acceptor data, then seed the shallow row that an
        // older server could have retained. No new shallow post or accept occurs.
        var posted = await Run(owner, "post_request", Post(60));
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        await Run(helper, "accept", identity);
        await Run(helper, "save_decks", new() { ["decks"] = Deck(201, 0) });
        var catalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
        var frozenRuin = new JsonObject
        {
            ["definition"] = JsonSerializer.SerializeToNode(catalog.Resolve(ruin, level)),
            ["first_rewards_by_level"] = JsonSerializer.SerializeToNode(Enumerable.Range(1, level)
                .ToDictionary(candidate => candidate, candidate => catalog.Resolve(ruin, candidate).FirstRewards))
        };
        await scope.ExecuteAsync($"UPDATE player_rescue_requests SET target_event_id={eventId}," +
            $"target_battle_id={ruin},target_battle_level={level},status=0,accepted_user_id=NULL,accepted_at=NULL," +
            "created_at=GREATEST(NOW()-INTERVAL '23 hours 59 minutes'," +
            "date_trunc('day',NOW()-INTERVAL '20 hours','UTC')+INTERVAL '20 hours'-INTERVAL '1 second')," +
            $"requester_snapshot=jsonb_set(requester_snapshot,'{{ruin_info}}','{frozenRuin.ToJsonString().Replace("'", "''")}'::jsonb) " +
            "WHERE requester_user_id=@user_id;", owner.Id);
        var settingId = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(false, true).Single(row =>
            row.BattleCategory == 3 && row.BattleId == ruin && row.LevelMin <= level && row.LevelMax >= level).Id;
        var filter = new JsonObject { ["target_event_id"] = eventId, ["target_battle_category"] = 3,
            ["filter_condition"] = new JsonObject { ["rescue_request_setting_ids"] = new JsonArray(settingId),
                ["public_types"] = new JsonArray(1) } };
        Assert.Empty((await Run(helper, "acceptable_request_list", filter))["rescue_requests"]!.AsArray());
        var projected = filter.DeepClone().AsObject();
        projected["target_event_id"] = ruin <= 6 ? 0 : 9_000_001 + ruin * 10;
        Assert.Empty((await Run(helper, "acceptable_request_list", projected))["rescue_requests"]!.AsArray());
        Assert.Empty((await Run(helper, "search_request", new() { ["rescue_code"] = posted["rescue_code"]!.DeepClone() }))["rescue_requests"]!.AsArray());
        Assert.Equal("rescue_target_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(helper, "accept", identity))).Code);
        Assert.Equal("rescue_target_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(owner, "sos", new() { ["auth_ids"] = new JsonArray(posted["auth_id"]!.DeepClone()) }))).Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));

        await scope.ExecuteAsync($"UPDATE player_rescue_requests SET status=1,accepted_user_id={helper.Id},accepted_at=NOW() " +
            "WHERE requester_user_id=@user_id;", owner.Id);
        var battle = await Run(helper, "battle_start", new() { ["deck_id"] = 1 });
        Assert.Equal("201", battle["prologues"]!["ally"]!["unit_id"]!.ToString());
        Assert.Equal(ruin, await scope.ScalarAsync("SELECT ruin_id FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));
        await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 });
        await Run(helper, "commit_rescue_result", new());
        Assert.Equal(level, await scope.ScalarAsync($"SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id={ruin};", owner.Id));
        Assert.Equal(201, await scope.ScalarAsync($"SELECT (deck_json->'units'->0->>'unit_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id={ruin};", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
        Assert.Equal(100, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task VictoryAwardsPublisherAndGarrisonsWinningOwnedDeckExactlyOnce(string prefix, bool guest)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var publisher = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var mirrors = await Seed(scope, publisher);
        JsonObject? guestChoice = null;
        SupportTestSession? lender = null;
        if (guest)
        {
            lender = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,12001,5,50);", lender.Id);
            await PostgresGameplayMercenaryTests.Save(factory.Services, lender, 12001);
            var low = Math.Min(publisher.Id, lender.Id); var high = Math.Max(publisher.Id, lender.Id);
            await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) VALUES({low},{high},TRUE,'friend-relationships-local/v1');", publisher.Id);
        }
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow;
        var sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body.DeepClone().AsObject(), operation ?? "ruin-" + ++sequence, now, default, supportsRuinRescue: true);
        var posted = await Run(publisher, "post_request", Post(60));
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", publisher.Id));
        var ruinStore = factory.Services.GetRequiredService<PostgresRuinExplorationStore>();
        var top = await ruinStore.ExecuteAsync(publisher.StoreSession, "top", new(), null, now, default);
        Assert.Single(top["user_rescue_requests"]!.AsArray());
        Assert.Equal("rescue_request_in_progress", (await Assert.ThrowsAsync<ProtocolException>(() => Run(publisher, "post_request", Post(70)))).Code);
        await Run(helper, "accept", identity);
        var detail = await Run(helper, "accepted_request_detail", identity);
        Assert.Equal("2", Assert.Single(detail["request_user_artifact_modules"]!.AsArray())!["current_level"]!.ToString());
        await scope.ExecuteAsync("UPDATE player_artifact_modules SET current_level=3 WHERE user_id=@user_id;", publisher.Id);
        Assert.True(JsonNode.DeepEquals(detail["request_user_artifact_modules"],
            (await Run(helper, "accepted_request_detail", identity))["request_user_artifact_modules"]));
        if (guest)
        {
            var list = await Run(helper, "mercenary_list_for_accept", new());
            var support = list["mercenaries"]!.AsArray().OfType<JsonObject>().First(row => row["mercenary_info"]!["unit_id"]!.ToString() == "12001");
            guestChoice = new JsonObject { ["deck_id"] = 1, ["pos"] = 6,
                ["mercenary_id"] = int.Parse(support["mercenary_id"]!.ToString()), ["auth_id"] = int.Parse(support["auth_id"]!.ToString()) };
        }
        var edit = new JsonObject { ["decks"] = Deck(201, mirrors[0]) };
        if (guestChoice is not null) edit["mercenary"] = guestChoice;
        await Run(helper, "save_decks", edit);
        if (lender is not null)
            await scope.ExecuteAsync("UPDATE player_units SET level=70 WHERE user_id=@user_id AND unit_id=12001;", lender.Id);
        var started = await Run(helper, "battle_start", new() { ["deck_id"] = 1, ["prologue_unit_id"] = 201 }, "ruin-start");
        Assert.Equal("201", started["prologues"]!["ally"]!["unit_id"]!.ToString());
        Assert.True(JsonNode.DeepEquals(started, await Run(helper, "battle_start", new() { ["deck_id"] = 1, ["prologue_unit_id"] = 201 }, "ruin-start")));
        // Publisher login does not retire somebody else's live rescue battle.
        await MercenarySupportTestScope.LoginAsync(protocol, prefix, publisher.Uuid);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", publisher.Id));
        helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
        var resumed = await Run(helper, "battle_start", new() { ["deck_id"] = 1, ["prologue_unit_id"] = 201 }, "ruin-resume");
        Assert.True(JsonNode.DeepEquals(started["prologues"], resumed["prologues"]));
        if (guest)
            Assert.Equal(50, await scope.ScalarAsync("SELECT (snapshot->'mercenary'->'mercenary_info'->>'level')::bigint FROM player_ruin_battles WHERE user_id=@user_id;", publisher.Id));
        var victories = await Task.WhenAll(
            Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 }, "ruin-win"),
            Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 }, "ruin-win"));
        var victory = victories[0];
        Assert.True(JsonNode.DeepEquals(victory, victories[1]));
        Assert.Equal(60, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=107;", publisher.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(201, await scope.ScalarAsync("SELECT (deck_json->'units'->0->>'unit_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", publisher.Id));
        Assert.Equal(mirrors[0], await scope.ScalarAsync("SELECT (deck_json->'units'->0->'equipments'->0->>'auth_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", publisher.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT jsonb_array_length(deck_json->'units') FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", publisher.Id));
        Assert.Equal(60, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id AND ruin_id=107;", publisher.Id));
        Assert.Equal(guest ? 1 : 0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND mode='ruin' AND settled_at IS NOT NULL;", publisher.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id AND reward_point=100;", helper.Id));
        Assert.True(JsonNode.DeepEquals(victory, await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 }, "ruin-win")));
        await Run(helper, "commit_rescue_result", identity, "ruin-report");
        await Run(helper, "commit_rescue_result", identity, "ruin-report");
        Assert.Equal(100, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal("rescue_target_already_cleared", (await Assert.ThrowsAsync<ProtocolException>(() => Run(publisher, "post_request", Post(60)))).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureOrWithdrawalCannotAwardOrReplaceExploration(bool withdraw)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var mirrors = await Seed(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow; var sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body) => flow.ExecuteAsync(user.StoreSession, route, body, "failure-" + ++sequence, now, default, supportsRuinRescue: true);
        var post = await Run(owner, "post_request", Post(60));
        await Run(helper, "accept", new() { ["auth_id"] = post["auth_id"]!.DeepClone() });
        await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]) });
        await scope.ExecuteAsync($"UPDATE player_equipments SET user_id={helper.Id} " +
            "WHERE user_id=@user_id AND auth_id=@auth_id;", owner.Id, mirrors[0]);
        await Assert.ThrowsAsync<ProtocolException>(() => Run(helper, "battle_start", new() { ["deck_id"] = 1 }));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;", owner.Id));
        await scope.ExecuteAsync($"UPDATE player_equipments SET user_id={owner.Id} " +
            "WHERE user_id=@user_id AND auth_id=@auth_id;", helper.Id, mirrors[0]);
        await Run(helper, "battle_start", new() { ["deck_id"] = 1 });
        await Run(helper, withdraw ? "cancel_accept" : "battle_finish", withdraw ? new() : new() { ["battle_result_type"] = 2 });
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_explorations WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));
        if (!withdraw)
        {
            Assert.Equal("rescue_request_in_progress", (await Assert.ThrowsAsync<ProtocolException>(() =>
                Run(owner, "post_request", Post(70)))).Code);
            await Run(helper, "save_decks", new() { ["decks"] = Deck(101, 0) });
            await Run(helper, "battle_start", new() { ["deck_id"] = 1 });
            await Run(helper, "cancel_accept", new());
        }
        await Run(helper, "accept", new() { ["auth_id"] = post["auth_id"]!.DeepClone() });
        await Run(helper, "battle_start", new() { ["deck_id"] = 1 });
        await Run(helper, "battle_retire", new());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", owner.Id));
    }

    [Fact]
    public async Task HigherVictorySettlesPreviousRunBeforeReplacingItsDeck()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await Seed(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow; var sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body) => flow.ExecuteAsync(user.StoreSession, route, body, "replace-" + ++sequence, now, default, supportsRuinRescue: true);
        async Task Win(int level, int unit)
        {
            var post = await Run(owner, "post_request", Post(level));
            await Run(helper, "accept", new() { ["auth_id"] = post["auth_id"]!.DeepClone() });
            await Run(helper, "save_decks", new() { ["decks"] = Deck(unit, 0) });
            await Run(helper, "battle_start", new() { ["deck_id"] = 1 });
            if (level == 60)
            {
                await scope.ExecuteAsync("UPDATE player_ruin_explorations SET run_id=gen_random_uuid() WHERE user_id=@user_id;", owner.Id);
                Assert.Equal("rescue_request_changed", (await Assert.ThrowsAsync<ProtocolException>(() =>
                    Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 }))).Code);
                Assert.Equal(51, await scope.ScalarAsync("SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
                Assert.Equal(51, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id;", owner.Id));
                await scope.ExecuteAsync("UPDATE player_ruin_explorations SET run_id=(SELECT NULLIF(snapshot->>'previous_run_id','')::uuid " +
                    "FROM player_ruin_battles WHERE user_id=@user_id ORDER BY battle_sequence DESC LIMIT 1) WHERE user_id=@user_id;", owner.Id);
            }
            await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 });
            await Run(helper, "commit_rescue_result", new());
        }
        await Win(51, 101);
        await scope.ExecuteAsync("UPDATE player_ruin_explorations SET started_at=started_at-INTERVAL '24 hours',reward_at=reward_at-INTERVAL '24 hours' WHERE user_id=@user_id;", owner.Id);
        await Win(60, 201);
        Assert.Equal(60, await scope.ScalarAsync("SELECT ruin_level FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
        Assert.Equal(201, await scope.ScalarAsync("SELECT (deck_json->'units'->0->>'unit_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id;", owner.Id));
        Assert.True(await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id;", owner.Id) > 0);
        Assert.Equal(60, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id;", owner.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativePartialSaveAndLegacyHomeRestoreHaveTimelinesForAllSevenDecks(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Seed(scope, owner);
        await scope.ExecuteAsync("INSERT INTO player_decks(user_id,deck_id) SELECT @user_id,id " +
            "FROM generate_series(2,7)id ON CONFLICT DO NOTHING;", owner.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var sequence = 0;
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, user.Key, body,
                user.UserId, user.Token, user.SessionId, operationId: operation ?? "timeline-" + ++sequence);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, user.Key);
        }
        var posted = await Run(owner, "rescue/post_request", Post(60));
        var accepted = await Run(helper, "rescue/accept", new() { ["auth_id"] = posted["auth_id"]!.DeepClone() });
        AssertNativeTimelines(accepted["decks"]!.AsArray());
        var auto = new JsonObject
        {
            ["auto_loop_start"] = 2, ["auto_loop_end"] = 20, ["auto_timeline_skip_setting"] = 1,
            ["auto_timeline"] = new JsonArray(Enumerable.Range(1, 24).Select(id => (JsonNode)new JsonObject
            { ["id"] = id, ["pos"] = id <= 6 ? id : 0, ["auto_setting"] = id <= 6 ? 12 : 10 }).ToArray())
        };
        var body = new JsonObject { ["is_not_recalculate"] = 0, ["decks"] = new JsonArray(new JsonObject
        {
            ["deck_id"] = 1, ["ruin_id"] = 107, ["auto_settings"] = auto,
            ["positions"] = new JsonArray(Enumerable.Range(1, 6).Select(pos => (JsonNode)new JsonObject
            {
                ["pos"] = pos, ["unit_id"] = pos == 1 ? 201 : 0,
                ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot => (JsonNode)new JsonObject
                { ["slot"] = slot, ["auth_id"] = 0 }).ToArray())
            }).ToArray())
        }) };
        var saved = await Run(helper, "rescue/save_decks", body, "native-partial-save");
        AssertNativeTimelines(saved["decks"]!.AsArray());
        var custom = saved["decks"]![0]!["auto_settings"]!.DeepClone();
        Assert.Equal("2", custom["auto_loop_start"]!.ToString());
        Assert.Equal("12", custom["auto_timeline"]![0]!["auto_setting"]!.ToString());
        Assert.Equal(6, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests r, " +
            "LATERAL jsonb_array_elements(r.acceptor_snapshot->'decks')d WHERE r.accepted_user_id=@user_id " +
            "AND d->'auto_settings'='null'::jsonb;", helper.Id));
        // Existing completed receipts also contain the six null settings. Repair
        // only the returned copy; neither retry nor login should mutate the row.
        await scope.ExecuteAsync("UPDATE player_operations SET response_json=(SELECT jsonb_set(response_json::jsonb," +
            "'{decks}',jsonb_agg(CASE WHEN d->>'deck_id'='1' THEN d ELSE jsonb_set(d,'{auto_settings}','null'::jsonb) END))::text " +
            "FROM jsonb_array_elements(response_json::jsonb->'decks')d) " +
            "WHERE user_id=@user_id AND route='rescue/save_decks';", helper.Id);
        var replayed = await Run(helper, "rescue/save_decks", body, "native-partial-save");
        Assert.True(JsonNode.DeepEquals(saved, replayed));
        helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
        var home = await Run(helper, "user/home", new());
        var suspended = home["suspended_rescue_accept_info"]!;
        AssertNativeTimelines(suspended["decks"]!.AsArray());
        AssertNativeTimelines(suspended["user_rescue_accept_status"]!["deck_info"]!["decks"]!.AsArray());
        Assert.True(JsonNode.DeepEquals(custom, suspended["decks"]![0]!["auto_settings"]));
        Assert.Equal(6, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations o, " +
            "LATERAL jsonb_array_elements(o.response_json::jsonb->'decks')d WHERE o.user_id=@user_id " +
            "AND o.route='rescue/save_decks' AND d->'auto_settings'='null'::jsonb;", helper.Id));
        await Run(helper, "rescue/battle_start", new() { ["deck_id"] = 1 });
        await Run(helper, "rescue/battle_finish", new() { ["battle_result_type"] = 1 });
        Assert.Equal(201, await scope.ScalarAsync("SELECT (deck_json->'units'->0->>'unit_id')::bigint " +
            "FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id=107;", owner.Id));
    }

    private static void AssertNativeTimelines(JsonArray decks, int expectedCount = 7)
    {
        Assert.Equal(expectedCount, decks.Count);
        foreach (var deck in decks.OfType<JsonObject>())
        {
            var settings = Assert.IsType<JsonObject>(deck["auto_settings"]);
            Assert.Equal(deck["deck_id"]!.ToString(), settings["deck_id"]!.ToString());
            Assert.Equal(24, settings["auto_timeline"]!.AsArray().Count);
            Assert.All(settings["auto_timeline"]!.AsArray(), row => Assert.NotNull(row));
            Assert.InRange(int.Parse(settings["auto_loop_start"]!.ToString()), 1, 24);
        }
    }

    private static void Enable(IWebHostBuilder builder)
    {
        builder.UseSetting("GameplayPublication:EnableRescue", "true");
        builder.UseSetting("GameplayPublication:EnableRescueRuin", "true");
        builder.UseSetting("Ruin:EnableExploration", "true");
        builder.UseSetting("NpcRescue:Enabled", "false");
    }

    private static async Task<int[]> Seed(MercenarySupportTestScope scope, SupportTestSession owner)
    {
        var mirrors = await scope.SeedAsync(owner.Id);
        await scope.ExecuteAsync("UPDATE players SET introduction_checkpoint=20 WHERE user_id=@user_id;" +
            "INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1) ON CONFLICT DO NOTHING;" +
            "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101) " +
            "ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=101;", owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_artifact_modules(user_id,artifact_module_id,stock_num,current_level,got_at,updated_at) " +
            "VALUES(@user_id,10101101,0,2,NOW(),NOW());", owner.Id);
        return mirrors;
    }

    private static JsonObject Post(int level) => new() { ["target_event_id"] = 661, ["target_battle_category"] = 3,
        ["target_battle_id"] = 107, ["target_battle_level"] = level, ["public_type"] = 1, ["rescue_battle_type"] = 2 };
    private static JsonArray Deck(int unit, int mirror) => new(new JsonObject { ["deck_id"] = 1, ["auto_settings"] = null, ["positions"] = new JsonArray(
        new JsonObject { ["pos"] = 1, ["unit_id"] = unit, ["equipments"] = mirror == 0 ? new JsonArray() :
            new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = mirror }) }) });
}
