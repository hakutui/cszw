using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenaryRewardTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeBorrowFinishDirectoryAndReceiveAreDurableWithoutGuestOwnership(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(EnableBattle);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id);
        var body = StartBody(borrower, owner, support);
        await PostAsync(protocol, prefix + "/quest/battle_start", borrower, body);
        await PostAsync(protocol, prefix + "/quest/battle_start", borrower, body);
        var directory = await PostAsync(protocol, prefix + "/friend/mercenary_list", borrower, new());
        Assert.Empty(directory["user_mercenary_use_infos"]!.AsArray());
        var before = await CoinsAsync(factory.Services, owner);
        Assert.Empty((await PostAsync(protocol, prefix + "/mercenary/receive", owner, new(), "before-finish"))["mercenary_rewards"]!.AsArray());
        var finish = await PostAsync(protocol, prefix + "/quest/battle_finish", borrower, FinishBody(borrower));
        Assert.DoesNotContain(finish["user_units"]!.AsArray(), unit => unit!["unit_id"]!.GetValue<string>() == "201");
        var settledDirectory = await PostAsync(protocol, prefix + "/friend/mercenary_list", borrower, new());
        var use = Assert.Single(settledDirectory["user_mercenary_use_infos"]!.AsArray())!;
        Assert.Equal("1", use["use_count"]!.GetValue<string>());
        Assert.Equal(owner.UserId, use["owner_user_id"]!.GetValue<string>());
        foreach (var field in new[] { "last_use_time_raid", "last_use_time_expedition", "last_use_time_ruin" })
            Assert.Equal("", use[field]!.GetValue<string>());
        var finishReplay = await PostAsync(protocol, prefix + "/quest/battle_finish", borrower, FinishBody(borrower));
        Assert.True(JsonNode.DeepEquals(finish, finishReplay));
        var home = await PostAsync(protocol, prefix + "/user/home", owner, new());
        Assert.Equal("1", home["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "60")!["data"]![0]!["count"]!.ToString());
        var nativeClaim = new JsonObject { ["user_id"] = owner.Id, ["uuid"] = owner.Uuid,
            ["request_id"] = new string('x', 128) };
        var received = await PostAsync(protocol, prefix + "/mercenary/receive", owner, nativeClaim);
        AssertReward(received, 1, 1000, overflow: false);
        Assert.Equal("0", received["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "60")!["data"]![0]!["count"]!.ToString());
        Assert.Equal(before + 1000, await CoinsAsync(factory.Services, owner));
        using var rebuilt = scope.Factory(EnableBattle);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = await PostAsync(new ProtocolTestClient(rebuiltClient), prefix + "/mercenary/receive", owner,
            (JsonObject)nativeClaim.DeepClone());
        Assert.True(JsonNode.DeepEquals(received, replay));
        Assert.Equal(before + 1000, await CoinsAsync(rebuilt.Services, owner));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=201;", borrower.Id));
        var invalid = await protocol.PostEncryptedAsync(prefix + "/mercenary/receive", owner.Key,
            new JsonObject { ["owner_user_id"] = borrower.Id }, owner.UserId, owner.Token, owner.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task PendingLegacyAndNewRewardsKeepTheirFrozenAmounts()
    {
        Assert.Equal(1000, MercenaryRewardPolicy.VictoryOrdinaryCoin);
        Assert.Equal(1000, ExpeditionMercenaryPolicy.CompletionCoin);
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        await EarnAsync(factory.Services, borrower, owner, support, "legacy-frozen");
        await scope.ExecuteAsync("UPDATE mercenary_battle_uses SET reward_ordinary_coin=100," +
            "rule_revision='mercenary-normal-rewards-local/v1' WHERE borrower_user_id=@user_id;", borrower.Id);
        await EarnAsync(factory.Services, borrower, owner, support, "new-frozen");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses " +
            "WHERE borrower_user_id=@user_id AND reward_ordinary_coin=1000 " +
            "AND rule_revision='mercenary-normal-rewards-local/v1';", borrower.Id));
        var received = await PostAsync(protocol, "/api/mercenary/receive", owner, new(), "mixed-frozen");
        AssertReward(received, 2, 1100, false);
        Assert.Equal(1100, await CoinsAsync(factory.Services, owner));
        Assert.True(JsonNode.DeepEquals(received, await PostAsync(protocol,
            "/api/mercenary/receive", owner, new(), "mixed-frozen")));
        Assert.Equal(1100, await CoinsAsync(factory.Services, owner));
    }

    [Fact]
    public async Task ClaimFailureRollsBackThenConcurrentClaimAndSupportClearPayOnlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        await EarnAsync(factory.Services, borrower, owner, support, "earned-1");
        var before = await CoinsAsync(factory.Services, owner);
        var rewards = factory.Services.GetRequiredService<IMercenaryRewardStore>();
        await scope.ExecuteAsync("CREATE FUNCTION reject_reward_claim() RETURNS trigger LANGUAGE plpgsql AS $$ " +
            "BEGIN RAISE EXCEPTION 'injected claim write failure'; END; $$; " +
            "CREATE TRIGGER reject_reward_claim BEFORE UPDATE OF claimed_at ON mercenary_battle_uses " +
            "FOR EACH ROW EXECUTE FUNCTION reject_reward_claim();", owner.Id);
        await Assert.ThrowsAsync<PostgresException>(() => rewards.ReceiveAsync(owner.StoreSession, "retry-claim", CancellationToken.None));
        Assert.Equal(before, await CoinsAsync(factory.Services, owner));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='mercenary_reward';", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='mercenary/receive';", owner.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_reward_claim ON mercenary_battle_uses; DROP FUNCTION reject_reward_claim();", owner.Id);
        var results = await Task.WhenAll(rewards.ReceiveAsync(owner.StoreSession, "retry-claim", CancellationToken.None),
            rewards.ReceiveAsync(owner.StoreSession, "retry-claim", CancellationToken.None));
        Assert.Single(results, result => result.Status == MercenarySupportStatus.Completed);
        Assert.Single(results, result => result.Status == MercenarySupportStatus.Replayed);
        Assert.Equal(before + 1000, await CoinsAsync(factory.Services, owner));
        await EarnAsync(factory.Services, borrower, owner, support, "earned-2");
        var cleared = await PostAsync(protocol, "/api/mercenary/start", owner,
            new JsonObject { ["user_mercenaries"] = new JsonArray() }, "clear-and-pay");
        Assert.Empty(cleared["user_mercenaries"]!.AsArray());
        AssertReward(cleared, 1, 1000, overflow: false);
        Assert.Equal(before + 2000, await CoinsAsync(factory.Services, owner));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL;", owner.Id));
    }

    [Fact]
    public async Task HeaderlessReceiveReplaysBrieflyThenCanClaimNewEarnings()
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => builder.ConfigureServices(services =>
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(clock))));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        var rewards = factory.Services.GetRequiredService<IMercenaryRewardStore>();
        await EarnAsync(factory.Services, borrower, owner, support, "first");
        var first = await rewards.ReceiveAsync(owner.StoreSession, null, CancellationToken.None);
        await EarnAsync(factory.Services, borrower, owner, support, "second");
        var retry = await rewards.ReceiveAsync(owner.StoreSession, null, CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Replayed, retry.Status);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(first.ResponseJson!), JsonNode.Parse(retry.ResponseJson!)));
        Assert.Equal(1000, await CoinsAsync(factory.Services, owner));
        clock.Now += TimeSpan.FromSeconds(16);
        var next = await rewards.ReceiveAsync(owner.StoreSession, null, CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, next.Status);
        Assert.Equal(2000, await CoinsAsync(factory.Services, owner));
        var rotated = await factory.Services.GetRequiredService<IPlayerStore>().LoginAsync(owner.Id, CancellationToken.None);
        Assert.NotEqual(owner.SessionId, rotated.SessionId);
        Assert.Equal(MercenarySupportStatus.Unauthorized,
            (await rewards.ReceiveAsync(owner.StoreSession, "stale-session", CancellationToken.None)).Status);
    }

    [Fact]
    public async Task OverflowKeepsWholeRewardsPendingUntilBalanceHasRoom()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        await EarnAsync(factory.Services, borrower, owner, support, "overflow");
        var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var fill = await assets.TransactAsync(new(owner.Id, "fill-boundary", "fill-boundary", "test", 0,
            [new(1101, 0, int.MaxValue - 50L)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, fill.Status);
        var first = await PostAsync(protocol, "/api/mercenary/receive", owner, new(), "full");
        AssertReward(first, 0, 0, overflow: true);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE owner_user_id=@user_id AND claimed_at IS NULL;", owner.Id));
        var spend = await assets.TransactAsync(new(owner.Id, "spend-boundary", "spend-boundary", "test", 0,
            [new(1101, 0, -1000)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, spend.Status);
        AssertReward(await PostAsync(protocol, "/api/mercenary/receive", owner, new(), "room"), 1, 1000, false);
        Assert.Equal(int.MaxValue - 50L, await CoinsAsync(factory.Services, owner));
    }

    [Fact]
    public async Task BoundedClaimReportsAllRemainingSlotsAndPaysEveryRecordAcrossBatches()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        await EarnAsync(factory.Services, borrower, owner, support, "batch-fixture");
        // Bulk boundary fixture cloned from a real settled ticket, not 1003 client battle acceptances.
        await scope.ExecuteAsync("WITH cloned AS (INSERT INTO battle_tickets " +
            "SELECT (jsonb_populate_record(NULL::battle_tickets,to_jsonb(t)||jsonb_build_object(" +
            "'ticket_id',gen_random_uuid(),'completed_at',t.completed_at+make_interval(secs=>n)))).* " +
            "FROM battle_tickets t CROSS JOIN generate_series(1,1002) n WHERE t.user_id=@user_id RETURNING *) " +
            "INSERT INTO mercenary_battle_uses " +
            "SELECT (jsonb_populate_record(NULL::mercenary_battle_uses,to_jsonb(u)||jsonb_build_object(" +
            "'ticket_id',c.ticket_id,'settled_at',c.completed_at,'mercenary_id'," +
            "CASE WHEN c.completed_at>u.settled_at+interval '1000 seconds' THEN 3 ELSE 2 END))).* " +
            "FROM mercenary_battle_uses u CROSS JOIN cloned c WHERE u.borrower_user_id=@user_id;", borrower.Id);
        var first = await PostAsync(protocol, "/api/mercenary/receive", owner, new(), "batch1");
        var rows = first["mercenary_rewards"]!.AsArray();
        Assert.Equal(3, rows.Count);
        Assert.Equal("1", rows[1]!["is_overflow"]!.GetValue<string>());
        Assert.Equal("0", rows[2]!["use_count"]!.GetValue<string>());
        Assert.Equal("1", rows[2]!["is_overflow"]!.GetValue<string>());
        Assert.Equal(1000000, await CoinsAsync(factory.Services, owner));
        await PostAsync(protocol, "/api/mercenary/receive", owner, new(), "batch2");
        Assert.Equal(1003000, await CoinsAsync(factory.Services, owner));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE owner_user_id=@user_id AND claimed_at IS NULL;", owner.Id));
    }

    [Fact]
    public async Task ExpiredBorrowHasUsageButCannotEarnOwnerReward()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        var ticket = await StartInternalAsync(factory.Services, borrower, owner, support, "expired");
        var finish = await factory.Services.GetRequiredService<PostgresBattleSettlementStore>().FinishAsync(
            borrower.Id, borrower.SessionId, ticket.TicketId!.Value, "expired-finish", 1, DateTimeOffset.UtcNow.AddDays(1),
            _ => throw new InvalidOperationException("An expired borrow must never settle"), CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Missing, finish.Status);
        Assert.Empty((await PostAsync(protocol, "/api/mercenary/receive", owner, new(), "expired"))["mercenary_rewards"]!.AsArray());
        Assert.Equal(0, await CoinsAsync(factory.Services, owner));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_battle_uses WHERE borrower_user_id=@user_id AND settled_at IS NULL;", borrower.Id));
    }

    [Fact]
    public async Task DefeatAndExpiredBorrowsDoNotCountOrRewardThenVictoryCountsOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var support = await PrepareAsync(scope, factory.Services, owner, borrower);
        var store = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var directory = factory.Services.GetRequiredService<IMercenaryDirectoryStore>();
        var defeated = await StartInternalAsync(factory.Services, borrower, owner, support, "defeat");
        Assert.Empty((await directory.ReadAsync(borrower.StoreSession, CancellationToken.None)).UseCounts);
        Assert.Equal(PersistentBattleFinishStatus.Completed, (await store.FinishDefeatAsync(borrower.Id,
            borrower.SessionId, defeated.TicketId!.Value, "defeat-finish", DateTimeOffset.UtcNow,
            _ => "{}", CancellationToken.None)).Status);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, (await store.FinishDefeatAsync(borrower.Id,
            borrower.SessionId, defeated.TicketId!.Value, "defeat-finish", DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("Defeat replay must use stored response"), CancellationToken.None)).Status);
        Assert.Empty((await directory.ReadAsync(borrower.StoreSession, CancellationToken.None)).UseCounts);
        var expired = await StartInternalAsync(factory.Services, borrower, owner, support, "expired-borrow");
        Assert.Equal(PersistentBattleFinishStatus.Missing, (await store.FinishAsync(borrower.Id,
            borrower.SessionId, expired.TicketId!.Value, "expired-finish", 1, DateTimeOffset.UtcNow.AddDays(1),
            _ => throw new InvalidOperationException("Expired borrow must not settle"), CancellationToken.None)).Status);
        Assert.Empty((await directory.ReadAsync(borrower.StoreSession, CancellationToken.None)).UseCounts);
        await EarnAsync(factory.Services, borrower, owner, support, "victory-after-failures");
        Assert.Equal(1, Assert.Single((await directory.ReadAsync(borrower.StoreSession, CancellationToken.None)).UseCounts).UseCount);
        var reward = await factory.Services.GetRequiredService<IMercenaryRewardStore>()
            .ReceiveAsync(owner.StoreSession, "claim-after-failures", CancellationToken.None);
        AssertReward(JsonNode.Parse(reward.ResponseJson!)!.AsObject(), 1, 1000, false);
    }

    private static void EnableBattle(IWebHostBuilder builder)
    {
        // Explicit disposable protocol fixture, not new-account/tutorial acceptance.
        builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
        builder.UseSetting("Quest:EnablePublishedStages", "true");
        builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
        builder.UseSetting("Quest:EnableBattleStartBridge", "true");
        builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
        builder.UseSetting("Quest:EnableBattleSettlement", "true");
        builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
    }

    private static async Task<MercenarySupportRecord> PrepareAsync(MercenarySupportTestScope scope,
        IServiceProvider services, SupportTestSession owner, SupportTestSession borrower)
    {
        await scope.SeedAsync(borrower.Id);
        var gear = (await scope.SeedAsync(owner.Id))[0];
        MercenarySupportSelection[] selections = [new(1, 201, [new(1, gear)])];
        var store = services.GetRequiredService<IMercenarySupportStore>();
        var result = await store.SaveAsync(new(owner.StoreSession, selections, "set-support",
            MercenarySupportPolicy.Fingerprint(selections), DateTimeOffset.UtcNow),
            rows => MercenarySupportFlowService.BuildResponse(owner.Id, rows, true).ToJsonString(), CancellationToken.None);
        Assert.Equal(MercenarySupportStatus.Completed, result.Status);
        return Assert.Single((await store.ReadAsync(owner.StoreSession, CancellationToken.None))!);
    }

    private static Task<PersistentBattleTicketStartResult> StartInternalAsync(IServiceProvider services,
        SupportTestSession borrower, SupportTestSession owner, MercenarySupportRecord support, string operation) =>
        services.GetRequiredService<PostgresBattleSettlementStore>().StartAsync(borrower.Id, borrower.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new(1, 101), new(3, 201) { Mercenary = new(owner.Id, 1, support.AuthId, PostgresMercenaryBorrowSnapshotLoader.Revision) }],
            operation, DateTimeOffset.UtcNow, CancellationToken.None, allowSameSessionRepeat: true);

    private static async Task EarnAsync(IServiceProvider services, SupportTestSession borrower,
        SupportTestSession owner, MercenarySupportRecord support, string operation)
    {
        var ticket = await StartInternalAsync(services, borrower, owner, support, operation);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, ticket.Status);
        var result = await services.GetRequiredService<PostgresBattleSettlementStore>().FinishAsync(
            borrower.Id, borrower.SessionId, ticket.TicketId!.Value, operation + "-finish", 1, DateTimeOffset.UtcNow,
            _ => "{}", CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, result.Status);
    }

    private static async Task<long> CoinsAsync(IServiceProvider services, SupportTestSession player) =>
        (await services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(player.Id, CancellationToken.None)).OrdinaryCoin;

    private static async Task<JsonObject> PostAsync(ProtocolTestClient protocol, string route,
        SupportTestSession player, JsonObject body, string? operationId = null)
    {
        var response = await protocol.PostEncryptedAsync(route, player.Key, body,
            player.UserId, player.Token, player.SessionId, operationId: operationId);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, player.Key);
    }

    private static void AssertReward(JsonObject body, int count, long coin, bool overflow)
    {
        var row = Assert.Single(body["mercenary_rewards"]!.AsArray())!;
        Assert.Equal(count.ToString(), row["use_count"]!.GetValue<string>());
        Assert.Equal(coin.ToString(), row["reward_ordinary_coin"]!.GetValue<string>());
        Assert.Equal(overflow ? "1" : "0", row["is_overflow"]!.GetValue<string>());
    }

    private static JsonObject StartBody(SupportTestSession borrower, SupportTestSession owner, MercenarySupportRecord support) => new()
    {
        ["user_id"] = borrower.Id, ["uuid"] = borrower.Uuid, ["stage_id"] = 110110101, ["prologue_unit_id"] = 101,
        ["deck"] = new JsonArray(
            new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["mercenary"] = null,
                ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot =>
                    new JsonObject { ["slot"] = slot, ["auth_id"] = 0 }).ToArray()) },
            new JsonObject { ["pos"] = 3, ["unit_id"] = 0, ["equipments"] = new JsonArray(),
                ["mercenary"] = new JsonObject { ["user_id"] = checked((int)owner.Id), ["mercenary_id"] = 1,
                    ["auth_id"] = support.AuthId, ["mercenary_info"] = new JsonObject { ["unit_id"] = 201, ["level"] = 9999 } } })
    };

    private static JsonObject FinishBody(SupportTestSession borrower) => new()
    {
        ["user_id"] = borrower.Id, ["uuid"] = borrower.Uuid, ["battle_result_type"] = 1,
        ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
        ["units"] = new JsonArray(new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
            new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }),
        ["enemies"] = new JsonArray(new JsonObject { ["pos"] = 1, ["hp"] = 0 }, new JsonObject { ["pos"] = 3, ["hp"] = 0 }),
        ["summoned_units"] = new JsonArray()
    };

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
