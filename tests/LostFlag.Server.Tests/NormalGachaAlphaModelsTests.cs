using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaAlphaModelsTests
{
    [Theory]
    [InlineData(NormalGachaAlphaPolicy.SingleDrawButtonId, 1, 300)]
    [InlineData(NormalGachaAlphaPolicy.TenDrawButtonId, 10, 3000)]
    public void ButtonDefinitionsUseTheRecoveredAlphaPrices(
        int buttonId,
        int expectedDrawCount,
        int expectedCost)
    {
        var button = NormalGachaAlphaPolicy.GetButton(buttonId);

        Assert.Equal(expectedDrawCount, button.DrawCount);
        Assert.Equal(expectedCost, button.FreePreciousCoinCost);
    }

    [Fact]
    public void AssetMutationsDebitFreePreciousCoinAndAggregateCommonMaterial()
    {
        var button = NormalGachaAlphaPolicy.GetButton(NormalGachaAlphaPolicy.TenDrawButtonId);
        var acquisitions = new[]
        {
            Acquisition(0, 301, NormalGachaAlphaAcquisitionKind.Unit, 2102, 301, null),
            Acquisition(1, 301, NormalGachaAlphaAcquisitionKind.DuplicateSegment, 2201, UnitRankUpCatalog.CommonMaterialItemId,
                NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy),
            Acquisition(2, 301, NormalGachaAlphaAcquisitionKind.DuplicateSegment, 2201, UnitRankUpCatalog.CommonMaterialItemId,
                NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy),
            Acquisition(3, 401, NormalGachaAlphaAcquisitionKind.DuplicateSegment, 2201, UnitRankUpCatalog.CommonMaterialItemId,
                NormalGachaAlphaPolicy.DuplicateSegmentConversionPolicy)
        };

        var mutations = NormalGachaAlphaPolicy.BuildAssetMutations(button, acquisitions);

        Assert.Equal(
            new[]
            {
                new PlayerAssetMutation(1002, 0, -3000),
                new PlayerAssetMutation(2201, UnitRankUpCatalog.CommonMaterialItemId, 3)
            },
            mutations);
    }

    [Theory]
    [InlineData(301, 1)]
    [InlineData(702, 5)]
    [InlineData(801, 40)]
    public void DuplicateUnitGrantsCommonMaterialByInitialRank(int unitId, int expectedAmount)
    {
        var catalog = AlphaPlayableUnitCatalog.Load(Path.Combine(
            AppContext.BaseDirectory, "Content", AlphaPlayableUnitCatalog.FileName));
        Assert.True(catalog.TryGetUnit(unitId, out var unit));

        var prize = UnitPrize(unitId);
        var acquisition = NormalGachaAlphaPolicy.DuplicateSegment(0, prize, unit!);

        Assert.Equal(UnitRankUpCatalog.CommonMaterialItemId, acquisition.AwardAnyId);
        Assert.Equal(expectedAmount, acquisition.AwardAmount);
        Assert.Equal(
            new PlayerAssetMutation(2201, UnitRankUpCatalog.CommonMaterialItemId, expectedAmount),
            NormalGachaAlphaPolicy.BuildAssetMutations(
                NormalGachaAlphaPolicy.GetButton(NormalGachaAlphaPolicy.SingleDrawButtonId),
                [acquisition])[1]);
    }

    [Fact]
    public void ValidationAllowsTenDrawDuplicatesButRejectsTheWrongButtonCardinality()
    {
        var timestamp = new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero);
        var valid = Command(
            NormalGachaAlphaPolicy.TenDrawButtonId,
            Enumerable.Repeat(301, 10).ToArray(),
            timestamp);

        NormalGachaAlphaPolicy.ValidateCommand(valid);

        var invalid = valid with
        {
            ButtonId = NormalGachaAlphaPolicy.SingleDrawButtonId
        };
        Assert.Throws<ArgumentException>(() => NormalGachaAlphaPolicy.ValidateCommand(invalid));
    }

    [Fact]
    public void OperationIdIsOptionalButMustBeAValidBoundedValueWhenPresent()
    {
        var command = Command(
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            [301],
            new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero));

        NormalGachaAlphaPolicy.ValidateCommand(command);
        NormalGachaAlphaPolicy.ValidateCommand(command with { OperationId = "normal-gacha-001" });
        Assert.Throws<ArgumentException>(() =>
            NormalGachaAlphaPolicy.ValidateCommand(command with { OperationId = " " }));
        Assert.Throws<ArgumentException>(() =>
            NormalGachaAlphaPolicy.ValidateCommand(command with { OperationId = new string('a', 129) }));
    }

    [Fact]
    public void PoolRevisionMustBePresentPortableAndBounded()
    {
        var command = Command(
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            [301],
            new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero));

        NormalGachaAlphaPolicy.ValidateCommand(command);
        Assert.Throws<ArgumentException>(() =>
            NormalGachaAlphaPolicy.ValidateCommand(command with { PoolRevision = " " }));
        Assert.Throws<ArgumentException>(() =>
            NormalGachaAlphaPolicy.ValidateCommand(command with { PoolRevision = "\u666e\u901a\u6c60" }));
        Assert.Throws<ArgumentException>(() =>
            NormalGachaAlphaPolicy.ValidateCommand(command with { PoolRevision = new string('a', 121) }));
    }

    [Fact]
    public void InsufficientBalanceFailureSnapshotUsesTheProtocolError()
    {
        Assert.Equal(
            "{\"code\":\"normal_gacha_insufficient_free_coin\",\"mes\":\"宝珠不足，无法进行抽卡。\"}",
            NormalGachaAlphaPolicy.BuildInsufficientBalanceFailureResponse());
    }

    [Fact]
    public async Task DisabledStoreReturnsAnExplicitUnavailableSettlement()
    {
        var store = new DisabledNormalGachaAlphaStore();
        var result = await store.SettleAsync(
            Command(
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [301],
                new DateTimeOffset(2026, 8, 27, 0, 0, 0, TimeSpan.Zero)),
            CancellationToken.None);

        Assert.Equal("Unavailable", store.ProviderName);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Unavailable, result.Status);
        Assert.Null(result.Settlement);
        Assert.Null(result.ResponseJson);
    }

    private static NormalGachaAlphaSettleCommand Command(
        int buttonId,
        IReadOnlyList<int> unitIds,
        DateTimeOffset requestedAtUtc) =>
        new(
            UserId: 1,
            ButtonId: buttonId,
            DrawPrizes: unitIds.Select(UnitPrize).ToArray(),
            RequestFingerprint: "normal-alpha-request-1",
            RequestedAtUtc: requestedAtUtc,
            ResponseFactory: _ => "{}");

    private static NormalGachaAlphaPrizeRoll UnitPrize(int unitId) =>
        new(
            SourcePrizeId: 80_000_000L + unitId,
            PrizeKind: NormalGachaAlphaPrizeKind.Unit,
            Rarity: 3,
            UnitId: unitId,
            CharacterVariationId: unitId,
            EquipmentId: 0,
            AwardAnyType: 2102,
            AwardAnyId: unitId,
            AwardAmount: 1);

    private static NormalGachaAlphaPrizeAcquisition Acquisition(
        int drawIndex,
        int unitId,
        NormalGachaAlphaAcquisitionKind kind,
        int awardAnyType,
        long awardAnyId,
        string? conversionPolicy) =>
        new(
            DrawIndex: drawIndex,
            SourcePrizeId: 80_000_000L + drawIndex,
            Rarity: 3,
            UnitId: unitId,
            CharacterVariationId: unitId,
            EquipmentAuthId: null,
            EquipmentId: null,
            Kind: kind,
            AwardAnyType: awardAnyType,
            AwardAnyId: awardAnyId,
            AwardAmount: 1,
            DuplicateConversionPolicy: conversionPolicy);
}
