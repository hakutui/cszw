using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinRescueTests
{
    [Theory]
    [InlineData("/api", "cancel")]
    [InlineData("/api0000", "cancel")]
    [InlineData("/api", "expired")]
    [InlineData("/api0000", "expired")]
    [InlineData("/api", "cleaned")]
    [InlineData("/api0000", "cleaned")]
    public async Task InvalidatedCommissionCanBeDismissedAndReplacedWithoutSavingOrStarting(string prefix, string invalidation)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 222);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var mirrors = await Seed(scope, owner);
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/rescue/" + route, user.Key, body,
                user.UserId, user.Token, user.SessionId);
            Assert.True(response.Envelope["error"] is null, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, user.Key);
        }
        var post = await Run(owner, "post_request", Post(60));
        var identity = new JsonObject { ["auth_id"] = post["auth_id"]!.DeepClone() };
        var oldAuth = post["auth_id"]!.ToString();
        var deadline = long.Parse(post["rescue_request"]!["expires_at"]!.ToString());
        var serverTime = long.Parse(post["rescue_request"]!["server_time"]!.ToString());
        Assert.InRange(deadline - serverTime, 86399, 86401);
        Assert.Equal(deadline, long.Parse(post["user_rescue_request"]!["expires_at"]!.ToString()));
        await Run(helper, "accept", identity);
        var before = await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]) });
        var oldDeck = before["decks"]!.DeepClone();
        async Task<string> ReadPersistedDeck()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT deck_json::text FROM player_rescue_decks WHERE user_id=@user AND rescue_battle_type=2;", connection);
            command.Parameters.AddWithValue("user", helper.Id);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        var persistedBefore = await ReadPersistedDeck();
        var deckTime = await scope.ScalarAsync("SELECT EXTRACT(EPOCH FROM updated_at)::bigint FROM player_rescue_decks WHERE user_id=@user_id AND rescue_battle_type=2;", helper.Id);
        if (invalidation == "cancel")
            await Run(owner, "cancel_request", identity);
        else
        {
            var expiredAt = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow().AddHours(-24).AddSeconds(-1);
            await scope.ExecuteAsync($"UPDATE player_rescue_requests SET created_at=TO_TIMESTAMP({expiredAt.ToUnixTimeSeconds()}) WHERE requester_user_id=@user_id;", owner.Id);
            if (invalidation == "cleaned")
            {
                await using var connection = new NpgsqlConnection(scope.ConnectionString);
                await connection.OpenAsync();
                await RescueRequestExpiry.ExpireBatchAsync(connection, factory.Services.GetRequiredService<TimeProvider>().GetUtcNow(), default);
            }
        }
        // Invalid identity errors must retain their existing rejection path.
        var forged = await protocol.PostEncryptedAsync(prefix + "/rescue/save_decks", helper.Key,
            new JsonObject { ["auth_id"] = identity["auth_id"]!.DeepClone(),
                ["request_user_id"] = helper.Id, ["decks"] = Deck(201, 0) },
            helper.UserId, helper.Token, helper.SessionId);
        Assert.Equal("rescue_request_identity_mismatch", forged.Envelope["error"]!["code"]!.ToString());
        foreach (var explicitIdentity in new[] { false, true })
        foreach (var route in new[] { "save_decks", "battle_start" })
        {
            var body = route == "save_decks"
                ? new JsonObject { ["decks"] = Deck(201, 0) }
                : new JsonObject { ["deck_id"] = 1, ["stage_id"] = 0 };
            if (explicitIdentity) body["auth_id"] = identity["auth_id"]!.DeepClone();
            var response = await protocol.PostEncryptedAsync(prefix + "/rescue/" + route, helper.Key, body,
                helper.UserId, helper.Token, helper.SessionId);
            var error = response.Envelope["error"]!.AsObject();
            Assert.Equal("4200", error["code"]!.ToString());
            Assert.Equal("代行委托已失效", error["cap"]!.ToString());
            Assert.Contains("返回代行列表", error["mes"]!.ToString());
            Assert.Equal("50", error["btns"]![0]!["type"]!.ToString());
            Assert.Contains(error["reason"]!.ToString(), new[] { "rescue_request_missing", "rescue_request_unavailable" });
        }
        Assert.Equal(persistedBefore, await ReadPersistedDeck());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/save_decks' AND state='completed';", helper.Id));
        Assert.Equal(deckTime, await scope.ScalarAsync("SELECT EXTRACT(EPOCH FROM updated_at)::bigint FROM player_rescue_decks WHERE user_id=@user_id AND rescue_battle_type=2;", helper.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND amount>0;", helper.Id));
        var list = await Run(helper, "acceptable_request_list", new()
        {
            ["target_event_id"] = 661, ["target_battle_category"] = 3,
            ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(1, 2),
                ["rescue_request_setting_ids"] = new JsonArray() }
        });
        Assert.DoesNotContain(list["rescue_requests"]!.AsArray(), row => row!["auth_id"]!.ToString() == oldAuth);
        // Login/home and the list must remain usable after dismissing the failed request.
        helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
        owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix, owner.Uuid);
        var next = await Run(owner, "post_request", Post(60));
        await Run(helper, "accept", new() { ["auth_id"] = next["auth_id"]!.DeepClone() });
        var saved = await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]) });
        Assert.True(JsonNode.DeepEquals(oldDeck, saved["decks"]));
        await Run(helper, "battle_start", new() { ["deck_id"] = 1, ["stage_id"] = 0 });
        await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 });
        await Run(helper, "commit_rescue_result", new());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
    }
}
