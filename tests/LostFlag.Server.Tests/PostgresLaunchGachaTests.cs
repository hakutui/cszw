using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaAlphaStoreTests
{
    public static IEnumerable<object[]> LaunchPoolSettlementCases() =>
        new[] { 30001, 30002, 30003, 30008, 30009, 30011, 30012, 30019, 30020, 90010 }
            .Select(poolId => new object[] { poolId, false })
            .Concat(FollowupGachaCatalog.PoolIds.Select(poolId => new object[] { poolId, true }));

    [Fact]
    public void LaunchPoolFixtureContainsEveryFollowupPrizeEntity()
    {
        var root = FindServerContentRoot();
        var launch = LaunchGachaCatalog.LoadFromContentRoot(root);
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(root).Units;
        var equipments = EquipmentProgressionCatalog.LoadFromContentRoot(root).Equipments;
        Assert.Equal(110, FollowupGachaCatalog.PoolIds.Count);
        foreach (var poolId in FollowupGachaCatalog.PoolIds)
        {
            var pool = Assert.Single(launch.Pools, candidate => candidate.PoolId == poolId);
            foreach (var prize in pool.Boxes.SelectMany(box => box.Prizes))
            {
                if (prize.AnyType == 2102)
                    Assert.Contains(units, unit => unit.CharacterVariationId == prize.AnyId);
                else
                    Assert.Contains(equipments, equipment => equipment.EquipmentId == prize.AnyId);
            }
        }
    }

    [Theory]
    [MemberData(nameof(LaunchPoolSettlementCases))]
    public async Task LaunchPoolSettlementIsAtomicAndReplaySurvivesMissingCatalog(int poolId, bool useUniversalTicket)
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 6600);
        if (useUniversalTicket)
        {
            var seed = await scope.AssetSettlements.TransactAsync(new PlayerAssetTransactionCommand(
                player.UserId, $"followup-ticket-seed-{poolId}", $"followup-ticket-seed-{poolId}",
                "normal_gacha_alpha_test_seed", 1, [new PlayerAssetMutation(2201, 5000001, 22)], "{}",
                new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero)), CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, seed.Status);
        }
        var root = FindServerContentRoot();
        var launch = LaunchGachaCatalog.LoadFromContentRoot(root);
        var pool = launch.Find(poolId)!;
        var allRevisions = new NormalGachaPoolRevisionCatalog(NormalGachaPrizeCatalog.LoadFromContentRoot(root), launch);
        var store = new PostgresNormalGachaAlphaStore(scope.Configuration, scope.Catalog, allRevisions, scope.AssetSettlements);
        var source = pool.Boxes.SelectMany(b => b.Prizes).First(p => p.AnyType == 2102 && p.PickupType == 1);
        var unit = scope.Catalog.Units.Single(u => u.CharacterVariationId == source.AnyId);
        var roll = new NormalGachaAlphaPrizeRoll(source.GachaPrizeId, NormalGachaAlphaPrizeKind.Unit,
            3, unit.UnitId, unit.CharacterVariationId, 0, 2102, unit.CharacterVariationId, 1);
        var selector = new GachaPresentationSelector(GachaPresentationCatalog.LoadFromContentRoot(root));
        var now = new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero);
        var singleButton = poolId * 100 + (useUniversalTicket ? 3 : 1);
        var tenButton = poolId * 100 + (useUniversalTicket ? 4 : 2);
        var currency = useUniversalTicket ? "2201/5000001" : "1002/0";
        var tenCost = useUniversalTicket ? 10 : 3000;
        var selected = 0;
        string Freeze(NormalGachaAlphaSettlement settled)
        {
            selected++;
            return JsonSerializer.Serialize(new { settled.PoolId, balance = settled.AfterAssets.FreeCoin, pv = selector.Select(settled).ToJsonObject() });
        }
        var command = new NormalGachaAlphaSettleCommand(player.UserId, tenButton,
            Enumerable.Repeat(roll, 10).ToArray(), $"gacha:v3:pool:{pool.PoolRevision}:button:{tenButton}:currency:{currency}:cost:{tenCost}",
            now, Freeze, $"launch-{poolId}", pool.PoolRevision, PoolId: poolId);
        var settled = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => store.SettleAsync(command, CancellationToken.None)));
        Assert.Single(settled, s => s.Status == NormalGachaAlphaSettlementStatus.Completed);
        Assert.Equal(2, settled.Count(s => s.Status == NormalGachaAlphaSettlementStatus.Replayed));
        Assert.Equal(1, selected);
        var first = settled.Single(s => s.Status == NormalGachaAlphaSettlementStatus.Completed);
        Assert.Equal(poolId, first.Settlement!.PoolId);
        Assert.Equal(useUniversalTicket ? 6600 : 3600, first.Settlement.AfterAssets.FreeCoin);
        if (useUniversalTicket)
            Assert.Equal(12, first.Settlement.AfterAssets.Items.Single(item => item.ItemId == 5000001).Amount);
        Assert.Single(first.Settlement.PrizeAcquisitions, a => a.Kind == NormalGachaAlphaAcquisitionKind.Unit);
        Assert.Equal(9, first.Settlement.PrizeAcquisitions.Count(a => a.Kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment));
        Assert.All(first.Settlement.PrizeAcquisitions.Skip(1), acquisition =>
            Assert.Equal(UnitRankUpCatalog.CommonMaterialItemId, acquisition.AwardAnyId));
        Assert.Equal(360, first.Settlement.AfterAssets.Items.Single(
            item => item.ItemId == UnitRankUpCatalog.CommonMaterialItemId).Amount);
        Assert.DoesNotContain(first.Settlement.AfterAssets.Items, item => item.ItemId == unit.SegmentItemId);
        // This store deliberately has only the old ordinary catalog; a successful
        // saved event order still replays without drawing or resolving its revision.
        var replay = await scope.Store.ReplayAsync(new(player.UserId, command.ButtonId, command.OperationId, now.AddDays(3)), CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay!.Status);
        Assert.Equal(first.ResponseJson, replay.ResponseJson);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed,
            (await scope.Store.SettleAsync(command, CancellationToken.None)).Status);
        foreach (var wrongButton in new[] { singleButton, 1000102 })
            Assert.Equal(NormalGachaAlphaSettlementStatus.Conflict,
                (await scope.Store.ReplayAsync(new(player.UserId, wrongButton, command.OperationId, now.AddDays(3)), CancellationToken.None))!.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Conflict,
            (await scope.Store.ReplayAsync(new(player.UserId, command.ButtonId, command.OperationId, now, "wrong-revision"), CancellationToken.None))!.Status);
        var throwing = command with { OperationId = "rollback", RequestFingerprint = "rollback", ResponseFactory = _ => throw new InvalidOperationException("fail-response") };
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SettleAsync(throwing, CancellationToken.None));
        var afterRollback = await store.SettleAsync(throwing with { ResponseFactory = Freeze }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, afterRollback.Status);
        Assert.Equal(useUniversalTicket ? 6600 : 600, afterRollback.Settlement!.AfterAssets.FreeCoin);
        if (useUniversalTicket)
            Assert.Equal(2, afterRollback.Settlement.AfterAssets.Items.Single(item => item.ItemId == 5000001).Amount);
        var noOperation = command with
        {
            OperationId = null, ButtonId = singleButton, DrawPrizes = [roll],
            RequestFingerprint = "launch-transport-window", RequestedAtUtc = now.AddMinutes(1)
        };
        var transport = await store.SettleAsync(noOperation, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, transport.Status);
        if (useUniversalTicket)
            Assert.Equal(1, transport.Settlement!.AfterAssets.Items.Single(item => item.ItemId == 5000001).Amount);
        var collidingIntent = noOperation with
        {
            PoolId = 10001, ButtonId = 1000101, PoolRevision = NormalGachaAlphaPolicy.PoolRevision,
            DrawPrizes = [UnitPrize(CurrentPoolPrimaryUnitId)]
        };
        Assert.Equal(NormalGachaAlphaSettlementStatus.Conflict,
            (await store.SettleAsync(collidingIntent, CancellationToken.None)).Status);
        var windowReplay = await scope.Store.ReplayAsync(new(player.UserId, noOperation.ButtonId, null, noOperation.RequestedAtUtc.AddSeconds(1)), CancellationToken.None);
        Assert.Equal(transport.ResponseJson, windowReplay!.ResponseJson);
        Assert.Null(await scope.Store.ReplayAsync(new(player.UserId, noOperation.ButtonId, null, noOperation.RequestedAtUtc.AddSeconds(16)), CancellationToken.None));
        var insufficient = await store.SettleAsync(command with { OperationId = "insufficient", RequestFingerprint = "insufficient" }, CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, insufficient.Status);
        var shortageReplay = await scope.Store.ReplayAsync(new(player.UserId, tenButton, "insufficient", now.AddDays(3)), CancellationToken.None);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, shortageReplay!.Status);
        Assert.Equal(insufficient.ResponseJson, shortageReplay.ResponseJson);
    }

    [Fact]
    public async Task LegacyOrderWithoutOperationColumnStillReplaysAfterPublicationChanges()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 300);
        var now = new DateTimeOffset(2026, 9, 6, 0, 0, 0, TimeSpan.Zero);
        var command = new NormalGachaAlphaSettleCommand(player.UserId, 1000101,
            [UnitPrize(CurrentPoolPrimaryUnitId)], "normal-gacha:v2:release:old-release:button:1000101",
            now, s => JsonSerializer.Serialize(s), "legacy-operation");
        var original = await scope.Store.SettleAsync(command, CancellationToken.None);
        await using var db = new NpgsqlConnection(scope.Configuration.GetConnectionString("LostFlag"));
        await db.OpenAsync();
        await using var legacy = new NpgsqlCommand("UPDATE normal_gacha_alpha_orders SET operation_id = NULL WHERE user_id = @user", db);
        legacy.Parameters.AddWithValue("user", player.UserId);
        Assert.Equal(1, await legacy.ExecuteNonQueryAsync());
        var replay = await scope.Store.ReplayAsync(new(player.UserId, 1000101, command.OperationId, now.AddDays(3)), CancellationToken.None);
        Assert.Equal(original.ResponseJson, replay!.ResponseJson);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
    }
}
