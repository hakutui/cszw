using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionDiscardEndpointTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task LastVisibleOfferUsesNativeTombstoneAndSurvivesConcurrentReplayRebuildAndRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject first;
        long auth;
        using (var factory = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(p, prefix);
            auth = PermanentExpeditionPolicy.ResolveAuthId(session.Id);
            var before = Ok(p, session, await Post(p, prefix, session, "user/home", new()));
            var assets = factory.Services.GetRequiredService<PostgresPlayerAssetStore>();
            var beforeAssets = System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(session.Id, CancellationToken.None));
            var results = await Task.WhenAll(Discard(p, prefix, session, auth, "discard-one"),
                Discard(p, prefix, session, auth, "discard-one"));
            first = Ok(p, session, results[0]);
            Assert.True(JsonNode.DeepEquals(first, Ok(p, session, results[1])));
            // Authenticated responses also preserve the common event cache;
            // discard still must not fabricate rewards or deck payloads.
            Assert.Equal(new[] { "opened_event_ids", "user_expedition_requests" }, first.Select(r => r.Key).Order());
            AssertState(first, auth, "40");
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", session.Id));
            var after = Ok(p, session, await Post(p, prefix, session, "user/home", new()));
            foreach (var name in new[] { "user_items", "user_units", "user_equipments", "user_decks", "user_expedition_decks" })
                Assert.True(JsonNode.DeepEquals(before[name], after[name]), name);
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", session.Id));
            Assert.Equal(beforeAssets, System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(session.Id, CancellationToken.None)));
        }
        using (var factory = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(p, prefix, session.Uuid);
            Assert.True(JsonNode.DeepEquals(first, Ok(p, session, await Discard(p, prefix, session, auth))));
            foreach (var route in new[] { "expedition/list", "expedition/check_expired" })
                AssertState(Ok(p, session, await Post(p, prefix, session, route, new())), auth, "40");
            Error(await Post(p, prefix, session, "expedition/accept", new()
                { ["auth_id"] = auth, ["deck_id"] = 1, ["decks"] = new JsonArray() }), "expedition_discarded");
            Error(await Post(p, prefix, session, "expedition/finish", new() { ["auth_id"] = auth }), "expedition_discarded");
        }
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task DrawingDiscardPreservesSiblingsAndRejectsForeignMalformedAndConflictingOperations(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var p = new ProtocolTestClient(factory.CreateClient());
        var a = await MercenarySupportTestScope.LoginAsync(p, prefix);
        var b = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await SeedBefore(scope, a.Id, 1_000_000_001, 2);
        await SeedBefore(scope, a.Id, 1_000_000_002, 3);
        await SeedBefore(scope, b.Id, 1_000_000_003, 2);
        var first = Ok(p, a, await Discard(p, prefix, a, 1_000_000_001, "discard"));
        AssertState(first, 1_000_000_001, "40");
        AssertState(first, 1_000_000_002, "20");
        Error(await Discard(p, prefix, a, 1_000_000_002, "discard"), "expedition_discard_operation_conflict");
        Error(await Discard(p, prefix, a, 1_000_000_003), "expedition_not_found");
        Error(await Discard(p, prefix, a, 0), "invalid_expedition_discard");
        Error(await Discard(p, prefix, a, (long)int.MaxValue + 1), "invalid_expedition_discard");
        Error(await Post(p, prefix, a, "expedition/discard", new() { ["auth_id"] = 1_000_000_002, ["reward"] = 999 }), "invalid_expedition_discard");
        Assert.True(JsonNode.DeepEquals(first, Ok(p, a, await Discard(p, prefix, a, 1_000_000_001, "another-key"))));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", a.Id));
        Assert.Equal(20, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", b.Id, 1_000_000_003));
    }

    [Theory]
    [InlineData(30)] [InlineData(50)] [InlineData(60)]
    public async Task StartedOrClaimedDrawingCannotBeDiscarded(int status)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await SeedBefore(scope, s.Id, 1_000_000_001, 2);
        await scope.ExecuteAsync($"UPDATE player_expeditions SET status={status},deck_id=1,accept_fingerprint='start'," +
            "finish_fingerprint='finish',finish_response_json='{}' WHERE user_id=@user_id", s.Id);
        Error(await Discard(p, "/api", s, 1_000_000_001), "expedition_discard_not_before");
        Assert.Equal(status, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", s.Id));
    }

    [Fact]
    public async Task FailedResponseRollsBackAndStaleSessionCannotDiscardAfterRelogin()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var store = factory.Services.GetRequiredService<IExpeditionStore>();
        var auth = PermanentExpeditionPolicy.ResolveAuthId(s.Id);
        var command = new ExpeditionDiscardCommand(s.Id, auth, true, DateTimeOffset.UtcNow,
            "rollback", _ => throw new InvalidOperationException("injected response failure")) { Session = s.StoreSession };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DiscardAsync(command, CancellationToken.None));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", s.Id));
        await SeedBefore(scope, s.Id, 1_000_000_001, 2);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DiscardAsync(command with { AuthId = 1_000_000_001 }, CancellationToken.None));
        Assert.Equal(20, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id", s.Id));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.DiscardAsync(command with
            { AuthId = 1_000_000_001, ResponseFactory = _ => "[]" }, CancellationToken.None));
        Assert.Equal(20, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", s.Id));
        var current = await MercenarySupportTestScope.LoginAsync(p, "/api", s.Uuid);
        Error(await Discard(p, "/api", s, auth), "unauthorized");
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() => store.DiscardAsync(command, CancellationToken.None));
        Ok(p, current, await Discard(p, "/api", current, auth));
    }

    [Fact]
    public async Task ClaimedPermanentNextOfferCanBeDiscardedWithoutTouchingPreviousRewards()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var auth = (int)PermanentExpeditionPolicy.ResolveAuthId(s.Id);
        var store = factory.Services.GetRequiredService<IExpeditionStore>();
        var assets = factory.Services.GetRequiredService<PostgresPlayerAssetStore>();
        var now = DateTimeOffset.UtcNow;
        await store.AcceptAsync(new(s.Id, auth, 1, "[]", "first-run",
            PermanentExpeditionRewardPolicy.RewardComponentRevision, now.AddHours(-4)), CancellationToken.None);
        await store.FinishAsync(new(s.Id, auth, "first-claim", PermanentExpeditionRewardPolicy.RewardComponentRevision,
            now, _ => "{}"), CancellationToken.None);
        var before = System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(s.Id, CancellationToken.None));
        AssertState(Ok(p, s, await Discard(p, "/api", s, auth)), auth, "40");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND claimed_at IS NOT NULL", s.Id));
        Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(await assets.GetAssetsAsync(s.Id, CancellationToken.None)));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", s.Id));
    }

    [Fact]
    public async Task NativeDispatchRacingDiscardHasExactlyOneWinnerAndNoPartialDeckSave()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(s.Id);
        await SeedBefore(scope, s.Id, 1_000_000_001, 2);
        var results = await Task.WhenAll(Discard(p, "/api", s, 1_000_000_001),
            Post(p, "/api", s, "expedition/accept", new()
            {
                ["auth_id"] = 1_000_000_001, ["deck_id"] = 1,
                ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201))
            }));
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, r => r.StatusCode == HttpStatusCode.BadRequest);
        var discarded = results[0].StatusCode == HttpStatusCode.OK;
        Assert.Equal(discarded ? 40 : 30, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id", s.Id));
        Assert.Equal(discarded ? 0 : 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_decks WHERE user_id=@user_id", s.Id));
        Assert.Equal(discarded ? 1 : 0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_discard_operations WHERE user_id=@user_id", s.Id));
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativeExpiredDrawingRemainsClaimableAndLastClaimReturnsCompletedTombstone(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var p = new ProtocolTestClient(factory.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await scope.SeedAsync(s.Id);
        Ok(p, s, await Discard(p, prefix, s, PermanentExpeditionPolicy.ResolveAuthId(s.Id)));
        await SeedBefore(scope, s.Id, 1_000_000_001, 2);
        Ok(p, s, await Post(p, prefix, s, "expedition/accept", new()
        {
            ["auth_id"] = 1_000_000_001, ["deck_id"] = 1,
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201))
        }));
        // Isolated elapsed-time fixture; the existing clock test covers actual
        // three-hour compatibility-time advancement. Never modifies a live player.
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id", s.Id);
        var expiredResponse = await Post(p, prefix, s, "expedition/check_expired", new());
        var expired = Ok(p, s, expiredResponse);
        AssertState(expired, 1_000_000_001, "30");
        Assert.Equal(50, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, 1_000_000_001));
        var finished = Ok(p, s, await Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = 1_000_000_001 }));
        Assert.Equal(2, finished["user_expedition_requests"]!.AsArray().Count);
        AssertState(finished, PermanentExpeditionPolicy.ResolveAuthId(s.Id), "40");
        AssertState(finished, 1_000_000_001, "50");
        Assert.Equal(60, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, 1_000_000_001));
        Assert.True(JsonNode.DeepEquals(finished, Ok(p, s, await Post(p, prefix, s,
            "expedition/finish", new() { ["auth_id"] = 1_000_000_001 }))));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", s.Id));
    }

    private static Task SeedBefore(MercenarySupportTestScope scope, long userId, int auth, int position) =>
        scope.ExecuteAsync($"INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position," +
            "event_id,request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
            $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,{position},0,1,0,0,NOW(),NOW()," +
            "NOW()+interval '3 hours',10800,'[]');", userId, auth);
    private static void Enable(IWebHostBuilder b)
    {
        b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
        b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
    }
    private static Task<ProtocolHttpResponse> Discard(ProtocolTestClient p, string prefix, SupportTestSession s, long auth, string? op = null) =>
        Post(p, prefix, s, "expedition/discard", new() { ["auth_id"] = auth }, op);
    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient p, string prefix, SupportTestSession s, string route, JsonObject body, string? op = null) =>
        p.PostEncryptedAsync($"{prefix}/{route}", s.Key, body.DeepClone().AsObject(), s.UserId, s.Token, s.SessionId, operationId: op);
    private static JsonObject Ok(ProtocolTestClient p, SupportTestSession s, ProtocolHttpResponse r)
    {
        Assert.True(r.StatusCode == HttpStatusCode.OK, r.Envelope.ToJsonString());
        return p.DecryptResponseBody(r, s.Key);
    }
    private static void AssertState(JsonObject body, long auth, string status) => Assert.Equal(status,
        Assert.Single(body["user_expedition_requests"]!.AsArray(), r => r!["auth_id"]!.GetValue<string>() == auth.ToString())!["status"]!.GetValue<string>());
    private static void Error(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }
}
