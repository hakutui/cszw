using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaAlphaStoreTests
{
    [Fact]
    public async Task PickupPitySharedCutoverAndNewWeekPreserveLegacyRows()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var user = (await scope.CreatePlayerAsync()).UserId;
        await scope.GrantFreePreciousCoinAsync(user, 20000);
        var (store, first) = PityCommand(scope, user);
        var (other, second) = PityCommand(scope, user, 30009);
        var cut = DateTimeOffset.Parse("2026-12-17T16:00:00Z");
        await SeedPity(scope, user, new(70, 140));
        var prior = first with { RequestedAtUtc = cut.AddTicks(-1), OperationId = "prior" };
        var old = (await store.SettleAsync(prior, default)).Settlement!.Pity!;
        Assert.Equal(new GachaPityState(80, 150), old.After);
        var fresh = first with { RequestedAtUtc = cut, OperationId = "new" };
        var start = (await store.SettleAsync(fresh, default)).Settlement!.Pity!;
        Assert.Equal(new GachaPityState(), start.Before);
        Assert.Equal("shared-mirror75-character150/v4", start.Policy);
        var next = second with { RequestedAtUtc = cut.AddDays(7), OperationId = "later" };
        var cross = (await other.SettleAsync(next, default)).Settlement!;
        Assert.Equal(30009, cross.PoolId);
        Assert.Equal(start.After, cross.Pity!.Before);
        Assert.Equal(new GachaPityState(20,20), cross.Pity.After);
        await store.SettleAsync(fresh, default);
        Assert.Equal(cross.Pity.After, await ReadPity(scope,user,int.MaxValue));
        await using (var conn = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag")))
        {
            await conn.OpenAsync();
            await using var grant = new NpgsqlCommand("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@u,2201,5000001,10) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=10",conn);
            grant.Parameters.AddWithValue("u",user);
            await grant.ExecuteNonQueryAsync();
        }
        var tickets = fresh with { ButtonId=NormalGachaAlphaPolicy.GetUniversalTicketButtonIds(30003).Item2,
            OperationId="tickets",RequestedAtUtc=cut.AddDays(8) };
        var ticketResult=(await store.SettleAsync(tickets,default)).Settlement!;
        Assert.Equal(new GachaPityState(30,30),ticketResult.Pity!.After);
        Assert.Equal(cross.AfterAssets.FreeCoin,ticketResult.AfterAssets.FreeCoin);
        await SeedPity(scope, user, new(65,140), int.MaxValue);
        var hit = (await other.SettleAsync(next with {OperationId = "new-collision"}, default)).Settlement!;
        Assert.Equal(new[] {9,10}, hit.Pity!.GuaranteedDrawIndexes);
        Assert.Equal(new GachaPityState(1,0), await ReadPity(scope,user,int.MaxValue));
        Assert.Equal(new GachaPityState(80,150), await ReadPity(scope,user,30003));
        Assert.Null(await ReadPity(scope,user,30009));
    }

    [Fact]
    public async Task PickupPityPersistsAcrossStoresAndPausesWithoutBackfillingHistory()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 15000);
        var (store, command) = PityCommand(scope, player.UserId);
        var disabled = command with { EnablePickupPity = false, OperationId = "before-activation" };
        Assert.Null((await store.SettleAsync(disabled, CancellationToken.None)).Settlement!.Pity);
        Assert.Null(await ReadPity(scope, player.UserId, 30003));
        var first = await store.SettleAsync(command, CancellationToken.None);
        Assert.Equal(new GachaPityState(), first.Settlement!.Pity!.Before);
        Assert.Equal(new GachaPityState(10, 10), await ReadPity(scope, player.UserId, 30003));
        await store.SettleAsync(disabled with { OperationId = "paused" }, CancellationToken.None);
        Assert.Equal(new GachaPityState(10, 10), await ReadPity(scope, player.UserId, 30003));
        var (rebuilt, _) = PityCommand(scope, player.UserId);
        var resumed = await rebuilt.SettleAsync(command with { OperationId = "resumed" }, CancellationToken.None);
        Assert.Equal(new GachaPityState(10, 10), resumed.Settlement!.Pity!.Before);
        Assert.Equal(new GachaPityState(20, 20), resumed.Settlement.Pity.After);
        var replay = await rebuilt.ReplayAsync(new(player.UserId, command.ButtonId, command.OperationId,
            command.RequestedAtUtc.AddDays(1)), CancellationToken.None);
        Assert.Equal(first.ResponseJson, replay!.ResponseJson);
        Assert.Equal(GachaPickupPity.Policy, replay.Settlement!.Pity!.Policy);
        Assert.Equal(new GachaPityState(10, 10), replay.Settlement!.Pity!.After);
        Assert.Null((await rebuilt.ReplayAsync(new(player.UserId, command.ButtonId, disabled.OperationId,
            command.RequestedAtUtc.AddDays(1)), CancellationToken.None))!.Settlement!.Pity);
    }

    [Fact]
    public async Task PickupPityConcurrentRetriesAndPoolUserIsolation()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 10000);
        var (store, command) = PityCommand(scope, player.UserId);
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => store.SettleAsync(command, CancellationToken.None)));
        Assert.Single(results, r => r.Status == NormalGachaAlphaSettlementStatus.Completed);
        Assert.Equal(2, results.Count(r => r.Status == NormalGachaAlphaSettlementStatus.Replayed));
        Assert.Equal(new GachaPityState(10, 10), await ReadPity(scope, player.UserId, 30003));
        var distinct = await Task.WhenAll(Enumerable.Range(0, 2).Select(i => store.SettleAsync(command with
            { OperationId = "distinct-" + i }, CancellationToken.None)));
        Assert.All(distinct, r => Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, r.Status));
        Assert.Equal(new[] { 10, 20 }, distinct.Select(r => r.Settlement!.Pity!.Before.CharacterMisses).Order());
        Assert.Equal(new GachaPityState(30, 30), await ReadPity(scope, player.UserId, 30003));
        var (_, otherPool) = PityCommand(scope, player.UserId, 30009, single: true);
        var poolResult = await store.SettleAsync(otherPool with { OperationId = "other-pool" }, CancellationToken.None);
        Assert.Equal(new GachaPityState(), poolResult.Settlement!.Pity!.Before);
        var otherUser = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(otherUser.UserId, 3000);
        Assert.Equal(new GachaPityState(), (await store.SettleAsync(command with { UserId = otherUser.UserId },
            CancellationToken.None)).Settlement!.Pity!.Before);
        Assert.Equal(new GachaPityState(30, 30), await ReadPity(scope, player.UserId, 30003));
    }

    [Fact]
    public async Task PickupPityGuaranteesDuplicateUpAndTenPullCollisionAtomically()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 10000);
        var (store, command) = PityCommand(scope, player.UserId);
        await SeedPity(scope, player.UserId, new(115, 240));
        var result = await store.SettleAsync(command, CancellationToken.None);
        Assert.Equal(new[] { 9, 10 }, result.Settlement!.Pity!.GuaranteedDrawIndexes);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Equipment, result.Settlement.PrizeAcquisitions[8].Kind);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, result.Settlement.PrizeAcquisitions[9].Kind);
        Assert.Equal(new GachaPityState(1, 0), await ReadPity(scope, player.UserId, 30003));
        await SeedPity(scope, player.UserId, new(115, 240));
        var duplicate = await store.SettleAsync(command with { OperationId = "duplicate-guarantee" }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.DuplicateSegment, duplicate.Settlement!.PrizeAcquisitions[9].Kind);
        Assert.Equal(new GachaPityState(1, 0), duplicate.Settlement.Pity!.After);
        var naturalUp = command.PickupDrawFactory!(NormalGachaAlphaPrizeKind.Unit);
        var natural = await store.SettleAsync(command with { OperationId = "natural-duplicate",
            ButtonId = 3000301, DrawPrizesFactory = null, DrawPrizes = [naturalUp] }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.DuplicateSegment, Assert.Single(natural.Settlement!.PrizeAcquisitions).Kind);
        Assert.Equal(new GachaPityState(2, 0), natural.Settlement.Pity!.After);
    }

    [Fact]
    public async Task PickupPityFailedSettlementAndTransportReplayDoNotAdvanceCounters()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        var (store, command) = PityCommand(scope, player.UserId, single: true);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance,
            (await store.SettleAsync(command, CancellationToken.None)).Status);
        Assert.Null(await ReadPity(scope, player.UserId, 30003));
        await scope.GrantFreePreciousCoinAsync(player.UserId, 600);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance,
            (await store.SettleAsync(command, CancellationToken.None)).Status);
        var failure = command with { OperationId = "fail-response", ResponseFactory = _ => throw new InvalidOperationException("response-failure") };
        await SeedPity(scope, player.UserId, new(124, 20));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SettleAsync(failure, CancellationToken.None));
        Assert.Equal(new GachaPityState(124, 20), await ReadPity(scope, player.UserId, 30003));
        var noHeader = command with { OperationId = null };
        var success = await store.SettleAsync(noHeader, CancellationToken.None);
        Assert.Equal(300, success.Settlement!.AfterAssets.FreeCoin);
        Assert.Equal(new GachaPityState(0, 21), success.Settlement.Pity!.After);
        var transportReplay = await store.SettleAsync(noHeader with { EnablePickupPity = false,
            DrawPrizesFactory = () => throw new Exception("Replay must not draw") }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, transportReplay.Status);
        Assert.Equal(success.ResponseJson, transportReplay.ResponseJson);
        Assert.Equal(new GachaPityState(0, 21), await ReadPity(scope, player.UserId, 30003));
        var noFunds = noHeader with { ButtonId = 3000302, OperationId = "existing-counter-shortage",
            DrawPrizesFactory = () => Enumerable.Repeat(command.DrawPrizesFactory!()[0], 10).ToArray() };
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, (await store.SettleAsync(noFunds, CancellationToken.None)).Status);
        Assert.Equal(new GachaPityState(0, 21), await ReadPity(scope, player.UserId, 30003));
    }

    [Theory]
    [InlineData(124, 250)]
    [InlineData(149, 298)]
    [InlineData(148, 299)]
    public async Task LegacyOverduePityPersistsRollbackAndResolvesOnFollowingSingles(int mirrors, int characters)
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 900);
        var (store, command) = PityCommand(scope, player.UserId, single: true);
        var before = new GachaPityState(mirrors, characters);
        await SeedPity(scope, player.UserId, before);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SettleAsync(command with
        {
            OperationId = "legacy-rollback", ResponseFactory = _ => throw new InvalidOperationException("response-failure")
        }, CancellationToken.None));
        Assert.Equal(before, await ReadPity(scope, player.UserId, 30003));

        var character = await store.SettleAsync(command, CancellationToken.None);
        Assert.Equal(before, character.Settlement!.Pity!.Before);
        Assert.Equal(GachaPickupPity.Policy, character.Settlement.Pity.Policy);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Unit, Assert.Single(character.Settlement.PrizeAcquisitions).Kind);
        var intermediate = new GachaPityState(Math.Min(mirrors + 1, 149), 0);
        Assert.Equal(intermediate, await ReadPity(scope, player.UserId, 30003));
        var replay = await store.SettleAsync(command with { EnablePickupPity = false,
            DrawPrizesFactory = () => throw new Exception("Replay must not draw") }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal(character.ResponseJson, replay.ResponseJson);
        Assert.Equal(intermediate, await ReadPity(scope, player.UserId, 30003));

        var (rebuilt, _) = PityCommand(scope, player.UserId, single: true);
        var mirror = await rebuilt.SettleAsync(command with { OperationId = "legacy-next-mirror" }, CancellationToken.None);
        Assert.Equal(intermediate, mirror.Settlement!.Pity!.Before);
        Assert.Equal(NormalGachaAlphaAcquisitionKind.Equipment, Assert.Single(mirror.Settlement.PrizeAcquisitions).Kind);
        Assert.Equal(new GachaPityState(0, 1), await ReadPity(scope, player.UserId, 30003));
        Assert.Equal(300, mirror.Settlement.AfterAssets.FreeCoin);
    }

    [Fact]
    public async Task FrozenLegacyPolicyReceiptReplaysWithoutReapplyingCurrentLimits()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 6000);
        var (store, command) = PityCommand(scope, player.UserId);
        command = command with { OperationId = "frozen-legacy-receipt",
            ResponseFactory = _ => "{\"result\":\"frozen-legacy\"}" };
        await SeedPity(scope, player.UserId, new(115, 240));
        var settled = await store.SettleAsync(command, CancellationToken.None);
        var frozen = settled.Settlement! with
        {
            Pity = new("pickup-mirror150-character300/v1", new(140, 290), new(1, 0), [9, 10])
        };
        await using (var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag")))
        {
            await connection.OpenAsync();
            await using var update = new NpgsqlCommand("""
                UPDATE normal_gacha_alpha_orders SET settlement_json=@s
                WHERE user_id=@u AND operation_id=@o;
                """, connection);
            update.Parameters.AddWithValue("s", JsonSerializer.Serialize(frozen, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            update.Parameters.AddWithValue("u", player.UserId);
            update.Parameters.AddWithValue("o", command.OperationId!);
            Assert.Equal(1, await update.ExecuteNonQueryAsync());
        }
        var transportReplay = await store.SettleAsync(command with { EnablePickupPity = false,
            DrawPrizesFactory = () => throw new Exception("Frozen receipt must not draw"),
            ResponseFactory = _ => throw new Exception("Frozen receipt must not rebuild its response") }, CancellationToken.None);
        Assert.Equal(settled.ResponseJson, transportReplay.ResponseJson);
        var replay = await store.ReplayAsync(new(player.UserId, command.ButtonId, command.OperationId,
            command.RequestedAtUtc), CancellationToken.None);
        Assert.NotNull(replay);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal(settled.ResponseJson, replay.ResponseJson);
        Assert.Equal("pickup-mirror150-character300/v1", replay.Settlement!.Pity!.Policy);
        Assert.Equal(new GachaPityState(140, 290), replay.Settlement.Pity.Before);
        Assert.Equal(new GachaPityState(1, 0), replay.Settlement.Pity.After);
        Assert.Equal(new[] { 9, 10 }, replay.Settlement.Pity.GuaranteedDrawIndexes);
        Assert.Equal(new GachaPityState(1, 0), await ReadPity(scope, player.UserId, 30003));
    }

    private static (PostgresNormalGachaAlphaStore, NormalGachaAlphaSettleCommand) PityCommand(
        PostgresNormalGachaAlphaScope scope, long userId, int poolId = 30003, bool single = false)
    {
        var root = FindServerContentRoot();
        var catalog = LaunchGachaCatalog.LoadFromContentRoot(root);
        var revision = catalog.Find(poolId)!.ToRevision();
        var source = revision.LaunchPool!.Boxes.SelectMany(b => b.Prizes).First(p => p.Tier == NormalGachaPrizeTier.EquipmentOneStar);
        var miss = new NormalGachaAlphaPrizeRoll(source.GachaPrizeId, NormalGachaAlphaPrizeKind.Equipment, 1, 0, 0, (int)source.AnyId, 2501, source.AnyId, 1);
        var prizes = NormalGachaPrizeCatalog.LoadFromContentRoot(root);
        var draw = new NormalGachaPrizeDrawService(prizes, scope.Catalog, new PityFirstRandom());
        var buttonId = poolId * 100 + (single ? 1 : 2);
        return (new(scope.Configuration, scope.Catalog, new(prizes, catalog), scope.AssetSettlements),
            new(userId, buttonId, null, $"pity:button:{buttonId}", new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero),
                s => JsonSerializer.Serialize(s), "pity-first", revision.Id,
                () => Enumerable.Repeat(miss, single ? 1 : 10).ToArray(), poolId, true,
                kind => draw.DrawPickup(revision, kind)));
    }

    private sealed class PityFirstRandom : INormalGachaRandomSource { public int GetInt32(int bound) => 0; }

    private static async Task<GachaPityState?> ReadPity(PostgresNormalGachaAlphaScope scope, long user, int pool)
    {
        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT mirror_misses, character_misses FROM player_gacha_pickup_pity WHERE user_id=@u AND pool_id=@p", connection);
        query.Parameters.AddWithValue("u", user); query.Parameters.AddWithValue("p", pool);
        await using var reader = await query.ExecuteReaderAsync();
        return await reader.ReadAsync() ? new(reader.GetInt32(0), reader.GetInt32(1)) : null;
    }

    private static async Task SeedPity(PostgresNormalGachaAlphaScope scope, long user, GachaPityState state, int key = 30003)
    {
        await using var connection = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand("""
            INSERT INTO player_gacha_pickup_pity VALUES (@u,@key,@m,@c,now()) ON CONFLICT(user_id,pool_id)
            DO UPDATE SET mirror_misses=@m, character_misses=@c;
            """, connection);
        query.Parameters.AddWithValue("u", user); query.Parameters.AddWithValue("key",key); query.Parameters.AddWithValue("m", state.MirrorMisses); query.Parameters.AddWithValue("c", state.CharacterMisses);
        await query.ExecuteNonQueryAsync();
    }
}
