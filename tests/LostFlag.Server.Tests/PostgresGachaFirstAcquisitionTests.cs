using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresNormalGachaAlphaStoreTests
{
    [Fact]
    public async Task RepeatedEquipmentIsFirstOnlyOnceAcrossSameAndLaterDraws()
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 3300);
        var requestedAt = new DateTimeOffset(2026, 9, 28, 1, 0, 0, TimeSpan.Zero);
        var prize = EquipmentPrize(10_001_037, 11_001, rarity: 1);

        var tenDraw = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                player.UserId,
                NormalGachaAlphaPolicy.TenDrawButtonId,
                Enumerable.Repeat(prize, 10).ToArray(),
                "normal-gacha-equipment-first-acquisition-ten",
                requestedAt,
                _ => "{}",
                "normal-gacha-equipment-first-acquisition-ten"),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, tenDraw.Status);
        Assert.Equal(10, tenDraw.Settlement!.PrizeAcquisitions.Count);
        Assert.True(tenDraw.Settlement.PrizeAcquisitions[0].IsFirstAcquisition);
        Assert.All(
            tenDraw.Settlement.PrizeAcquisitions.Skip(1),
            acquisition => Assert.False(acquisition.IsFirstAcquisition));

        var laterDraw = await DrawEquipmentForFirstAcquisitionAsync(
            scope,
            player.UserId,
            prize,
            requestedAt.AddMinutes(1),
            "normal-gacha-equipment-first-acquisition-later");

        Assert.False(laterDraw.IsFirstAcquisition);
    }

    [Theory]
    [InlineData("sold")]
    [InlineData("consumed")]
    [InlineData("warehouse")]
    public async Task HistoricalEquipmentDispositionStillPreventsFirstAcquisition(string disposition)
    {
        await using var scope = await PostgresNormalGachaAlphaScope.CreateAsync();
        var player = await scope.CreatePlayerAsync();
        await scope.GrantFreePreciousCoinAsync(player.UserId, 900);
        var requestedAt = new DateTimeOffset(2026, 9, 28, 2, 0, 0, TimeSpan.Zero);
        var prize = EquipmentPrize(10_001_037, 11_001, rarity: 1);
        var first = await DrawEquipmentForFirstAcquisitionAsync(
            scope,
            player.UserId,
            prize,
            requestedAt,
            $"normal-gacha-equipment-history-{disposition}-first");
        Assert.True(first.IsFirstAcquisition);

        switch (disposition)
        {
            case "sold":
                var sale = await scope.EquipmentReader.SellAsync(
                    EquipmentSaleCommand(
                        player,
                        [first.EquipmentAuthId!.Value],
                        requestedAt.AddSeconds(1),
                        "normal-gacha-equipment-history-sold"),
                    CancellationToken.None);
                Assert.Equal(PlayerEquipmentSaleStatus.Completed, sale.Status);
                break;

            case "consumed":
                var target = await DrawEquipmentForFirstAcquisitionAsync(
                    scope,
                    player.UserId,
                    EquipmentPrize(10_001_038, 11_002, rarity: 1),
                    requestedAt.AddSeconds(1),
                    "normal-gacha-equipment-history-consumed-target");
                var progression = EquipmentProgressionCatalog.LoadFromContentRoot(
                    FindServerContentRoot());
                var enhancement = await scope.EquipmentReader.EnhanceAsync(
                    new PlayerEquipmentEnhancementCommand(
                        player.UserId,
                        player.AccessToken,
                        player.SessionId,
                        player.DeviceUuid,
                        target.EquipmentAuthId!.Value,
                        [first.EquipmentAuthId!.Value],
                        PlayerEquipmentEnhancementPolicy.BuildRequestFingerprint(
                            target.EquipmentAuthId.Value,
                            [first.EquipmentAuthId.Value]),
                        requestedAt.AddSeconds(2),
                        equipmentId => equipmentId is 11_001 or 11_002
                            ? new PlayerEquipmentEnhancementMasterItem(
                                equipmentId,
                                PlayerEquipmentEnhancementPolicy.OrdinaryEquipmentType,
                                1,
                                24)
                            : null,
                        (equipment, master, offeredExp) => progression.Resolve(
                            equipment.EquipmentId,
                            master.Rarity,
                            equipment.Level,
                            equipment.Exp,
                            equipment.ExtendedCount,
                            offeredExp),
                        _ => "{}",
                        "normal-gacha-equipment-history-consumed"),
                    CancellationToken.None);
                Assert.Equal(PlayerEquipmentEnhancementStatus.Completed, enhancement.Status);
                break;

            case "warehouse":
                var warehouse = new PostgresPlayerEquipmentWarehouseStore(scope.Configuration);
                await warehouse.InitializeAsync(CancellationToken.None);
                var moved = await warehouse.MoveAsync(
                    WarehouseCommand(
                        player,
                        [first.EquipmentAuthId!.Value],
                        takeOut: false,
                        requestedAt.AddSeconds(1),
                        "normal-gacha-equipment-history-warehouse"),
                    CancellationToken.None);
                Assert.Equal(PlayerEquipmentWarehouseStatus.Completed, moved.Status);
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(disposition));
        }

        var repeated = await DrawEquipmentForFirstAcquisitionAsync(
            scope,
            player.UserId,
            prize,
            requestedAt.AddMinutes(1),
            $"normal-gacha-equipment-history-{disposition}-repeat");

        Assert.False(repeated.IsFirstAcquisition);
    }

    [Fact]
    public void LegacySettlementSnapshotKeepsPreFieldFirstAcquisitionSemantics()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var requestedAt = new DateTimeOffset(2026, 9, 28, 3, 0, 0, TimeSpan.Zero);
        var snapshotJson = JsonSerializer.Serialize(
            new
            {
                userId = 7L,
                poolId = NormalGachaAlphaPolicy.PoolId,
                poolRevision = NormalGachaAlphaPolicy.PoolRevision,
                buttonId = NormalGachaAlphaPolicy.TenDrawButtonId,
                freePreciousCoinCost = 3000,
                requestedAtUtc = requestedAt,
                beforeAssets = new
                {
                    skillPoints = 0L,
                    ordinaryCoin = 0L,
                    freeCoin = 3000L,
                    items = Array.Empty<object>()
                },
                afterAssets = new
                {
                    skillPoints = 0L,
                    ordinaryCoin = 0L,
                    freeCoin = 0L,
                    items = Array.Empty<object>()
                },
                prizeAcquisitions = new object[]
                {
                    new
                    {
                        drawIndex = 0,
                        sourcePrizeId = 1L,
                        rarity = 1,
                        unitId = (int?)101,
                        characterVariationId = (int?)101,
                        equipmentAuthId = (int?)null,
                        equipmentId = (int?)null,
                        kind = NormalGachaAlphaAcquisitionKind.Unit,
                        awardAnyType = 2102,
                        awardAnyId = 101L,
                        awardAmount = 1,
                        duplicateConversionPolicy = (string?)null
                    },
                    new
                    {
                        drawIndex = 1,
                        sourcePrizeId = 2L,
                        rarity = 1,
                        unitId = (int?)101,
                        characterVariationId = (int?)101,
                        equipmentAuthId = (int?)null,
                        equipmentId = (int?)null,
                        kind = NormalGachaAlphaAcquisitionKind.DuplicateSegment,
                        awardAnyType = 2201,
                        awardAnyId = 101L,
                        awardAmount = 1,
                        duplicateConversionPolicy = NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy
                    },
                    new
                    {
                        drawIndex = 2,
                        sourcePrizeId = 3L,
                        rarity = 1,
                        unitId = (int?)null,
                        characterVariationId = (int?)null,
                        equipmentAuthId = (int?)31,
                        equipmentId = (int?)11_001,
                        kind = NormalGachaAlphaAcquisitionKind.Equipment,
                        awardAnyType = 2501,
                        awardAnyId = 11_001L,
                        awardAmount = 1,
                        duplicateConversionPolicy = (string?)null
                    }
                }
            },
            options);

        Assert.DoesNotContain("isFirstAcquisition", snapshotJson, StringComparison.Ordinal);
        var settlement = JsonSerializer.Deserialize<NormalGachaAlphaSettlement>(
            snapshotJson,
            options);

        Assert.NotNull(settlement);
        Assert.True(settlement.PrizeAcquisitions[0].IsFirstAcquisition);
        Assert.False(settlement.PrizeAcquisitions[1].IsFirstAcquisition);
        Assert.True(settlement.PrizeAcquisitions[2].IsFirstAcquisition);
    }

    [Fact]
    public void NormalPrizeProjectionUsesExplicitFirstAcquisitionFlag()
    {
        var acquisition = new NormalGachaAlphaPrizeAcquisition(
            0,
            10_001_037,
            1,
            null,
            null,
            31,
            11_001,
            NormalGachaAlphaAcquisitionKind.Equipment,
            2501,
            11_001,
            1,
            null)
        {
            IsFirstAcquisition = false
        };
        var method = typeof(GachaFlowService).GetMethod(
            "BuildNormalPrize",
            BindingFlags.NonPublic | BindingFlags.Static);

        Assert.NotNull(method);
        var projected = Assert.IsType<JsonObject>(method.Invoke(null, [acquisition]));
        Assert.Equal("0", projected["is_first_time"]?.GetValue<string>());
    }

    private static async Task<NormalGachaAlphaPrizeAcquisition>
        DrawEquipmentForFirstAcquisitionAsync(
            PostgresNormalGachaAlphaScope scope,
            long userId,
            NormalGachaAlphaPrizeRoll prize,
            DateTimeOffset requestedAt,
            string operationId)
    {
        var result = await scope.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                userId,
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [prize],
                operationId,
                requestedAt,
                _ => "{}",
                operationId),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, result.Status);
        return Assert.Single(result.Settlement!.PrizeAcquisitions);
    }
}
