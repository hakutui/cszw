using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSpecializedDeckEndpointTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task SecondRaidGroupPersistsIndependentlyAndReplays(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var before = Ok(protocol, session, await Post(protocol, prefix, session, "user/preload"));
        var originalGroupOne = before["user_raid_decks"]![0]!.DeepClone();
        var body = new JsonObject { ["deck_group_id"] = 2, ["decks"] = new JsonArray(Deck(1, 201)) };
        var first = Ok(protocol, session, await Post(protocol, prefix, session, "deck/save_raid_decks", body, "group-two"));
        Assert.Equal("2", first["deck_group_id"]!.ToString());
        Assert.Equal("2", first["user_raid_decks"]![0]!["auto_settings"]!["deck_group_id"]!.ToString());
        Assert.True(JsonNode.DeepEquals(first, Ok(protocol, session, await Post(protocol, prefix, session, "deck/save_raid_decks", body, "group-two"))));
        var home = Ok(protocol, session, await Post(protocol, prefix, session, "user/preload"));
        var groups = home["user_raid_decks"]!.AsArray();
        Assert.Equal(2, groups.Count);
        Assert.True(JsonNode.DeepEquals(originalGroupOne, groups[0]));
        Assert.Equal("201", groups[1]!["decks"]![0]!["positions"]![0]!["unit_id"]!.ToString());
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativePatchReplayClearAndReloginRestoreBothModesAndActualAutoSettings(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonNode? normal;
        JsonNode? expedition;
        using (var factory = scope.Factory(EnableEvent))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];
            var home = Ok(protocol, session, await Post(protocol, prefix, session, "user/home"));
            normal = home["user_decks"]!.DeepClone();
            expedition = home["user_expedition_decks"]!.DeepClone();
            var initial = new JsonArray(Deck(1, 201, gear), Deck(5, 101));
            var first = Ok(protocol, session, await Save(protocol, prefix, session, true, initial, "first"));
            Assert.Equal("1", first["deck_group_id"]!.GetValue<string>());
            Ok(protocol, session, await Save(protocol, prefix, session, false,
                new JsonArray(Deck(1, 101), Deck(5, 201)), "first")); // separate route scope
            Ok(protocol, session, await Save(protocol, prefix, session, true, new JsonArray(Deck(5, 0)), "clear"));
            Ok(protocol, session, await Save(protocol, prefix, session, false, new JsonArray(Deck(1, 0)), "clear"));
            Ok(protocol, session, await Save(protocol, prefix, session, true, new JsonArray()));
            Ok(protocol, session, await Save(protocol, prefix, session, false, new JsonArray()));
            var replay = Ok(protocol, session, await Save(protocol, prefix, session, true, initial, "first"));
            Assert.True(JsonNode.DeepEquals(first, replay));
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, prefix, session, true,
                new JsonArray(Deck(1, 101)), "first")).StatusCode);
            var body = Ok(protocol, session, await Post(protocol, prefix, session, "user/preload"));
            AssertCurrent(body);
            var eventTop = Ok(protocol, session, await Post(protocol, prefix, session, "event/top", new()
            {
                ["user_id"] = session.Id, ["uuid"] = session.Uuid, ["event_top_group_id"] = 101
            }));
            AssertCurrent(eventTop);
            var setting = eventTop["user_totalwar_deck_settings"]!.AsArray()
                .Single(s => s!["deck_id"]!.GetValue<string>() == "5")!;
            Assert.Equal("3", setting["auto_loop_start"]!.GetValue<string>());
            Assert.Equal("11", setting["auto_timeline"]![0]!["auto_setting"]!.GetValue<string>());
        }
        using (var factory = scope.Factory(EnableEvent))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            var current = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, prefix, session, true,
                new JsonArray(Deck(1, 0)))).StatusCode);
            AssertCurrent(Ok(protocol, current, await Post(protocol, prefix, current, "user/preload")));
            var home = Ok(protocol, current, await Post(protocol, prefix, current, "user/home"));
            Assert.True(JsonNode.DeepEquals(normal, home["user_decks"]));
            Assert.True(JsonNode.DeepEquals(expedition, home["user_expedition_decks"]));
            Assert.Equal(4, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_specialized_deck_operations WHERE user_id=@user_id", current.Id));
        }
    }

    [Fact]
    public async Task ConcurrentPatchesAndHeaderlessEditsDoNotLoseOrPermanentlyDeduplicateRows()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.SeedAsync(session.Id);
        var replies = await Task.WhenAll(
            Save(protocol, "/api", session, true, new JsonArray(Deck(1, 101)), "one"),
            Save(protocol, "/api", session, true, new JsonArray(Deck(5, 201)), "five"),
            Save(protocol, "/api", session, true, new JsonArray(Deck(5, 201)), "five"));
        Assert.All(replies, r => Ok(protocol, session, r));
        var rows = Ok(protocol, session, await Save(protocol, "/api", session, true, new JsonArray()))["user_raid_decks"]!.AsArray();
        Assert.Equal(2, rows.Count(d => d!["positions"]!.AsArray().Count != 0));
        Ok(protocol, session, await Save(protocol, "/api", session, true, new JsonArray(Deck(1, 0))));
        var again = Ok(protocol, session, await Save(protocol, "/api", session, true, new JsonArray(Deck(1, 101))));
        Assert.Single(again["user_raid_decks"]![0]!["positions"]!.AsArray());
        Assert.Equal(2, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_specialized_deck_operations WHERE user_id=@user_id", session.Id));
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task InvalidSelectionsAndFailedResponseRollbackAllRowsAndReferences(bool raid)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var other = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var own = await scope.SeedAsync(session.Id);
        var foreign = (await scope.SeedAsync(other.Id))[0];
        foreach (var invalid in new[] { Deck(0, 101), Deck(6, 101), Deck(1, 301), Deck(1, 101, foreign) })
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", session, raid,
                new JsonArray(Deck(5, 101, own[1]), invalid))).StatusCode);
        if (raid)
            foreach (var group in new[] { 0, 3 })
                Assert.Equal(HttpStatusCode.BadRequest, (await Post(protocol, "/api", session, "deck/save_raid_decks",
                    new() { ["deck_group_id"] = group, ["decks"] = new JsonArray(Deck(1, 101)) })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post(protocol, "/api", session,
            raid ? "deck/save_raid_decks" : "deck/save_totalwar_decks", new())).StatusCode);
        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id", session.Id, own[0]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", session, raid,
            new JsonArray(Deck(1, 201, own[0])))).StatusCode);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=201", session.Id);
        var locked = Deck(1, 201, own[1]);
        locked["positions"]![0]!["equipments"]![0]!["slot"] = 2;
        var lockedResponse = await Save(protocol, "/api", session, raid, new JsonArray(locked));
        Assert.Equal(raid ? HttpStatusCode.BadRequest : HttpStatusCode.OK, lockedResponse.StatusCode);
        Assert.Equal(raid ? "invalid_deck_equipment_slot" : "4200", lockedResponse.Envelope["error"]!["code"]!.ToString());
        var store = factory.Services.GetRequiredService<PostgresSpecializedDeckStore>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(session.StoreSession,
            raid ? SpecializedDeckMode.Raid : SpecializedDeckMode.TotalWar, raid ? 1 : 0,
            SpecializedDeckPolicy.Parse(new JsonArray(Deck(1, 101, own[1]))), "response-fail",
            _ => throw new InvalidOperationException("injected response failure"), CancellationToken.None));
        foreach (var table in new[] { "player_specialized_decks", "player_specialized_deck_equipments", "player_specialized_deck_operations" })
            Assert.Equal(0, await scope.ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE user_id=@user_id", session.Id));
    }

    [Theory]
    [InlineData("equipment/sale")] [InlineData("warehouse/stock")]
    [InlineData("equipment/enhance")] [InlineData("equipment/extend")]
    public async Task SavedSpecializedPresetsAllowDisposalAndRefreshBothModes(string route)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var ids = await scope.SeedAsync(session.Id);
        foreach (var raid in new[] { true, false })
            Ok(protocol, session, await Save(protocol, "/api", session, raid, new JsonArray(Deck(1, 201, ids[0]))));
        var body = route switch
        {
            "warehouse/stock" => new JsonObject { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(ids[0]) },
            "equipment/sale" => new JsonObject { ["user_id"] = session.UserId, ["auth_ids"] = new JsonArray(ids[0]), ["growth_equipment_info"] = new JsonArray() },
            _ => new JsonObject { ["user_id"] = session.UserId, ["base_auth_id"] = ids[1],
                ["material_auth_ids"] = new JsonArray(ids[0], ids[2]), ["growth_equipment_info"] = new JsonArray() }
        };
        if (route == "equipment/extend") body["extended_count"] = 1;
        var result = Ok(protocol, session, await Post(protocol, "/api", session, route, body, "dispose"));
        AssertClean(result["user_raid_decks"]![0]!["decks"]!);
        AssertClean(result["user_totalwar_decks"]!);
        Assert.True(JsonNode.DeepEquals(result,
            Ok(protocol, session, await Post(protocol, "/api", session, route, body, "dispose"))));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_specialized_deck_equipments WHERE user_id=@user_id", session.Id));

        static void AssertClean(JsonNode decks)
        {
            Assert.Equal("201", decks[0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
            Assert.All(decks[0]!["positions"]![0]!["equipments"]!.AsArray(),
                equipment => Assert.Equal("0", equipment!["auth_id"]!.GetValue<string>()));
            Assert.Equal("3", decks[0]!["auto_settings"]!["auto_loop_start"]!.GetValue<string>());
        }
    }

    private static void AssertCurrent(JsonObject body)
    {
        var groups = body["user_raid_decks"]!.AsArray();
        Assert.Equal(2, groups.Count);
        var raid = groups.Single(g => g!["deck_group_id"]!.ToString() == "1")!["decks"]!.AsArray();
        var total = body["user_totalwar_decks"]!.AsArray();
        Assert.Equal(5, raid.Count);
        Assert.Equal(5, total.Count);
        Assert.Equal("201", raid[0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
        Assert.Empty(raid[4]!["positions"]!.AsArray());
        Assert.Empty(total[0]!["positions"]!.AsArray());
        Assert.Equal("201", total[4]!["positions"]![0]!["unit_id"]!.GetValue<string>());
        Assert.Equal("3", total[4]!["auto_settings"]!["auto_loop_start"]!.GetValue<string>());
    }

    private static JsonObject Deck(int id, int unit, int gear = 0) => ExpeditionDeckPolicyTests.Deck(id, unit, gear);
    private static Task<ProtocolHttpResponse> Save(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, bool raid, JsonArray decks, string? operation = null)
    {
        var body = new JsonObject { ["decks"] = decks.DeepClone() };
        if (raid) body["deck_group_id"] = 1;
        return Post(protocol, prefix, session, raid ? "deck/save_raid_decks" : "deck/save_totalwar_decks", body, operation);
    }
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, string route, JsonObject? body = null, string? operation = null) =>
        protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body ?? new JsonObject(),
            session.UserId, session.Token, session.SessionId, operationId: operation);
    private static JsonObject Ok(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK,
            response.Envelope["error"]?.ToJsonString() ?? $"HTTP {response.StatusCode}");
        return protocol.DecryptResponseBody(response, session.Key);
    }
    private static void EnableEvent(IWebHostBuilder builder)
    {
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
        builder.UseSetting("LostFlag:CompatibilityServerTime", "2026-08-10T12:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
        builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
        builder.UseSetting("Events:Definitions:0:Key", "event-1");
        builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
        builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-01T00:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-01T00:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:Enabled", "true");
    }
}
