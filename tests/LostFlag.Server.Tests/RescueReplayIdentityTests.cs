using System.Text.Json.Nodes;
using System.Net;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueReplayIdentityTests
{
    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", true)]
    public async Task NativeCopyWithZeroRequestIdResolvesOnlyOneOwnedReportedMatchingResult(string prefix, bool stringNumbers)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var other = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,101) ON CONFLICT DO NOTHING; " +
            "INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1) ON CONFLICT DO NOTHING; " +
            "DELETE FROM player_deck_positions WHERE user_id=@user_id; " +
            "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101);", requester.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var auth = await scope.ScalarAsync($$"""
            INSERT INTO player_rescue_requests(rescue_code,requester_user_id,accepted_user_id,
                target_event_id,target_battle_category,target_battle_id,target_battle_level,
                status,reward_committed,acceptor_snapshot,created_at,updated_at,accepted_at,completed_at)
            VALUES('copy-'||@user_id,@user_id,{{helper.Id}},111,1,5011116,0,3,FALSE,
                '{"active_deck_id":1,"decks":[{"deck_id":1,"positions":[{"pos":1,"unit_id":101,"equipments":[]}]}]}'::jsonb,
                NOW(),NOW(),NOW(),NOW()) RETURNING auth_id;
            """, requester.Id);
        var body = new JsonObject
        {
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["equipments"] = new JsonArray(), ["mercenary"] = null }),
            ["rescue_info"] = stringNumbers
                ? new JsonObject { ["request_auth_id"] = "0", ["accept_user_id"] = helper.UserId, ["is_assured"] = "1" }
                : new JsonObject { ["request_auth_id"] = 0, ["accept_user_id"] = helper.Id, ["is_assured"] = 1 }
        };
        async Task Denied(long user, int stage, string code) => Assert.Equal(code,
            (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(user, stage, body, CancellationToken.None))).Code);
        await Denied(requester.Id, 5011116, "rescue_requester_result_unavailable");
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET reward_committed=TRUE WHERE requester_user_id=@user_id;", requester.Id);
        var before = body.ToJsonString();
        var resolved = await flow.ValidateRequesterStartAsync(requester.Id, 5011116, body, CancellationToken.None);
        Assert.NotNull(resolved);
        Assert.Equal(auth, resolved.RequestAuthId);
        Assert.Equal(helper.Id, resolved.AcceptUserId);
        Assert.True(resolved.IsAssured);
        Assert.Equal(before, body.ToJsonString());
        var ticketDeck = new[] { new BattleDeckPositionSnapshot(1, 101) { RescueCompletion = resolved } };
        Assert.True(RescueFlowService.ValidateRequesterFinish(ticketDeck, body));
        Assert.Equal("rescue_requester_ticket_mismatch", Assert.Throws<ProtocolException>(() =>
            RescueFlowService.ValidateRequesterFinish(new[] { new BattleDeckPositionSnapshot(1, 101) }, body)).Code);
        await Denied(other.Id, 5011116, "rescue_requester_result_unavailable");
        await Denied(requester.Id, 5011117, "rescue_requester_result_unavailable");
        var info = body["rescue_info"]!.AsObject();
        info["accept_user_id"] = other.Id;
        await Denied(requester.Id, 5011116, "rescue_requester_result_unavailable");
        Assert.Equal("rescue_requester_ticket_mismatch", Assert.Throws<ProtocolException>(() => RescueFlowService.ValidateRequesterFinish(ticketDeck, body)).Code);
        info["accept_user_id"] = helper.Id;
        info["is_assured"] = 0;
        await Denied(requester.Id, 5011116, "invalid_rescue_requester_identity");
        info["is_assured"] = 1;
        body["deck"]![0]!["unit_id"] = 201;
        await Denied(requester.Id, 5011116, "rescue_requester_deck_mismatch");
        body["deck"]![0]!["unit_id"] = 101;
        body["deck"]![0]!["equipments"] = new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = 99 });
        await Denied(requester.Id, 5011116, "rescue_requester_deck_mismatch");
        body["deck"]![0]!["equipments"] = new JsonArray();
        body["deck"]![0]!["mercenary"] = new JsonObject { ["user_id"] = helper.Id, ["mercenary_id"] = 1, ["auth_id"] = 99 };
        await Denied(requester.Id, 5011116, "rescue_requester_deck_mismatch");
        body["deck"]![0]!["mercenary"] = null;
        body["deck"]!.AsArray().Add(body["deck"]![0]!.DeepClone());
        await Denied(requester.Id, 5011116, "rescue_requester_deck_mismatch");
        body["deck"]!.AsArray().RemoveAt(1);
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET target_battle_category=2 WHERE requester_user_id=@user_id;", requester.Id);
        await Denied(requester.Id, 5011116, "rescue_requester_result_unavailable");
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET target_battle_category=1 WHERE requester_user_id=@user_id;", requester.Id);
        // Exercise real encrypted quest handlers with a published test stage;
        // the native event identity above is tested without event-window setup.
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET target_battle_id=110110101 WHERE requester_user_id=@user_id;", requester.Id);
        async Task<JsonObject> Post(string route, JsonObject payload, string operation)
        {
            var response = await protocol.PostEncryptedAsync(prefix + route, requester.Key, payload, requester.UserId,
                requester.Token, requester.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, requester.Key);
        }
        var start = body.DeepClone().AsObject();
        start["user_id"] = requester.Id; start["uuid"] = requester.Uuid;
        start["stage_id"] = 110110101; start["prologue_unit_id"] = 101;
        var store = factory.Services.GetRequiredService<IBattleSettlementStore>();
        await Post("/quest/battle_start", start, "copy-start");
        var ticket = await store.GetTicketAsync(requester.Id, requester.SessionId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.Equal(auth, Assert.Single(ticket.Deck).RescueCompletion!.RequestAuthId);
        await Post("/quest/battle_start", start, "copy-start");
        Assert.Equal(ticket.TicketId, (await store.GetTicketAsync(requester.Id, requester.SessionId, DateTimeOffset.UtcNow, CancellationToken.None))!.TicketId);
        // The finish must use the frozen ticket, even if history changes later.
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET status=4 WHERE requester_user_id=@user_id;", requester.Id);
        var finish = new JsonObject
        {
            ["user_id"] = requester.Id, ["uuid"] = requester.Uuid, ["battle_result_type"] = 2,
            ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 0, ["life"] = 0 }),
            ["enemies"] = new JsonArray(new JsonObject { ["pos"] = 1, ["hp"] = 1 }, new JsonObject { ["pos"] = 3, ["hp"] = 1 }),
            ["summoned_units"] = new JsonArray(), ["rescue_info"] = info.DeepClone(), ["skip_stage_ids"] = new JsonArray()
        };
        Assert.Equal("1", (await Post("/quest/battle_finish", finish, "copy-finish"))["is_first_clear"]!.GetValue<string>());
        Assert.Equal("1", (await Post("/quest/battle_finish", finish, "copy-finish"))["is_first_clear"]!.GetValue<string>());
        Assert.Equal(0, (await store.GetStaminaAsync(requester.Id, CancellationToken.None)).ReservedStamina);
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET status=3,target_battle_id=5011116 WHERE requester_user_id=@user_id;", requester.Id);
        await scope.ExecuteAsync("INSERT INTO player_rescue_requests(rescue_code,requester_user_id,accepted_user_id,target_event_id," +
            "target_battle_category,target_battle_id,target_battle_level,status,reward_committed,acceptor_snapshot," +
            "created_at,updated_at,accepted_at,completed_at) SELECT rescue_code||'-second',requester_user_id,accepted_user_id," +
            "target_event_id,target_battle_category,target_battle_id,target_battle_level,status,reward_committed,acceptor_snapshot," +
            "created_at,updated_at,accepted_at,completed_at FROM player_rescue_requests WHERE requester_user_id=@user_id;", requester.Id);
        await Denied(requester.Id, 5011116, "rescue_requester_result_ambiguous");
        info["request_auth_id"] = auth;
        Assert.Equal(auth, (await flow.ValidateRequesterStartAsync(requester.Id, 5011116, body, CancellationToken.None))!.RequestAuthId);
        Assert.True(RescueFlowService.ValidateRequesterFinish(ticketDeck, body));
        info["request_auth_id"] = auth + 1;
        Assert.Equal("rescue_requester_ticket_mismatch", Assert.Throws<ProtocolException>(() => RescueFlowService.ValidateRequesterFinish(ticketDeck, body)).Code);
        info["request_auth_id"] = long.MaxValue;
        await Denied(requester.Id, 5011116, "rescue_requester_result_unavailable");
        // A bounded lookup must never pick one candidate from a truncated set.
        await scope.ExecuteAsync("INSERT INTO player_rescue_requests(rescue_code,requester_user_id,accepted_user_id,target_event_id," +
            "target_battle_category,target_battle_id,target_battle_level,status,reward_committed,acceptor_snapshot," +
            "created_at,updated_at,accepted_at,completed_at) SELECT r.rescue_code||'-history-'||n,requester_user_id,accepted_user_id," +
            "target_event_id,target_battle_category,target_battle_id,target_battle_level,status,reward_committed," +
            "jsonb_set(acceptor_snapshot,'{decks,0,positions,0,unit_id}','201'),created_at,updated_at,accepted_at,completed_at " +
            "FROM (SELECT * FROM player_rescue_requests WHERE requester_user_id=@user_id ORDER BY auth_id LIMIT 1) r CROSS JOIN generate_series(1,101) n;" +
            "UPDATE player_rescue_requests SET acceptor_snapshot=jsonb_set(acceptor_snapshot,'{decks,0,positions,0,unit_id}','201') WHERE requester_user_id=@user_id;", requester.Id);
        info["request_auth_id"] = 0;
        await Denied(requester.Id, 5011116, "rescue_requester_result_ambiguous");
    }

    [Theory]
    [InlineData("{\"request_auth_id\":0,\"accept_user_id\":20,\"is_assured\":0}")]
    [InlineData("{\"request_auth_id\":-1,\"accept_user_id\":20,\"is_assured\":1}")]
    [InlineData("{\"request_auth_id\":0,\"accept_user_id\":0,\"is_assured\":1}")]
    [InlineData("{\"request_auth_id\":0,\"accept_user_id\":20,\"is_assured\":2}")]
    [InlineData("{\"request_auth_id\":0,\"accept_user_id\":20}")]
    [InlineData("{\"request_auth_id\":0,\"accept_user_id\":20,\"is_assured\":1,\"extra\":1}")]
    [InlineData("{\"request_auth_id\":\"stale\",\"accept_user_id\":20,\"is_assured\":1}")]
    [InlineData("[]")]
    public void MalformedNativeIdentityDoesNotBypassFrozenTicket(string json)
    {
        var deck = new[] { new BattleDeckPositionSnapshot(1, 101) { RescueCompletion = new(10, 20, true) } };
        Assert.Equal("invalid_rescue_requester_identity", Assert.Throws<ProtocolException>(() =>
            RescueFlowService.ValidateRequesterFinish(deck, new JsonObject { ["rescue_info"] = JsonNode.Parse(json) })).Code);
    }

    [Fact]
    public void OrdinaryAndExplicitCompletionIdentitiesKeepTheirExistingMeaning()
    {
        var ordinary = new[] { new BattleDeckPositionSnapshot(1, 101) };
        Assert.False(RescueFlowService.ValidateRequesterFinish(ordinary, new JsonObject()));
        Assert.False(RescueFlowService.ValidateRequesterFinish(ordinary, new JsonObject { ["rescue_info"] = new JsonObject
            { ["request_auth_id"] = 0, ["accept_user_id"] = 0, ["is_assured"] = 0 } }));
        var frozen = new[] { ordinary[0] with { RescueCompletion = new(10, 20, true) } };
        Assert.True(RescueFlowService.ValidateRequesterFinish(frozen, new JsonObject { ["rescue_info"] = new JsonObject
            { ["request_auth_id"] = 10, ["accept_user_id"] = 20, ["is_assured"] = 0 } }));
    }
}
