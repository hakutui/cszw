using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionBatchFinishEndpointTests
{
    private const int A = 1_000_000_001;
    private const int B = 1_000_000_002;
    // Deterministic first-ticket drops add one material ledger entry per good claim.
    private const int LedgerRowsPerClaim = 4;

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task NativeBatchClaimsRealRunsAndReplaysThroughBothClaimRoutesAfterRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession s;
        JsonObject first;
        using (var f = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            s = await MercenarySupportTestScope.LoginAsync(p, prefix);
            await Prepare(scope, p, prefix, s);
            var assets = f.Services.GetRequiredService<PostgresPlayerAssetStore>();
            var before = await assets.GetAssetsAsync(s.Id, CancellationToken.None);
            var checkedRows = Ok(p, s, await Post(p, prefix, s, "expedition/check_expired", new()));
            Assert.All(checkedRows["user_expedition_requests"]!.AsArray(), r => Assert.Equal("0", r!["is_expired"]!.GetValue<string>()));
            first = Ok(p, s, await Batch(p, prefix, s, [B, A], "claim"));
            AssertLearnedSkills(first);
            Assert.Equal("400", first["reward"]!["ordinary_coin"]!.GetValue<string>());
            // unit_exp_info carries one entry per settled request, so a two-member batch
            // publishes two. The per-entry amount is whatever the level cap let through,
            // so it is asserted against the unit snapshots rather than hard-coded.
            Assert.Equal(new[] { A.ToString(), B.ToString() },
                first["reward"]!["unit_exp_info"]!.AsArray().Select(e => e!["auth_id"]!.GetValue<string>()));
            var credited = ExpDelta(first);
            Assert.True(credited > 0, "batch claiming must actually settle unit EXP");
            Assert.Equal(credited, first["reward"]!["unit_exp_info"]!.AsArray()
                .Sum(e => int.Parse(e!["unit_exp"]!.GetValue<string>(), CultureInfo.InvariantCulture)));
            Assert.Equal(2, first["reward"]!["boost_unit_exp_info"]!.AsArray().Count);
            Assert.All(first["reward"]!["boost_unit_exp_info"]!.AsArray(),
                row => Assert.Equal("0", row!["unit_exp"]!.GetValue<string>()));
            Assert.Equal((2 * PermanentExpeditionPolicy.RewardConquestPoint).ToString(CultureInfo.InvariantCulture),
                first["reward"]!["conquest_point"]!.GetValue<string>());
            Assert.Null(first["success_type"]);
            Assert.Equal(new[] { A.ToString(), B.ToString() }, first["success_info"]!.AsArray().Select(r => r!["auth_id"]!.GetValue<string>()));
            Assert.Equal(new[] { A.ToString(), B.ToString() }, first["rewards"]!.AsArray().Where(r => r!["is_fixed"]!.GetValue<string>() == "1").Select(r => r!["request_auth_id"]!.GetValue<string>()));
            Assert.All(first["rewards"]!.AsArray(), r => Assert.Equal("1", r!["added_num"]!.GetValue<string>()));
            Assert.Equal(new[] { "101", "201" }, first["before_user_expedition_decks"]!.AsArray().Select(d => d!["positions"]![0]!["unit_id"]!.GetValue<string>()));
            // The batch payload is ExtendRewardAutoData, whose member is the plural list
            // event_points, while the single-claim payload is ExtendRewardData with the
            // singular object event_point. Both shapes come out of BuildFinishResponse, so
            // the batch builder has to replace the member rather than inherit it.
            Assert.Equal("event_points", Assert.Single(first["extends_rewards"]!.AsObject()).Key);
            Assert.Empty(first["extends_rewards"]!["event_points"]!.AsArray());
            Assert.Equal(2, first["user_expedition_requests"]!.AsArray().Count(r => r!["status"]!.GetValue<string>() == "50"));
            Assert.All(first["user_expedition_requests"]!.AsArray(), r => Assert.Equal("0", r!["is_expired"]!.GetValue<string>()));
            var after = await assets.GetAssetsAsync(s.Id, CancellationToken.None);
            Assert.Equal(before.OrdinaryCoin + 400, after.OrdinaryCoin);
            Assert.Equal(before.ConquestPoint + 2 * PermanentExpeditionPolicy.RewardConquestPoint, after.ConquestPoint);
            Assert.Equal(before.Items.Where(i => i.ItemId == PermanentExpeditionPolicy.RewardItemId).Sum(i => i.Amount) + 2,
                after.Items.Single(i => i.ItemId == PermanentExpeditionPolicy.RewardItemId).Amount);
            Assert.Equal(after.Items.Single(i => i.ItemId == PermanentExpeditionPolicy.RewardItemId).Amount
                    .ToString(CultureInfo.InvariantCulture),
                Assert.Single(first["user_items"]!.AsArray(), item =>
                    item!["item_id"]!.GetValue<string>() == PermanentExpeditionPolicy.RewardItemId
                        .ToString(CultureInfo.InvariantCulture))!["item_num"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, prefix, s, [A, B]))));
            var single = Ok(p, s, await Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = A }));
            AssertLearnedSkills(single);
            Assert.Equal("200", single["reward"]!["ordinary_coin"]!.GetValue<string>());
            Assert.Equal("event_point", Assert.Single(single["extends_rewards"]!.AsObject()).Key);
            Assert.Null(single["extends_rewards"]!["event_point"]);
            Assert.Equal(2 * LedgerRowsPerClaim, await LedgerCount(scope, s));
        }
        using (var f = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            var current = await MercenarySupportTestScope.LoginAsync(p, prefix, s.Uuid);
            Assert.Equal(HttpStatusCode.BadRequest, (await Batch(p, prefix, s, [A, B], "claim")).StatusCode);
            Assert.True(JsonNode.DeepEquals(first, Ok(p, current, await Batch(p, prefix, current, [A, B], "claim"))));
            Assert.True(JsonNode.DeepEquals(first, Ok(p, current, await Batch(p, prefix, current, [A, B], "new-alias"))));
            Error(await Batch(p, prefix, current, [A], "claim"), "expedition_batch_operation_conflict");
            Assert.Equal(2 * LedgerRowsPerClaim, await LedgerCount(scope, current));
        }
    }

    [Fact]
    public async Task NotDueForeignDiscardedOrPreviouslySingleClaimedMemberRejectsWholeBatch()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        var foreign = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await Prepare(scope, p, "/api", s);
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at+interval '3 hours' WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, B);
        Error(await Batch(p, "/api", s, [A, B]), "expedition_batch_not_claimable");
        Error(await Batch(p, "/api", foreign, [A, B]), "expedition_not_found");
        Assert.Equal(0, await LedgerCount(scope, s));
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id", s.Id);
        Ok(p, s, await Post(p, "/api", s, "expedition/finish", new() { ["auth_id"] = A }));
        Error(await Batch(p, "/api", s, [A, B]), "expedition_batch_not_claimable");
        Assert.Equal(LedgerRowsPerClaim, await LedgerCount(scope, s));
        Ok(p, s, await Post(p, "/api", s, "expedition/discard", new() { ["auth_id"] = PermanentExpeditionPolicy.ResolveAuthId(s.Id) }));
        Error(await Batch(p, "/api", s, [B, PermanentExpeditionPolicy.ResolveAuthId(s.Id)]), "expedition_discarded");
        Assert.Equal(LedgerRowsPerClaim, await LedgerCount(scope, s));
        Ok(p, s, await Batch(p, "/api", s, [B]));
        Assert.Equal(2 * LedgerRowsPerClaim, await LedgerCount(scope, s));
    }

    [Fact]
    public async Task ConcurrentDuplicateAndOverlappingBatchNeverDoubleGrant()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await Prepare(scope, p, "/api", s);
        var duplicate = await Task.WhenAll(Batch(p, "/api", s, [A, B], "same"), Batch(p, "/api", s, [B, A], "same"));
        Assert.True(JsonNode.DeepEquals(Ok(p, s, duplicate[0]), Ok(p, s, duplicate[1])));
        Assert.Equal(2 * LedgerRowsPerClaim, await LedgerCount(scope, s));
        var second = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await Prepare(scope, p, "/api", second);
        var overlap = await Task.WhenAll(Batch(p, "/api", second, [A, B]), Batch(p, "/api", second, [A]));
        Assert.Single(overlap, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Single(overlap, r => r.StatusCode == HttpStatusCode.BadRequest);
        var claimedCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND status=60", second.Id);
        Assert.Equal(LedgerRowsPerClaim * claimedCount, await LedgerCount(scope, second));
    }

    [Fact]
    public async Task ChildResponseBatchResponseAndSqlFailureAllRollbackEveryMember()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await Prepare(scope, p, "/api", s);
        var store = (PostgresExpeditionStore)f.Services.GetRequiredService<IExpeditionStore>();
        var states = await store.ListAsync(s.Id, DateTimeOffset.UtcNow, CancellationToken.None);
        var calls = 0;
        var command = new ExpeditionBatchFinishCommand(s.StoreSession, [A, B], "failure", states[0].RewardRevision!,
            states.Max(r => r.EndAtUtc).AddSeconds(1), id => $"single-{id}",
            _ => ++calls == 2 ? throw new InvalidOperationException("child-response") : "{}", _ => "{}");
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.FinishBatchAsync(command, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.FinishBatchAsync(command with
            { SingleResponseFactory = _ => "{}", ResponseFactory = _ => throw new InvalidOperationException("batch-response") }, CancellationToken.None));
        await Assert.ThrowsAsync<Npgsql.PostgresException>(() => store.FinishBatchAsync(command with
            { SingleResponseFactory = _ => "{}", ResponseFactory = _ => "[]" }, CancellationToken.None));
        Assert.Equal(0, await LedgerCount(scope, s));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND (status=60 OR finish_response_json IS NOT NULL)", s.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_batch_claims WHERE user_id=@user_id", s.Id));
        var current = await MercenarySupportTestScope.LoginAsync(p, "/api", s.Uuid);
        await Assert.ThrowsAsync<LostFlag.Server.Protocol.ProtocolException>(() => store.FinishBatchAsync(command, CancellationToken.None));
        Ok(p, current, await Batch(p, "/api", current, [A, B]));
    }

    [Fact]
    public async Task HeaderlessReplayUsesRunIdentityAndAllowsNextPermanentRun()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, "/api");
        await scope.SeedAsync(s.Id);
        var auth = PermanentExpeditionPolicy.ResolveAuthId(s.Id);
        await Dispatch(scope, p, "/api", s, auth, 1, 101);
        var first = Ok(p, s, await Batch(p, "/api", s, [auth], "run1"));
        Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, "/api", s, [auth]))));
        await Dispatch(scope, p, "/api", s, auth, 1, 101);
        Assert.True(JsonNode.DeepEquals(first, Ok(p, s, await Batch(p, "/api", s, [auth], "run1"))));
        Assert.Equal(30, await scope.ScalarAsync("SELECT status FROM player_expeditions WHERE user_id=@user_id", s.Id));
        Ok(p, s, await Batch(p, "/api", s, [auth]));
        Assert.Equal(2 * LedgerRowsPerClaim, await LedgerCount(scope, s));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_batch_claims WHERE user_id=@user_id", s.Id));
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task NativeFireContractRewardIsCreditedForSingleAndMixedBatchClaimsAndReplaysAfterRelogin(
        string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject receipt;
        using (var f = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(p, prefix);
            // Keep this reward fixture below its character level cap: a new rank-1
            // account can legitimately receive less EXP than the Master reward.
            await scope.ExecuteAsync("UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;", session.Id);

            await Prepare(scope, p, prefix, session, 10, 2);
            var assets = f.Services.GetRequiredService<PostgresPlayerAssetStore>();
            var before = await assets.GetAssetsAsync(session.Id, CancellationToken.None);
            receipt = Ok(p, session, batch
                ? await Batch(p, prefix, session, [B, A], "native-reward")
                : await Post(p, prefix, session, "expedition/finish", new() { ["auth_id"] = A }, "native-reward"));
            var rewardRows = receipt["rewards"]!.AsArray().Where(r => r!["is_fixed"]!.GetValue<string>() == "1").ToArray();
            Assert.Contains(rewardRows, r => r!["any_id"]!.GetValue<string>() == "4000101"
                && r["any_num"]!.GetValue<string>() == "1");
            Assert.DoesNotContain(rewardRows, r => r!["any_id"]!.GetValue<string>() == "4000201");
            if (batch)
                Assert.Contains(rewardRows, r => r!["any_id"]!.GetValue<string>() == "4000301");
            Assert.Equal(batch ? 2 : 1, rewardRows.Length);
            Assert.Equal(batch ? "1360" : "960", receipt["reward"]!["ordinary_coin"]!.GetValue<string>());
            Assert.Equal(batch ? "1360" : "960", receipt["reward"]!["conquest_point"]!.GetValue<string>());
            Assert.Equal(batch ? 68 : 48, ExpDelta(receipt));
            AssertLearnedSkills(receipt);
            var after = await assets.GetAssetsAsync(session.Id, CancellationToken.None);
            long Count(PlayerAssetBalances balance, long item) => balance.Items.Where(i => i.ItemId == item).Sum(i => i.Amount);
            Assert.Equal(Count(before, 4000101) + (batch ? 3 : 2), Count(after, 4000101));
            Assert.Equal(Count(before, 4000201), Count(after, 4000201));
            Assert.Equal(Count(before, 4000301) + (batch ? 1 : 0), Count(after, 4000301));
            Assert.Equal(before.OrdinaryCoin + (batch ? 1360 : 960), after.OrdinaryCoin);
            Assert.Equal(before.ConquestPoint + (batch ? 1360 : 960), after.ConquestPoint);
        }
        using (var f = scope.Factory(Enable))
        {
            var p = new ProtocolTestClient(f.CreateClient());
            var current = await MercenarySupportTestScope.LoginAsync(p, prefix, session.Uuid);
            var replay = Ok(p, current, batch
                ? await Batch(p, prefix, current, [A, B], "native-reward")
                : await Post(p, prefix, current, "expedition/finish", new() { ["auth_id"] = A }, "native-reward"));
            Assert.True(JsonNode.DeepEquals(receipt, replay));
            Assert.Equal((batch ? 2 : 1) * LedgerRowsPerClaim, await LedgerCount(scope, current));
            Assert.True(JsonNode.DeepEquals(receipt, Ok(p, current, batch
                ? await Batch(p, prefix, current, [A, B])
                : await Post(p, prefix, current, "expedition/finish", new() { ["auth_id"] = A }))));
            Assert.Equal((batch ? 2 : 1) * LedgerRowsPerClaim, await LedgerCount(scope, current));
        }
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", true)]
    public async Task HakuExpeditionCreditsAllOwnedParticipantsAndReplaysSingleAndBatch(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await scope.ExecuteAsync("UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;", s.Id);
        await Prepare(scope, p, prefix, s, 10, 2, withHaku: true);
        var response = batch ? await Batch(p, prefix, s, [A, B], "haku-expedition") :
            await Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = A }, "haku-expedition");
        var body = Ok(p, s, response);
        Assert.Equal(96, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101", s.Id));
        Assert.Equal(96, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=8901", s.Id));
        Assert.Equal(batch ? 20 : 0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201", s.Id));
        if (!batch)
        {
            Assert.Equal("48", body["reward"]!["unit_exp"]!.GetValue<string>());
            Assert.Equal("48", body["reward"]!["boost_unit_exp"]!.GetValue<string>());
        }
        using var rebuilt = scope.Factory(Enable);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        var replay = batch ? await Batch(next, prefix, s, [A, B], "haku-expedition") :
            await Post(next, prefix, s, "expedition/finish", new() { ["auth_id"] = A }, "haku-expedition");
        Assert.True(JsonNode.DeepEquals(body, Ok(next, s, replay)));
        Assert.Equal(96, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101", s.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MixedBoostBatchRepairsFreshAndPersistedReplayWithoutRewritingReceipt(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;", session.Id);
        await scope.SeedAsync(session.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8903,5);" +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            "VALUES(@user_id,8903,0,2,100890301,1);", session.Id);
        foreach (var (auth, pos, unit, request) in new[] { (A, 2, 8903, 10), (B, 3, 201, 2) })
        {
            await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
                "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
                $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,{pos},0,{request},0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');",
                session.Id, auth);
            await Dispatch(scope, protocol, prefix, session, auth, pos - 1, unit);
        }
        var first = Ok(protocol, session, await Batch(protocol, prefix, session, [A, B], "boost-rows"));
        var boosts = first["reward"]!["boost_unit_exp_info"]!.AsArray();
        Assert.Equal(2, boosts.Count);
        Assert.Contains(boosts, row => row!["auth_id"]!.GetValue<string>() == A.ToString() &&
            int.Parse(row["unit_exp"]!.GetValue<string>(), CultureInfo.InvariantCulture) > 0);
        Assert.Contains(boosts, row => row!["auth_id"]!.GetValue<string>() == B.ToString() &&
            row["unit_exp"]!.GetValue<string>() == "0");
        var ledgerCount = await LedgerCount(scope, session);
        await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var query = new Npgsql.NpgsqlCommand(
            "SELECT response_json FROM player_expedition_batch_claims WHERE user_id=@user_id AND operation_key='explicit:boost-rows'", connection);
        query.Parameters.AddWithValue("user_id", session.Id);
        var storedJson = (string)(await query.ExecuteScalarAsync())!;
        Assert.Single(JsonNode.Parse(storedJson)!["reward"]!["boost_unit_exp_info"]!.AsArray());

        using var rebuilt = scope.Factory(Enable);
        var next = new ProtocolTestClient(rebuilt.CreateClient());
        Assert.True(JsonNode.DeepEquals(first, Ok(next, session,
            await Batch(next, prefix, session, [B, A], "boost-rows"))));
        Assert.True(JsonNode.DeepEquals(first, Ok(next, session,
            await Batch(next, prefix, session, [A, B]))));
        Assert.Equal(ledgerCount, await LedgerCount(scope, session));
        Assert.Equal(storedJson, (string)(await query.ExecuteScalarAsync())!);
    }

    private static async Task Prepare(MercenarySupportTestScope scope, ProtocolTestClient p, string prefix, SupportTestSession s,
        int firstRequestId = 1, int secondRequestId = 1, bool withHaku = false)
    {
        await scope.SeedAsync(s.Id);
        if (withHaku)
        {
            await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,8901,3);", s.Id);
            // Native initialization consumes learned rows; inserting a unit alone does not learn its passive.
            await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
                "VALUES(@user_id,8901,0,2,100890101,1);", s.Id);
        }
        await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) " +
            $"VALUES(@user_id,101,0,1,400010101,7),(@user_id,101,0,2,100010101,9),(@user_id,101,0,3,{TestCatalogLookup.RankPassive(101)},6) " +
            "ON CONFLICT(user_id,unit_id,learning_type,skill_slot) DO UPDATE SET skill_id=EXCLUDED.skill_id,skill_level=EXCLUDED.skill_level;", s.Id);
        foreach (var (auth, pos, unit) in new[] { (A, 2, 101), (B, 3, 201) })
        {
            await scope.ExecuteAsync("INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id," +
                "request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,deck_json) " +
                $"VALUES(@user_id,@auth_id,'{Guid.NewGuid():D}','expedition-permanent/v1',20,{pos},0,{(auth == A ? firstRequestId : secondRequestId)},0,0,NOW(),NOW(),NOW()+interval '3 hours',10800,'[]');", s.Id, auth);
            await Dispatch(scope, p, prefix, s, auth, pos - 1, unit, withHaku && auth == A);
        }
    }
    private static async Task Dispatch(MercenarySupportTestScope scope, ProtocolTestClient p, string prefix, SupportTestSession s, long auth, int deck, int unit, bool withHaku = false)
    {
        var formation = ExpeditionDeckPolicyTests.Deck(deck, unit);
        if (withHaku) formation["positions"]!.AsArray().Add(new JsonObject
            { ["pos"] = 2, ["unit_id"] = 8901, ["equipments"] = new JsonArray() });
        Ok(p, s, await Post(p, prefix, s, "expedition/accept", new() { ["auth_id"] = auth, ["deck_id"] = deck,
            ["decks"] = new JsonArray(formation) }));
        // These existing receipt/cumulative regressions also cover pre-update in-flight runs.
        // New dispatch/rating snapshots have separate end-to-end tests.
        await scope.ExecuteAsync("UPDATE player_expeditions SET deck_json=(deck_json::jsonb #- '{0,_server_expedition_outcome_v1}')::text " +
            "WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, (int)auth);
        // Bounded isolated elapsed-time fixture; original clock tests cover real time conversion.
        await scope.ExecuteAsync("UPDATE player_expeditions SET end_at=received_at WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, (int)auth);
    }

    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task ClaimsPreserveLearnedSkillsAndRepairLegacyEmptySkillReceiptsWithoutNewRewards(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await Prepare(scope, p, prefix, s);
        Task<ProtocolHttpResponse> Claim() => batch ? Batch(p, prefix, s, [A, B]) :
            Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = A });
        var first = Ok(p, s, await Claim());
        AssertLearnedSkills(first);
        var beforeLedger = await LedgerCount(scope, s);
        var legacy = first.DeepClone().AsObject();
        foreach (var field in new[] { "before_user_units", "user_units" })
            foreach (var unit in legacy[field]!.AsArray()) unit!["skills"] = new JsonArray();
        var table = batch ? "player_expedition_batch_claims" : "player_expeditions";
        var column = batch ? "response_json" : "finish_response_json";
        await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using (var query = new Npgsql.NpgsqlCommand(
            $"UPDATE {table} SET {column}=@response WHERE user_id=@user_id" + (batch ? "" : " AND auth_id=@auth_id"), connection))
        {
            query.Parameters.AddWithValue("response", legacy.ToJsonString());
            query.Parameters.AddWithValue("user_id", s.Id);
            if (!batch) query.Parameters.AddWithValue("auth_id", A);
            Assert.Equal(1, await query.ExecuteNonQueryAsync());
        }
        var replay = Ok(p, s, await Claim());
        Assert.True(JsonNode.DeepEquals(first, replay), "Only the legacy empty skills should be repaired.");
        Assert.Equal(beforeLedger, await LedgerCount(scope, s));
        await using var stored = new Npgsql.NpgsqlCommand($"SELECT {column} FROM {table} WHERE user_id=@user_id" +
            (batch ? "" : " AND auth_id=@auth_id"), connection);
        stored.Parameters.AddWithValue("user_id", s.Id);
        if (!batch) stored.Parameters.AddWithValue("auth_id", A);
        Assert.True(JsonNode.DeepEquals(legacy, JsonNode.Parse((string)(await stored.ExecuteScalarAsync())!)),
            "Repairing the outbound projection must not rewrite the original receipt.");
    }

    private static void AssertLearnedSkills(JsonObject response)
    {
        foreach (var field in new[] { "before_user_units", "user_units" })
        {
            var unit = Assert.Single(response[field]!.AsArray(), u => u!["unit_id"]!.GetValue<string>() == "101")!;
            Assert.Equal(new[] { "400010101", "100010101", TestCatalogLookup.RankPassive(101).ToString() },
                unit["skills"]!.AsArray().Select(s => s!["skill_id"]!.GetValue<string>()));
            Assert.Equal(new[] { "7", "9", "6" },
                unit["skills"]!.AsArray().Select(s => s!["skill_level"]!.GetValue<string>()));
        }
    }
    [Theory]
    [InlineData("/api", false)] [InlineData("/api0000", false)]
    [InlineData("/api", true)] [InlineData("/api0000", true)]
    public async Task SparseSlotsClaimTheDisplayedRunAndRepairOldReceiptsWithoutChangingLedgerOrStorage(string prefix, bool batch)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var f = scope.Factory(Enable);
        var p = new ProtocolTestClient(f.CreateClient());
        var s = await MercenarySupportTestScope.LoginAsync(p, prefix);
        await Prepare(scope, p, prefix, s);
        await scope.ExecuteAsync($"UPDATE player_expeditions SET position=CASE auth_id WHEN {A} THEN 5 ELSE 7 END WHERE user_id=@user_id", s.Id);
        var list = Ok(p, s, await Post(p, prefix, s, "expedition/list", new()));
        AssertNativeSelection(list);
        Task<ProtocolHttpResponse> ClaimA() => batch ? Batch(p, prefix, s, [A], "sparse") :
            Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = A });
        var first = Ok(p, s, await ClaimA());
        AssertNativeSelection(first);
        var legacy = first.DeepClone().AsObject();
        foreach (var row in legacy["user_expedition_requests"]!.AsArray())
            row!["position"] = row["auth_id"]!.GetValue<string>() == A.ToString() ? "5" :
                row["auth_id"]!.GetValue<string>() == B.ToString() ? "7" : "1";
        await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        var table = batch ? "player_expedition_batch_claims" : "player_expeditions";
        var field = batch ? "response_json" : "finish_response_json";
        await using (var update = new Npgsql.NpgsqlCommand($"UPDATE {table} SET {field}=@response WHERE user_id=@uid" +
            (batch ? "" : " AND auth_id=@auth"), connection))
        {
            update.Parameters.AddWithValue("response", legacy.ToJsonString());
            update.Parameters.AddWithValue("uid", s.Id);
            if (!batch) update.Parameters.AddWithValue("auth", A);
            Assert.Equal(batch ? 2 : 1, await update.ExecuteNonQueryAsync());
        }
        var replay = Ok(p, s, await ClaimA());
        Assert.True(JsonNode.DeepEquals(first, replay));
        AssertNativeSelection(replay);
        Assert.Equal(LedgerRowsPerClaim, await LedgerCount(scope, s));
        await using (var read = new Npgsql.NpgsqlCommand($"SELECT {field} FROM {table} WHERE user_id=@uid" +
            (batch ? " LIMIT 1" : " AND auth_id=@auth"), connection))
        {
            read.Parameters.AddWithValue("uid", s.Id);
            if (!batch) read.Parameters.AddWithValue("auth", A);
            Assert.True(JsonNode.DeepEquals(legacy, JsonNode.Parse((string)(await read.ExecuteScalarAsync())!)));
        }
        list = Ok(p, s, await Post(p, prefix, s, "expedition/list", new()));
        AssertNativeSelection(list);
        var visible = Assert.Single(list["user_expedition_requests"]!.AsArray(), row => row!["auth_id"]!.GetValue<string>() == B.ToString())!;
        var selected = list["user_expedition_requests"]![int.Parse(visible["position"]!.GetValue<string>()) - 1]!["auth_id"]!.GetValue<string>();
        Assert.Equal(B.ToString(), selected);
        Ok(p, s, await Post(p, prefix, s, "expedition/finish", new() { ["auth_id"] = selected }));
        Assert.Equal(2 * LedgerRowsPerClaim, await LedgerCount(scope, s));
        Assert.Equal(7, await scope.ScalarAsync("SELECT position FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id", s.Id, B));
    }

    private static void AssertNativeSelection(JsonObject body)
    {
        var rows = body["user_expedition_requests"]!.AsArray();
        foreach (var row in rows)
            Assert.Same(row, rows[int.Parse(row!["position"]!.GetValue<string>(), CultureInfo.InvariantCulture) - 1]);
    }
    private static void Enable(IWebHostBuilder b)
    {
        b.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
        b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
        b.ConfigureServices(services => services.AddSingleton<IExpeditionStore>(provider =>
            ActivatorUtilities.CreateInstance<PostgresExpeditionStore>(provider, (Func<int, int>)(_ => 0))));
    }
    // Total EXP the batch actually credited, read off the response's own unit snapshots.
    private static int ExpDelta(JsonObject response)
    {
        var before = response["before_user_units"]!.AsArray().ToDictionary(
            u => u!["unit_id"]!.GetValue<string>(),
            u => int.Parse(u!["exp"]!.GetValue<string>(), CultureInfo.InvariantCulture));
        return response["user_units"]!.AsArray().Sum(u =>
            int.Parse(u!["exp"]!.GetValue<string>(), CultureInfo.InvariantCulture) - before[u!["unit_id"]!.GetValue<string>()]);
    }
    private static Task<long> LedgerCount(MercenarySupportTestScope scope, SupportTestSession s) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='expedition'", s.Id);
    private static Task<ProtocolHttpResponse> Batch(ProtocolTestClient p, string prefix, SupportTestSession s, long[] ids, string? op = null) =>
        Post(p, prefix, s, "expedition/finish_auto", new() { ["auth_ids"] = new JsonArray(ids.Select(id => JsonValue.Create(id)).ToArray()) }, op);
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
