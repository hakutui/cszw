using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresRuinDeckEndpointTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task BothHelpersPersistMultipleRuinsAndRestoreAfterApplicationRebuild(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject before;
        using (var factory = scope.Factory())
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var other = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];
            before = Ok(protocol, session, await Post(protocol, prefix, session, "user/preload"));
            var original = Body(Deck(First, 1, 201, gear), Deck(Second, 7, 101));
            var first = Ok(protocol, session, await Save(protocol, prefix, session, original, "original"));
            Assert.Equal(2, first["user_ruin_decks"]!.AsArray().Count);
            Assert.Equal(7, first["user_ruin_decks"]![0]!["user_decks"]!.AsArray().Count);
            var direct = Body(Deck(0, 7, 201));
            direct["ruin_id"] = Second;
            var directResponse = Ok(protocol, session, await Save(protocol, prefix, session, direct, "direct"));
            Assert.Equal(Second.ToString(), directResponse["ruin_id"]!.GetValue<string>());
            Assert.Single(directResponse["decks"]!.AsArray());
            var clear = Deck(First, 1, 0);
            clear["auto_settings"] = null;
            Ok(protocol, session, await Save(protocol, prefix, session, Body(clear), "clear"));
            var replay = Ok(protocol, session, await Save(protocol, prefix, session, original, "original"));
            Assert.True(JsonNode.DeepEquals(first, replay));
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, prefix, session, direct, "original")).StatusCode);
            Ok(protocol, session, await Save(protocol, prefix, session, Body())); // native no-op
            AssertState(Ok(protocol, session, await Post(protocol, prefix, session, "ruin/top")));
            Assert.Empty(Ok(protocol, other, await Post(protocol, prefix, other, "ruin/top"))["user_ruin_decks"]!.AsArray());
        }
        using (var factory = scope.Factory())
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            var current = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, prefix, session, Body(Deck(First, 1, 101)))).StatusCode);
            var preload = Ok(protocol, current, await Post(protocol, prefix, current, "user/preload"));
            AssertState(preload);
            AssertState(Ok(protocol, current, await Post(protocol, prefix, current, "ruin/top")));
            foreach (var mode in new[] { "user_raid_decks", "user_totalwar_decks" })
                Assert.True(JsonNode.DeepEquals(before[mode], preload[mode]));
            Assert.Equal(3, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_specialized_deck_operations WHERE user_id=@user_id AND mode=3", current.Id));
        }
    }

    [Fact]
    public async Task MultiRuinFailureRollsBackAndConcurrentHeaderlessEditsRemainIndependent()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var other = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var own = (await scope.SeedAsync(session.Id))[0];
        var foreign = (await scope.SeedAsync(other.Id))[0];
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", session,
            Body(Deck(First, 1, 201, own), Deck(Second, 1, 201, foreign)))).StatusCode);
        var store = factory.Services.GetRequiredService<PostgresSpecializedDeckStore>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveRuinsAsync(session.StoreSession,
            RuinDeckPolicy.Parse(Body(Deck(First, 1, 201, own), Deck(Second, 7, 101))), "failed-response",
            _ => throw new InvalidOperationException("injected serialization failure"), CancellationToken.None));
        foreach (var table in new[] { "player_specialized_decks", "player_specialized_deck_equipments", "player_specialized_deck_operations" })
            Assert.Equal(0, await scope.ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE user_id=@user_id AND mode=3", session.Id));
        var responses = await Task.WhenAll(
            Save(protocol, "/api", session, Body(Deck(First, 1, 201, own)), "one"),
            Save(protocol, "/api", session, Body(Deck(Second, 7, 101)), "two"),
            Save(protocol, "/api", session, Body(Deck(Second, 7, 101)), "two"));
        Assert.All(responses, r => Ok(protocol, session, r));
        Ok(protocol, session, await Save(protocol, "/api", session, Body(Deck(First, 1, 0))));
        Ok(protocol, session, await Save(protocol, "/api", session, Body(Deck(First, 1, 201, own))));
        var groups = Ok(protocol, session, await Post(protocol, "/api", session, "ruin/top"))["user_ruin_decks"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.Single(groups[0]!["decks"]![0]!["positions"]!.AsArray());
        Assert.Single(groups[1]!["decks"]![6]!["positions"]!.AsArray());
    }

    [Fact]
    public async Task EquipmentCannotBeSoldUntilAllRuinReferencesAreCleared()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(session.Id))[0];
        Ok(protocol, session, await Save(protocol, "/api", session, Body(Deck(First, 1, 201, gear), Deck(Second, 1, 201, gear))));
        var sale = new JsonObject { ["user_id"] = session.UserId, ["auth_ids"] = new JsonArray(gear), ["growth_equipment_info"] = new JsonArray() };
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id);
        var both = await Post(protocol, "/api", session, "equipment/sale", sale, "both");
        Assert.Equal(HttpStatusCode.OK, both.StatusCode);
        Assert.Equal("4200", both.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("50", Assert.Single(both.Envelope["error"]!["btns"]!.AsArray())!["type"]!.ToString());
        var bothBody = protocol.DecryptResponseBody(both, session.Key);
        Assert.Equal("equipment_sale_equipped", bothBody["lostflag_error_reason"]!.ToString());
        Assert.Contains("遗迹编队", both.Envelope["error"]!["mes"]!.ToString());
        Assert.Contains("1,4,0", bothBody["lostflag_equipment_usage"]!.ToString());
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND auth_id=@auth_id AND sold_at IS NULL", session.Id, gear));
        Ok(protocol, session, await Save(protocol, "/api", session, Body(Deck(First, 1, 0))));
        var one = await Post(protocol, "/api", session, "equipment/sale", sale, "one");
        Assert.Equal(HttpStatusCode.OK, one.StatusCode);
        Assert.Equal("4200", one.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("50", Assert.Single(one.Envelope["error"]!["btns"]!.AsArray())!["type"]!.ToString());
        var oneBody = protocol.DecryptResponseBody(one, session.Key);
        Assert.Equal("equipment_sale_equipped", oneBody["lostflag_error_reason"]!.ToString());
        Assert.Contains("遗迹编队", one.Envelope["error"]!["mes"]!.ToString());
        Assert.Contains("1,4,0", oneBody["lostflag_equipment_usage"]!.ToString());
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND auth_id=@auth_id AND sold_at IS NULL", session.Id, gear));
        Ok(protocol, session, await Save(protocol, "/api", session, Body(Deck(Second, 1, 0))));
        Ok(protocol, session, await Post(protocol, "/api", session, "equipment/sale", sale, "none"));
    }

    private static void AssertState(JsonObject body)
    {
        var groups = body["user_ruin_decks"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.Equal(First.ToString(), groups[0]!["ruin_id"]!.GetValue<string>());
        Assert.Empty(groups[0]!["decks"]![0]!["positions"]!.AsArray());
        Assert.Null(groups[0]!["decks"]![0]!["auto_settings"]);
        var deck = groups[1]!["decks"]![6]!;
        Assert.Equal("201", deck["positions"]![0]!["unit_id"]!.GetValue<string>());
        Assert.Equal(Second.ToString(), deck["auto_settings"]!["ruin_id"]!.GetValue<string>());
        Assert.Equal("3", deck["auto_settings"]!["auto_loop_start"]!.GetValue<string>());
    }

    private static int First => RuinDeckPolicyTests.First;
    private static int Second => RuinDeckPolicyTests.Second;
    private static JsonObject Deck(int ruin, int id, int unit, int gear = 0) => RuinDeckPolicyTests.Deck(ruin, id, unit, gear);
    private static JsonObject Body(params JsonNode[] decks) => new() { ["decks"] = new JsonArray(decks) };
    private static Task<ProtocolHttpResponse> Save(ProtocolTestClient protocol, string prefix, SupportTestSession session,
        JsonObject body, string? operation = null) => Post(protocol, prefix, session, "deck/save_ruin_decks", body, operation);
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, string prefix, SupportTestSession session,
        string route, JsonObject? body = null, string? operation = null) => protocol.PostEncryptedAsync(
            $"{prefix}/{route}", session.Key, body ?? new JsonObject(), session.UserId, session.Token, session.SessionId, operationId: operation);
    private static JsonObject Ok(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }
}
