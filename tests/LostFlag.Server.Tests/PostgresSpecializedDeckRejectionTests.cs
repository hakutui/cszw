using System.Net;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSpecializedDeckRejectionTests
{
    [Theory]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    public async Task LockedMirrorLeavesSavedStateIntactAndCorrectedRetryCanSave(string prefix, bool ruin)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var other = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var own = await scope.SeedAsync(session.Id);
        var foreign = (await scope.SeedAsync(other.Id))[0];
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=201", session.Id);
        var route = ruin ? "deck/save_ruin_decks" : "deck/save_totalwar_decks";
        var mode = ruin ? 3 : 2;
        JsonObject Body(int gear, int slot = 1)
        {
            var deck = ruin ? RuinDeckPolicyTests.Deck(RuinDeckPolicyTests.First, 1, 201, gear)
                : ExpeditionDeckPolicyTests.Deck(1, 201, gear);
            deck["positions"]![0]!["equipments"]![0]!["slot"] = slot;
            return new() { ["decks"] = new JsonArray(deck) };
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
        Ok(await Post(route, Body(own[0]), "original"));
        var before = Ok(await Post("user/preload", new()));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id);
        var locked = await Post(route, Body(own[1], 2), "retry-after-adjustment");
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Equal("4200", locked.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("50", Assert.Single(locked.Envelope["error"]!["btns"]!.AsArray())!["type"]!.ToString());
        var errorBody = protocol.DecryptResponseBody(locked, session.Key);
        Assert.Equal("invalid_deck_equipment_slot", errorBody["lostflag_error_reason"]!.ToString());
        Assert.Single(errorBody);

        // Ownership remains a hard failure; the UI mapping does not accept foreign mirrors.
        var foreignReply = await Post(route, Body(foreign), "foreign");
        Assert.Equal(HttpStatusCode.BadRequest, foreignReply.StatusCode);
        var after = Ok(await Post("user/preload", new()));
        foreach (var key in new[] { "user_equipments", "user_decks", "user_ruin_decks",
            "user_totalwar_decks", "user_raid_decks", "user_expedition_decks" })
            Assert.True(JsonNode.DeepEquals(before[key], after[key]), key);
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id));
        Assert.Equal(1, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_specialized_deck_operations WHERE user_id=@user_id AND mode={mode}", session.Id));
        Assert.Equal(1, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_specialized_deck_equipments WHERE user_id=@user_id AND mode={mode} AND equipment_auth_id={own[0]}", session.Id));

        var corrected = Ok(await Post(route, Body(own[1]), "retry-after-adjustment"));
        Assert.True(JsonNode.DeepEquals(corrected, Ok(await Post(route, Body(own[1]), "retry-after-adjustment"))));
        Assert.Equal(2, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_specialized_deck_operations WHERE user_id=@user_id AND mode={mode}", session.Id));
        Assert.Equal(1, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_specialized_deck_equipments WHERE user_id=@user_id AND mode={mode} AND equipment_auth_id={own[1]}", session.Id));
    }
}
