using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresExpeditionBatchAcceptEndpointTests
{
    private const int A = 1_000_000_001;
    private const int B = 1_000_000_002;

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativeThreeAutomaticPartiesUseFreeSlotsAndReplayWithoutRedispatch(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        var gear = await Prepare(scope, s);
        const int third = B + 1;
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,301,4); " +
            "INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
            "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
            $"VALUES(@user_id,{third},'{Guid.NewGuid():D}','expedition-permanent/v1',20,4,0,1,0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');", s.Id);
        var automatic = Deck(11, 101, gear);
        for (var pos = 2; pos <= 6; pos++)
            automatic["positions"]!.AsArray().Add(new JsonObject { ["pos"] = pos, ["unit_id"] = 0,
                ["equipments"] = new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = 0 }) });
        var body = Body([(A, 11), (B, 12), (third, 13)], automatic, Deck(12, 201), Deck(13, 301));
        var first = Ok(p, s, await Batch(p, prefix, s, body, "native-three"));
        Assert.Equal(3, await RunningCount(scope, s));
        Assert.Equal(new[] { "1", "2", "3" }, first["user_expedition_decks"]!.AsArray()
            .Select(d => d!["deck_id"]!.GetValue<string>()));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", s.Id));
        Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, prefix, s, body))));
        Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, prefix, s, body, "native-three"))));
        Assert.Equal(3, await RunningCount(scope, s));
        Assert.Equal(0, await LedgerCount(scope, s));
    }

    [Theory]
    [InlineData(30)] [InlineData(50)]
    public async Task AutomaticPartyPreservesRunningOrUnclaimedDeck(int status)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var gear = await Prepare(scope, s);
        Ok(p, s, await Post(p, "/api", s, "expedition/accept", new()
            { ["auth_id"] = A, ["deck_id"] = 1, ["decks"] = new JsonArray(Deck(1, 101, gear)) }));
        if (status == 50)
            await scope.ExecuteAsync("UPDATE player_expeditions SET status=50,end_at=received_at WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, A);
        var run = await scope.ScalarAsync("SELECT EXTRACT(EPOCH FROM received_at)::bigint FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, A);
        var response = Ok(p, s, await Batch(p, "/api", s, Body([(B, 17)], Deck(17, 201))));
        Assert.Equal(new[] { "1", "2" }, response["user_expedition_decks"]!.AsArray()
            .Select(d => d!["deck_id"]!.GetValue<string>()));
        Assert.Equal("101", response["user_expedition_decks"]![0]!["positions"]![0]!["unit_id"]!.GetValue<string>());
        Assert.Equal(run, await scope.ScalarAsync("SELECT EXTRACT(EPOCH FROM received_at)::bigint FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, A));
        Assert.Equal(2, await RunningCount(scope, s));
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativeBatchCombinesSavedAndDirtyDecksAndReplaysAfterReauthentication(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession s;
        JsonObject first;
        var body = Body([(A, 1), (B, 2)], Deck(2, 201));
        using (var f = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            s = await MercenarySupportTestScope.LoginAsync(p, prefix);
            await Prepare(scope, s);
            Ok(p, s, await Post(p, prefix, s, "deck/save_expedition_decks", new()
                { ["decks"] = new JsonArray(Deck(1, 101), Deck(7, 201)) }));
            var normal = Ok(p, s, await Post(p, prefix, s, "user/home", new()))["user_decks"]!.DeepClone();
            first = Ok(p, s, await Batch(p, prefix, s, body, "dispatch"));
            Assert.Equal(2, first["user_expedition_requests"]!.AsArray().Count(r => r!["status"]!.GetValue<string>() == "30"));
            Assert.Equal(new[] { "101", "201" }, first["user_expedition_decks"]!.AsArray()
                .Select(d => d!["positions"]![0]!["unit_id"]!.GetValue<string>()));
            Assert.All(first["user_expedition_decks"]!.AsArray(), d =>
                Assert.Equal("3", d!["auto_settings"]!["auto_loop_start"]!.GetValue<string>()));
            Assert.Equal(21600, await scope.ScalarAsync("SELECT SUM(EXTRACT(EPOCH FROM (end_at-received_at)))::bigint FROM player_expeditions WHERE user_id=@user_id", s.Id));
            var store = (PostgresExpeditionStore)f.Services.GetRequiredService<IExpeditionStore>();
            var states = await store.ListAsync(s.Id, DateTimeOffset.UtcNow, CancellationToken.None);
            Assert.Equal(new[] { A, B }, states.Select(r => (int)r.AuthId));
            var later = new ExpeditionBatchAcceptCommand(s.StoreSession, ExpeditionBatchAcceptPolicy.Parse(body),
                "alias", states[0].RewardRevision!, states[0].ReceivedAtUtc.AddHours(1),
                _ => throw new InvalidOperationException("Replay must not rebuild the response."));
            // ProtocolEndpointExecutor adds opened_event_ids after the persisted
            // dispatch body is replayed; compare the store with that body only.
            var persistedBody = first.DeepClone().AsObject();
            Assert.IsType<JsonArray>(persistedBody["opened_event_ids"]);
            Assert.True(persistedBody.Remove("opened_event_ids"));
            Assert.True(JsonNode.DeepEquals(persistedBody,
                JsonNode.Parse(await store.AcceptBatchAsync(later, CancellationToken.None))));
            Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, prefix, s, body))));
            Assert.Equal(states, await store.ListAsync(s.Id, DateTimeOffset.UtcNow, CancellationToken.None));
            Error(await Batch(p, prefix, s, Body([(A, 1)], Deck(1, 101)), "dispatch"), "expedition_batch_operation_conflict");
            var home = Ok(p, s, await Post(p, prefix, s, "user/home", new()));
            Assert.True(JsonNode.DeepEquals(normal, home["user_decks"]));
            Assert.Equal("201", home["user_expedition_decks"]![6]!["positions"]![0]!["unit_id"]!.GetValue<string>());
            Assert.Equal(0, await LedgerCount(scope, s));
        }
        using (var f = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            var current = await MercenarySupportTestScope.LoginAsync(p, prefix, s.Uuid);
            Error(await Batch(p, prefix, s, body, "dispatch"), "unauthorized");
            Assert.True(JsonNode.DeepEquals(first, Ok(p, current, await Batch(p, prefix, current, body, "dispatch"))));
            Assert.Equal(2, await RunningCount(scope, current));
            Assert.Equal(0, await LedgerCount(scope, current));
        }
    }

    [Fact]
    public async Task OwnershipEquipmentOverlapDiscardAndMixedActiveFailuresNeverPartiallyDispatch()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var gear = await Prepare(scope, s);
        var other = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var foreignGear = (await scope.SeedAsync(other.Id))[0];
        Error(await Batch(p, "/api", other, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 201))), "expedition_not_found");
        Error(await Batch(p, "/api", s, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 301))), "deck_unit_not_owned");
        Error(await Batch(p, "/api", s, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 201, foreignGear))), "deck_equipment_not_owned");
        await scope.ExecuteAsync("UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, gear);
        Error(await Batch(p, "/api", s, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 201, gear))), "deck_equipment_in_warehouse");
        // The first member has already been inserted inside the transaction when the second unit conflicts.
        Error(await Batch(p, "/api", s, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 101))), "expedition_unit_active");
        await AssertNoDispatch(scope, s);
        Ok(p, s, await Post(p, "/api", s, "expedition/accept", new()
            { ["auth_id"] = A, ["deck_id"] = 1, ["decks"] = new JsonArray(Deck(1, 101)) }));
        Error(await Batch(p, "/api", s, Body([(A, 1), (B, 2)], Deck(2, 201))), "expedition_batch_already_active");
        Assert.Equal(1, await RunningCount(scope, s));
        Assert.Equal(20, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, B));
        Ok(p, s, await Post(p, "/api", s, "expedition/discard", new() { ["auth_id"] = B }));
        Error(await Batch(p, "/api", s, Body([(B, 2)], Deck(2, 201))), "expedition_discarded");
        Assert.Equal(0, await LedgerCount(scope, s));
    }

    [Theory]
    [InlineData(false)] [InlineData(true)]
    public async Task ResponseSqlAndSecondRunFailuresRollbackBothRunsAndAllDirtyDecks(bool automatic)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await Prepare(scope, s);
        var firstDeck = automatic ? 11 : 1;
        var secondDeck = automatic ? 12 : 2;
        var input = Body([(A, firstDeck), (B, secondDeck)], Deck(firstDeck, 101), Deck(secondDeck, 201));
        var store = (PostgresExpeditionStore)f.Services.GetRequiredService<IExpeditionStore>();
        var command = new ExpeditionBatchAcceptCommand(s.StoreSession, ExpeditionBatchAcceptPolicy.Parse(input),
            "fail", PermanentExpeditionRewardPolicy.RewardComponentRevision, DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("response failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.AcceptBatchAsync(command, CancellationToken.None));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.AcceptBatchAsync(command with
            { ResponseFactory = _ => "[]" }, CancellationToken.None));
        await scope.ExecuteAsync("CREATE FUNCTION reject_second_batch_run() RETURNS trigger LANGUAGE plpgsql AS $$ " +
            "BEGIN IF NEW.auth_id=1000000002 AND NEW.status=30 THEN RAISE EXCEPTION 'injected second run failure'; END IF; RETURN NEW; END $$; " +
            "CREATE TRIGGER reject_second_batch_run BEFORE INSERT OR UPDATE ON player_expeditions FOR EACH ROW EXECUTE FUNCTION reject_second_batch_run();", s.Id);
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.AcceptBatchAsync(command with
            { ResponseFactory = _ => "{}" }, CancellationToken.None));
        await scope.ExecuteAsync("DROP TRIGGER reject_second_batch_run ON player_expeditions; DROP FUNCTION reject_second_batch_run();", s.Id);
        await AssertNoDispatch(scope, s);
        var current = await MercenarySupportTestScope.LoginAsync(p, "/api", s.Uuid);
        Assert.Equal("unauthorized", (await Assert.ThrowsAsync<ProtocolException>(() =>
            store.AcceptBatchAsync(command, CancellationToken.None))).Code);
        Ok(p, current, await Batch(p, "/api", current, input));
        Assert.Equal(2, await RunningCount(scope, current));
    }

    [Fact]
    public async Task ConcurrentDuplicatesAndStandaloneRaceNeverRestartOrPartiallyDispatch()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await Prepare(scope, s);
        var results = await Task.WhenAll(
            Batch(p, "/api", s, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 201)), "same"),
            Batch(p, "/api", s, Body([(B, 2), (A, 1)], Deck(2, 201), Deck(1, 101)), "same"));
        Assert.True(JsonNode.DeepEquals(Ok(p, s, results[0]), Ok(p, s, results[1])));
        Assert.Equal(2, await RunningCount(scope, s));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_batch_accepts WHERE user_id=@user_id", s.Id));
        foreach (var standalone in new[] { false, true })
        {
            var another = await MercenarySupportTestScope.LoginAsync(p, "/api");
            await Prepare(scope, another);
            var one = standalone ? Post(p, "/api", another, "expedition/accept", new()
                { ["auth_id"] = A, ["deck_id"] = 1, ["decks"] = new JsonArray(Deck(1, 101)) })
                : Batch(p, "/api", another, Body([(A, 1)], Deck(1, 101)));
            var race = await Task.WhenAll(one,
                Batch(p, "/api", another, Body([(A, 1), (B, 2)], Deck(1, 101), Deck(2, 201))));
            Assert.Single(race, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(race, r => r.StatusCode == HttpStatusCode.BadRequest);
            Assert.Equal(race[1].StatusCode == HttpStatusCode.OK ? 2 : 1, await RunningCount(scope, another));
            Assert.Equal(0, await LedgerCount(scope, another));
        }
    }

    [Fact]
    public async Task PermanentOfferCanDispatchClaimAndRedispatchWhileOldExplicitResponseStaysFrozen()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(s.Id);
        var auth = (int)PermanentExpeditionPolicy.ResolveAuthId(s.Id);
        var body = Body([(auth, 1)], Deck(1, 101));
        var first = Ok(p, s, await Batch(p, "/api", s, body, "first-run"));
        var store = f.Services.GetRequiredService<IExpeditionStore>();
        var firstRun = Assert.Single(await store.ListAsync(s.Id, DateTimeOffset.UtcNow, CancellationToken.None)).RunId;
        await Claim();
        Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, "/api", s, body, "first-run"))));
        Assert.Equal(0, await RunningCount(scope, s));
        Ok(p, s, await Batch(p, "/api", s, body));
        Assert.NotEqual(firstRun, Assert.Single(await store.ListAsync(s.Id, DateTimeOffset.UtcNow, CancellationToken.None)).RunId);
        Assert.Equal(1, await RunningCount(scope, s));
        await Claim();
        Assert.Equal(6, await LedgerCount(scope, s));
        async Task Claim()
        {
            // Isolated elapsed-time fixture after real dispatch, not a production progress edit.
            await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id", s.Id);
            var reward = Ok(p, s, await Post(p, "/api", s, "expedition/finish_auto", new() { ["auth_ids"] = new JsonArray(auth) }));
            Assert.Equal("200", reward["reward"]!["ordinary_coin"]!.GetValue<string>());
        }
    }

    private static async Task<int> Prepare(MercenarySupportTestScope scope, SupportTestSession s)
    {
        var gear = (await scope.SeedAsync(s.Id))[0];
        foreach (var (auth, pos) in new[] { (A, 2), (B, 3) })
            await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
                "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
                $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,{pos},0,1,0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');", s.Id, auth);
        return gear;
    }
    private static async Task AssertNoDispatch(MercenarySupportTestScope scope, SupportTestSession s)
    {
        Assert.Equal(0, await RunningCount(scope, s));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_batch_accepts WHERE user_id=@user_id", s.Id));
        Assert.Equal(0, await LedgerCount(scope, s));
    }
    private static Task<long> RunningCount(MercenarySupportTestScope scope, SupportTestSession s) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status IN(30,50)", s.Id);
    private static Task<long> LedgerCount(MercenarySupportTestScope scope, SupportTestSession s) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", s.Id);
    private static void Enable(IWebHostBuilder b)
    {
        b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
        b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
    }
    private static JsonObject Deck(int id, int unit, int gear = 0) => ExpeditionDeckPolicyTests.Deck(id, unit, gear);
    private static JsonObject Body((int Auth, int Deck)[] selections, params JsonObject[] decks) => new()
    {
        ["accept_info"] = new JsonArray(selections.Select(s => new JsonObject { ["auth_id"] = s.Auth, ["deck_id"] = s.Deck,
            ["mercenary_info"] = null, ["original_mercenary_info"] = null, ["mercenary_use_info"] = null }).ToArray()),
        ["decks"] = new JsonArray(decks)
    };
    private static Task<ProtocolHttpResponse> Batch(ProtocolTestClient p, string prefix, SupportTestSession s, JsonObject body, string? op = null) =>
        Post(p, prefix, s, "expedition/accept_auto", body, op);
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient p, string prefix, SupportTestSession s, string route, JsonObject body, string? op = null) =>
        p.PostEncryptedAsync($"{prefix}/{route}", s.Key, body.DeepClone().AsObject(), s.UserId, s.Token, s.SessionId, operationId: op);
    private static JsonObject Ok(ProtocolTestClient p, SupportTestSession s, ProtocolHttpResponse r)
    {
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.Envelope.ToJsonString());
        return p.DecryptResponseBody(r, s.Key);
    }
    private static void Error(ProtocolHttpResponse r, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal(code, r.Envelope["error"]!["code"]!.GetValue<string>());
    }
}
