using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionDeckEndpointTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task PatchReplayClearAndReauthenticationKeepNormalAndExpeditionDecksIndependent(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonNode? normal;
        JsonObject original;
        int gear;
        using (var factory = scope.Factory())
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            gear = (await scope.SeedAsync(session.Id))[0];
            normal = (await Home(protocol, prefix, session))["user_decks"]!.DeepClone();
            original = Ok(protocol, session, await Save(protocol, prefix, session,
                new JsonArray(Deck(1, 201, gear), Deck(7, 101)), "first"));
            var partial = Ok(protocol, session, await Save(protocol, prefix, session, new JsonArray(Deck(7, 0)), "clear-seven"));
            Assert.Equal(7, partial["user_expedition_decks"]!.AsArray().Count);
            Assert.Single(partial["user_expedition_decks"]![0]!["positions"]!.AsArray());
            Assert.Empty(partial["user_expedition_decks"]![6]!["positions"]!.AsArray());
            var replay = Ok(protocol, session, await Save(protocol, prefix, session,
                new JsonArray(Deck(1, 201, gear), Deck(7, 101)), "first"));
            Assert.True(JsonNode.DeepEquals(original, replay));
            var conflict = await Save(protocol, prefix, session, new JsonArray(Deck(1, 101)), "first");
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        }
        using (var factory = scope.Factory())
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            var current = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, prefix, session, new JsonArray(Deck(1, 0)))).StatusCode);
            var home = await Home(protocol, prefix, current);
            Assert.True(JsonNode.DeepEquals(normal, home["user_decks"]));
            Assert.Equal("201", home["user_expedition_decks"]![0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
            Assert.Equal("3", home["user_expedition_decks"]![0]!["auto_settings"]!["auto_loop_start"]!.GetValue<string>());
            Assert.Empty(home["user_expedition_decks"]![6]!["positions"]!.AsArray());
            Ok(protocol, current, await Save(protocol, prefix, current, new JsonArray(Deck(1, 0))));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id", current.Id));
            session = current;
        }
        using (var factory = scope.Factory())
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            var home = await Home(protocol, prefix, session);
            Assert.All(home["user_expedition_decks"]!.AsArray(), d => Assert.Empty(d!["positions"]!.AsArray()));
        }
    }

    [Fact]
    public async Task OwnershipWarehouseRankAndResponseFailureLeaveNoPartialDeckOrEquipmentReferences()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var a = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var b = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var own = await scope.SeedAsync(a.Id);
        var foreign = await scope.SeedAsync(b.Id);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", a, new JsonArray(Deck(1, 301)))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", a, new JsonArray(Deck(1, 201, foreign[0])))).StatusCode);
        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id", a.Id, own[0]);
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", a, new JsonArray(Deck(1, 201, own[0])))).StatusCode);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=201", a.Id);
        var lockedSlot = Deck(1, 201, own[1]);
        lockedSlot["positions"]![0]!["equipments"]![0]!["slot"] = 2;
        Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, "/api", a, new JsonArray(lockedSlot))).StatusCode);
        var store = factory.Services.GetRequiredService<PostgresExpeditionDeckStore>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SaveAsync(a.StoreSession,
            ExpeditionDeckPolicy.Parse(new JsonArray(Deck(1, 201, own[1]))), "response-failure",
            _ => throw new InvalidOperationException("injected response failure"), CancellationToken.None));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", a.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id", a.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_operations WHERE user_id=@user_id", a.Id));
    }

    [Theory]
    [InlineData("/api", "equipment/sale")] [InlineData("/api0000", "equipment/sale")]
    [InlineData("/api", "warehouse/stock")] [InlineData("/api0000", "warehouse/stock")]
    [InlineData("/api", "equipment/enhance")] [InlineData("/api0000", "equipment/enhance")]
    [InlineData("/api", "equipment/extend")] [InlineData("/api0000", "equipment/extend")]
    public async Task SavedExpeditionPresetAllowsDisposalAndPreservesItsParty(string prefix, string route)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        var gear = ids[0];
        Ok(protocol, session, await Save(protocol, prefix, session, new JsonArray(Deck(1, 201, gear))));
        var body = route switch
        {
            "warehouse/stock" => new JsonObject { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(gear) },
            "equipment/sale" => new JsonObject { ["user_id"] = session.UserId, ["auth_ids"] = new JsonArray(gear), ["growth_equipment_info"] = new JsonArray() },
            _ => new JsonObject { ["user_id"] = session.UserId, ["base_auth_id"] = ids[1],
                ["material_auth_ids"] = new JsonArray(gear, ids[2]), ["growth_equipment_info"] = new JsonArray() }
        };
        if (route == "equipment/extend") body["extended_count"] = 1;
        var result = Ok(protocol, session, await Post(protocol, prefix, session, route, body, "dispose"));
        AssertPreset(result["user_expedition_decks"]!);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id", session.Id));
        Assert.True(JsonNode.DeepEquals(result,
            Ok(protocol, session, await Post(protocol, prefix, session, route, body, "dispose"))));
        AssertPreset((await Home(protocol, prefix, session))["user_expedition_decks"]!);

        static void AssertPreset(JsonNode decks)
        {
            Assert.Equal("201", decks[0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
            Assert.All(decks[0]!["positions"]![0]!["equipments"]!.AsArray(),
                equipment => Assert.Equal("0", equipment!["auth_id"]!.GetValue<string>()));
            Assert.Equal("3", decks[0]!["auto_settings"]!["auto_loop_start"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task ConcurrentDisjointPatchesAndSameOperationRetainBothDecksWithoutExtraOperations()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.SeedAsync(session.Id);
        var replies = await Task.WhenAll(Save(protocol, "/api", session, new JsonArray(Deck(1, 101)), "one"),
            Save(protocol, "/api", session, new JsonArray(Deck(7, 201)), "seven"),
            Save(protocol, "/api", session, new JsonArray(Deck(7, 201)), "seven"));
        Assert.All(replies, r => Ok(protocol, session, r));
        var decks = (await Home(protocol, "/api", session))["user_expedition_decks"]!.AsArray();
        Assert.Equal(7, decks.Count);
        Assert.Equal(2, decks.Count(d => d!["positions"]!.AsArray().Count != 0));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_operations WHERE user_id=@user_id", session.Id));
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativeDispatchSavesDirtyDeckAndFreezesItAtomicallyWithoutUsingNormalDeck(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject accept;
        JsonObject first;
        using (var factory = scope.Factory(EnableExpeditions))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var gear = (await scope.SeedAsync(session.Id))[0];
            accept = new JsonObject
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id), ["deck_id"] = 3,
                ["decks"] = new JsonArray(Deck(3, 201, gear))
            };
            first = Ok(protocol, session, await Post(protocol, prefix, session, "expedition/accept", accept));
            Assert.Equal("201", first["user_expedition_decks"]![0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
            Assert.Equal("30", first["user_expedition_requests"]![0]!["status"]!.GetValue<string>());
            Assert.Equal(HttpStatusCode.BadRequest, (await Save(protocol, prefix, session, new JsonArray(Deck(3, 0)))).StatusCode);
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", session.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id", session.Id));
        }
        using (var factory = scope.Factory(EnableExpeditions))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            var replay = Ok(protocol, session, await Post(protocol, prefix, session, "expedition/accept", accept));
            Assert.True(JsonNode.DeepEquals(first["user_expedition_decks"], replay["user_expedition_decks"]));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", session.Id));
            var home = await Home(protocol, prefix, session);
            Assert.Equal("201", home["user_expedition_decks"]![2]!["positions"]![0]!["unit_id"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task FailedDispatchRollsBackDirtyDeckAndEquipmentReferences()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableExpeditions);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var gear = (await scope.SeedAsync(session.Id))[0];
        await scope.ExecuteAsync("CREATE FUNCTION reject_deck_dispatch() RETURNS trigger LANGUAGE plpgsql AS $$ " +
            "BEGIN RAISE EXCEPTION 'injected dispatch failure'; END; $$; " +
            "CREATE TRIGGER reject_deck_dispatch BEFORE INSERT ON player_expeditions " +
            "FOR EACH ROW EXECUTE FUNCTION reject_deck_dispatch();", session.Id);
        var body = new JsonObject { ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id),
            ["deck_id"] = 2, ["decks"] = new JsonArray(Deck(2, 201, gear)) };
        // Diagnostic middleware intentionally surfaces an injected SQL failure as
        // HTTP500 text, so the protocol helper throws before JSON decoding.
        var rejected = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Post(protocol, "/api", session, "expedition/accept", body));
        Assert.Contains("injected dispatch failure", rejected.Message, StringComparison.Ordinal);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", session.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_deck_dispatch ON player_expeditions; DROP FUNCTION reject_deck_dispatch();", session.Id);
        Ok(protocol, session, await Post(protocol, "/api", session, "expedition/accept", body));
    }

    [Theory]
    [InlineData("/api", 30)] [InlineData("/api0000", 30)]
    [InlineData("/api", 50)] [InlineData("/api0000", 50)]
    public async Task HomeAndPreloadRestoreExpeditionEquipmentOccupancyAfterReauthentication(string prefix, int status)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        int[] ids;
        using (var factory = scope.Factory(EnableExpeditions))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            ids = await scope.SeedAsync(session.Id);
            Ok(protocol, session, await Post(protocol, prefix, session, "expedition/accept", new()
            {
                ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(session.Id), ["deck_id"] = 3,
                ["decks"] = new JsonArray(Deck(3, 201, ids[0]))
            }));
        }
        if (status == 50)
            await scope.ExecuteAsync("UPDATE player_expeditions SET status=50,end_at=received_at WHERE user_id=@user_id", session.Id);
        using (var factory = scope.Factory(EnableExpeditions))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            var home = await Home(protocol, prefix, session);
            var preload = Ok(protocol, session, await Post(protocol, prefix, session, "user/preload", new()));
            foreach (var body in new[] { home, preload })
            {
                var expedition = Assert.Single(body["user_expedition_requests"]!.AsArray(),
                    request => request!["auth_id"]!.GetValue<string>() ==
                        PermanentExpeditionPolicy.ResolveAuthId(session.Id).ToString())!;
                Assert.Equal("30", expedition["status"]!.GetValue<string>());
                Assert.Equal("3", expedition["deck_id"]!.GetValue<string>());
                var gear = Assert.Single(body["user_expedition_decks"]![2]!["positions"]![0]!["equipments"]!.AsArray(),
                    equipment => equipment!["auth_id"]!.GetValue<string>() != "0")!;
                Assert.Equal(ids[0].ToString(), gear["auth_id"]!.GetValue<string>());
            }
            var rejected = await Post(protocol, prefix, session, "equipment/enhance", new()
            {
                ["user_id"] = session.UserId, ["base_auth_id"] = ids[1],
                ["material_auth_ids"] = new JsonArray(ids[0]), ["growth_equipment_info"] = new JsonArray()
            });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.Equal("equipment_enhance_material_equipped", rejected.Envelope["error"]!["code"]!.GetValue<string>());
            var after = await Home(protocol, prefix, session);
            Assert.True(JsonNode.DeepEquals(home["user_equipments"], after["user_equipments"]));
            Assert.Equal(home["user_status"]!["ordinary_coin"]!.GetValue<string>(),
                after["user_status"]!["ordinary_coin"]!.GetValue<string>());
        }
    }

    private static void EnableExpeditions(IWebHostBuilder b)
    {
        b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
        b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
    }

    private static JsonObject Deck(int id, int unit, int gear = 0) => ExpeditionDeckPolicyTests.Deck(id, unit, gear);
    private static Task<ProtocolHttpResponse> Save(ProtocolTestClient p, string prefix, SupportTestSession s, JsonArray decks, string? op = null) =>
        Post(p, prefix, s, "deck/save_expedition_decks", new JsonObject { ["decks"] = decks }, op);
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient p, string prefix, SupportTestSession s, string route, JsonObject body, string? op = null) =>
        p.PostEncryptedAsync($"{prefix}/{route}", s.Key, body.DeepClone().AsObject(), s.UserId, s.Token, s.SessionId, operationId: op);
    private static async Task<JsonObject> Home(ProtocolTestClient p, string prefix, SupportTestSession s) =>
        Ok(p, s, await Post(p, prefix, s, "user/home", new JsonObject()));
    private static JsonObject Ok(ProtocolTestClient p, SupportTestSession s, ProtocolHttpResponse r)
    {
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.Envelope.ToJsonString());
        return p.DecryptResponseBody(r, s.Key);
    }
}
