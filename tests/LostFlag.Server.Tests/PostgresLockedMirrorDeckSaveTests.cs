using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresLockedMirrorDeckSaveTests
{
    [Theory]
    [InlineData("/api", "save_decks")]
    [InlineData("/api0000", "save_decks")]
    [InlineData("/api", "save_raid_decks")]
    [InlineData("/api0000", "save_raid_decks")]
    [InlineData("/api", "save_expedition_decks")]
    [InlineData("/api0000", "save_expedition_decks")]
    [InlineData("/api", "save_ruin_decks")]
    [InlineData("/api0000", "save_ruin_decks")]
    [InlineData("/api", "save_totalwar_decks")]
    [InlineData("/api0000", "save_totalwar_decks")]
    public async Task SwappingTwoMirrorUnitForLockedUnitKeepsSavedDeckUntilMirrorIsRemoved(
        string prefix, string route)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var gear = await scope.SeedAsync(session.Id);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=101", session.Id);
        JsonObject Body(int unitId, bool secondMirror)
        {
            var deck = route == "save_ruin_decks"
                ? RuinDeckPolicyTests.Deck(RuinDeckPolicyTests.First, 1, unitId, gear[0])
                : ExpeditionDeckPolicyTests.Deck(1, unitId, gear[0]);
            deck["positions"]![0]!["equipments"] = new JsonArray(
                new JsonObject { ["slot"] = 1, ["auth_id"] = gear[0] },
                new JsonObject { ["slot"] = 2, ["auth_id"] = secondMirror ? gear[1] : 0 },
                new JsonObject { ["slot"] = 3, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 4, ["auth_id"] = 0 });
            var body = new JsonObject
            {
                [route == "save_decks" ? "user_decks" : "decks"] = new JsonArray(deck)
            };
            if (route == "save_raid_decks") body["deck_group_id"] = 1;
            return body;
        }
        Task<ProtocolHttpResponse> Post(string path, JsonObject body, string? operation = null) =>
            protocol.PostEncryptedAsync(prefix + "/" + path, session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: operation);
        JsonObject Ok(ProtocolHttpResponse response)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Null(response.Envelope["error"]);
            return protocol.DecryptResponseBody(response, session.Key);
        }
        Ok(await Post("deck/" + route, Body(201, true), "source-two-mirrors"));
        var before = Ok(await Post("user/preload", new()));
        var ledger = await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id);
        var rejected = await Post("deck/" + route, Body(101, true), "replace-unit");
        Assert.Equal(HttpStatusCode.OK, rejected.StatusCode);
        var error = rejected.Envelope["error"]!;
        Assert.Equal("4200", error["code"]!.ToString());
        Assert.Equal("编队未保存", error["cap"]!.ToString());
        Assert.Contains("先卸下未解锁槽位上的镜子", error["mes"]!.ToString());
        Assert.Equal("50", Assert.Single(error["btns"]!.AsArray())!["type"]!.ToString());
        var errorBody = protocol.DecryptResponseBody(rejected, session.Key);
        Assert.Equal("invalid_deck_equipment_slot", errorBody["lostflag_error_reason"]!.ToString());
        Assert.Single(errorBody);
        var after = Ok(await Post("user/preload", new()));
        foreach (var key in new[] { "user_equipments", "user_decks", "user_ruin_decks",
            "user_totalwar_decks", "user_raid_decks", "user_expedition_decks" })
            Assert.True(JsonNode.DeepEquals(before[key], after[key]), key);
        Assert.Equal(ledger, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id));
        // Reuse the rejected operation ID: rejection must not freeze the invalid payload.
        Ok(await Post("deck/" + route, Body(101, false), "replace-unit"));
        Assert.Equal(4, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NULL", session.Id));
    }
}
