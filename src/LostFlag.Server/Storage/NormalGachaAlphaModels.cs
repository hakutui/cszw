using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

public interface INormalGachaAlphaStore
{
    string ProviderName { get; }

    Task<NormalGachaAlphaSettlementResult?> ReplayAsync(
        NormalGachaReplayRequest request, CancellationToken cancellationToken) =>
        Task.FromResult<NormalGachaAlphaSettlementResult?>(null);

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<NormalGachaAlphaSettlementResult> SettleAsync(
        NormalGachaAlphaSettleCommand command,
        CancellationToken cancellationToken);
}

public sealed record NormalGachaReplayRequest(long UserId, int ButtonId, string? OperationId,
    DateTimeOffset RequestedAtUtc, string? PoolRevision = null);

public enum NormalGachaAlphaSettlementStatus
{
    Completed,
    Replayed,
    Conflict,
    InsufficientBalance,
    Unavailable
}

public enum NormalGachaAlphaAcquisitionKind
{
    Unit,
    DuplicateSegment,
    Equipment
}

public enum NormalGachaAlphaPrizeKind
{
    Unit,
    Equipment
}

public sealed record NormalGachaAlphaPrizeRoll(
    long SourcePrizeId,
    NormalGachaAlphaPrizeKind PrizeKind,
    int Rarity,
    int UnitId,
    int CharacterVariationId,
    int EquipmentId,
    int AwardAnyType,
    long AwardAnyId,
    int AwardAmount);

public sealed record NormalGachaAlphaButtonDefinition(
    int ButtonId,
    int DrawCount,
    int FreePreciousCoinCost,
    int UniversalTicketCost = 0)
{
    public bool UsesUniversalTicket => UniversalTicketCost > 0;
    public bool CanAfford(PlayerAssetBalances assets) => UsesUniversalTicket
        ? assets.Items.Where(item => item.ItemId == NormalGachaAlphaPolicy.UniversalTicketItemId).Sum(item => item.Amount) >= UniversalTicketCost
        : assets.FreeCoin >= FreePreciousCoinCost;
}

public sealed record NormalGachaAlphaSettleCommand(
    long UserId,
    int ButtonId,
    IReadOnlyList<NormalGachaAlphaPrizeRoll>? DrawPrizes,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    Func<NormalGachaAlphaSettlement, string> ResponseFactory,
    string? OperationId = null,
    string PoolRevision = NormalGachaAlphaPolicy.PoolRevision,
    Func<IReadOnlyList<NormalGachaAlphaPrizeRoll>>? DrawPrizesFactory = null,
    int PoolId = NormalGachaAlphaPolicy.PoolId,
    bool EnablePickupPity = false,
    Func<NormalGachaAlphaPrizeKind, NormalGachaAlphaPrizeRoll>? PickupDrawFactory = null);

public sealed record NormalGachaAlphaSettlement(
    long UserId,
    int PoolId,
    string PoolRevision,
    int ButtonId,
    int FreePreciousCoinCost,
    DateTimeOffset RequestedAtUtc,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    IReadOnlyList<NormalGachaAlphaPrizeAcquisition> PrizeAcquisitions,
    GachaPitySnapshot? Pity = null,
    TubeJadeAward? TubeJade = null);

public sealed record NormalGachaAlphaPrizeAcquisition(
    int DrawIndex,
    long SourcePrizeId,
    int Rarity,
    int? UnitId,
    int? CharacterVariationId,
    int? EquipmentAuthId,
    int? EquipmentId,
    NormalGachaAlphaAcquisitionKind Kind,
    int AwardAnyType,
    long AwardAnyId,
    int AwardAmount,
    string? DuplicateConversionPolicy)
{
    public bool PostedToPresentbox { get; init; }
    public bool IsFirstAcquisition { get; init; } =
        Kind != NormalGachaAlphaAcquisitionKind.DuplicateSegment;
}

public sealed record NormalGachaAlphaSettlementResult(
    NormalGachaAlphaSettlementStatus Status,
    NormalGachaAlphaSettlement? Settlement,
    string? ResponseJson);

public static class NormalGachaAlphaPolicy
{
    public const int PoolId = 10001;
    public const string PoolRevision = "lostflag-normal-gacha-master-57201/v1";
    public const int SingleDrawButtonId = 1000101;
    public const int TenDrawButtonId = 1000102;
    public const int FreePreciousCoinAssortmentType = 1002;
    public const long FreePreciousCoinAssetId = 0;
    public const int SegmentItemAnyType = 2201;
    public const long UniversalTicketItemId = 5000001;
    public const string DuplicateSegmentConversionPolicy = "local_alpha_v1_non_official";
    public const string InsufficientBalanceErrorCode = "normal_gacha_insufficient_free_coin";
    public const string InsufficientBalanceErrorMessage = "宝珠不足，无法进行抽卡。";

    public static TimeSpan ReplayWindow { get; } = TimeSpan.FromSeconds(15);

    public static NormalGachaAlphaButtonDefinition GetButton(int buttonId)
    {
        var poolId = buttonId / 100;
        var slot = buttonId % 100;
        if (poolId != PoolId && poolId != 90010 && !LaunchGachaCatalog.PoolIds.Contains(poolId))
            throw new ArgumentOutOfRangeException(nameof(buttonId), "Unsupported launch gacha button.");
        if (slot is 1 or 2) return new(buttonId, slot == 1 ? 1 : 10, slot == 1 ? 300 : 3000);
        var (single, ten) = GetUniversalTicketButtonIds(poolId);
        if (buttonId == single) return new(buttonId, 1, 0, 1);
        if (buttonId == ten) return new(buttonId, 10, 0, 10);
        throw new ArgumentOutOfRangeException(nameof(buttonId), "Unsupported launch gacha button.");
    }

    // Preserve native ticket button identities, including the normal pool's
    // separate ten-draw-ticket button (+4), which is deliberately not reused.
    public static (int Single, int Ten) GetUniversalTicketButtonIds(int poolId) => poolId switch
    {
        PoolId => (1000103, 1000105),
        30002 or 30003 => (poolId * 100 + 4, poolId * 100 + 5),
        _ => (poolId * 100 + 3, poolId * 100 + 4)
    };

    public static void ValidateCommand(NormalGachaAlphaSettleCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var button = GetButton(command.ButtonId);
        var hasDeferredDraw = command.DrawPrizesFactory is not null;
        if (command.UserId <= 0 || command.PoolId != command.ButtonId / 100 ||
            (command.EnablePickupPity && command.PickupDrawFactory is null) ||
            string.IsNullOrWhiteSpace(command.PoolRevision) ||
            command.PoolRevision.Length > 120 ||
            command.PoolRevision.Any(character => character > 0x7f) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            (hasDeferredDraw
                ? command.DrawPrizes is not null
                : !IsValidDrawPrizes(command.DrawPrizes, button)) ||
            command.RequestedAtUtc == default ||
            command.RequestedAtUtc.Offset != TimeSpan.Zero ||
            command.ResponseFactory is null ||
            (command.OperationId is not null &&
             (string.IsNullOrWhiteSpace(command.OperationId) ||
              command.OperationId.Length > 128)))
        {
            throw new ArgumentException("Invalid Normal Alpha gacha settlement command.", nameof(command));
        }
    }

    /// <summary>
    /// Resolves a draw after durable replay checks. The deferred factory is
    /// intentionally not invoked by <see cref="ValidateCommand"/>.
    /// </summary>
    public static IReadOnlyList<NormalGachaAlphaPrizeRoll> ResolveDrawPrizes(
        NormalGachaAlphaSettleCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var button = GetButton(command.ButtonId);
        if (command.DrawPrizesFactory is not null)
        {
            var deferred = command.DrawPrizesFactory();
            if (!IsValidDrawPrizes(deferred, button))
            {
                throw new ArgumentException(
                    "The deferred Normal Alpha gacha draw is invalid.",
                    nameof(command));
            }

            return deferred;
        }

        if (!IsValidDrawPrizes(command.DrawPrizes, button))
        {
            throw new ArgumentException(
                "The Normal Alpha gacha draw is invalid.",
                nameof(command));
        }

        return command.DrawPrizes!;
    }

    public static string BuildInsufficientBalanceFailureResponse() =>
        $$"""{"code":"{{InsufficientBalanceErrorCode}}","mes":"{{InsufficientBalanceErrorMessage}}"}""";

    public static IReadOnlyList<PlayerAssetMutation> BuildAssetMutations(
        NormalGachaAlphaButtonDefinition button,
        IReadOnlyList<NormalGachaAlphaPrizeAcquisition> acquisitions)
    {
        ArgumentNullException.ThrowIfNull(button);
        ArgumentNullException.ThrowIfNull(acquisitions);

        var mutations = new List<PlayerAssetMutation>
        {
            new(
                button.UsesUniversalTicket ? SegmentItemAnyType : FreePreciousCoinAssortmentType,
                button.UsesUniversalTicket ? UniversalTicketItemId : FreePreciousCoinAssetId,
                -(button.UsesUniversalTicket ? button.UniversalTicketCost : button.FreePreciousCoinCost))
        };
        mutations.AddRange(
            acquisitions
                .Where(acquisition =>
                    acquisition.Kind == NormalGachaAlphaAcquisitionKind.DuplicateSegment)
                .GroupBy(acquisition => acquisition.AwardAnyId)
                .OrderBy(group => group.Key)
                .Select(group => new PlayerAssetMutation(
                    SegmentItemAnyType,
                    group.Key,
                    checked(group.Sum(acquisition => acquisition.AwardAmount)))));
        return mutations;
    }

    public static string BuildAssetOperationKey(Guid orderId)
    {
        if (orderId == Guid.Empty)
        {
            throw new ArgumentException("A non-empty Normal Alpha order ID is required.", nameof(orderId));
        }

        return $"normal_gacha_master_57201:v1:{orderId:N}";
    }

    internal static NormalGachaAlphaPrizeAcquisition NewUnit(
        int drawIndex,
        NormalGachaAlphaPrizeRoll prize,
        AlphaPlayableUnit unit) =>
        new(
            drawIndex,
            prize.SourcePrizeId,
            prize.Rarity,
            unit.UnitId,
            unit.CharacterVariationId,
            null,
            null,
            NormalGachaAlphaAcquisitionKind.Unit,
            AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType,
            unit.HistoricalGachaPrizeAnyId,
            1,
            null);

    internal static NormalGachaAlphaPrizeAcquisition DuplicateSegment(
        int drawIndex,
        NormalGachaAlphaPrizeRoll prize,
        AlphaPlayableUnit unit) =>
        new(
            drawIndex,
            prize.SourcePrizeId,
            prize.Rarity,
            unit.UnitId,
            unit.CharacterVariationId,
            null,
            null,
            NormalGachaAlphaAcquisitionKind.DuplicateSegment,
            SegmentItemAnyType,
            UnitRankUpCatalog.CommonMaterialItemId,
            unit.BasicRank switch
            {
                1 => 1,
                2 => 5,
                3 => 40,
                _ => throw new InvalidOperationException("Unsupported gacha unit initial rank.")
            },
            DuplicateSegmentConversionPolicy);

    internal static NormalGachaAlphaPrizeAcquisition Equipment(
        int drawIndex,
        NormalGachaAlphaPrizeRoll prize,
        PlayerEquipmentRecord equipment) =>
        new(
            drawIndex,
            prize.SourcePrizeId,
            prize.Rarity,
            null,
            null,
            equipment.AuthId,
            equipment.EquipmentId,
            NormalGachaAlphaAcquisitionKind.Equipment,
            2501,
            equipment.EquipmentId,
            1,
            null);

    private static bool IsValidPrize(NormalGachaAlphaPrizeRoll? prize)
    {
        if (prize is null || prize.SourcePrizeId <= 0 ||
            prize.Rarity is < 1 or > 3 || prize.AwardAmount != 1)
        {
            return false;
        }

        return prize.PrizeKind switch
        {
            NormalGachaAlphaPrizeKind.Unit =>
                prize.UnitId > 0 && prize.CharacterVariationId > 0 &&
                prize.EquipmentId == 0 &&
                prize.AwardAnyType == AlphaPlayableUnitCatalog.HistoricalGachaPrizeAnyType &&
                prize.AwardAnyId == prize.CharacterVariationId,
            NormalGachaAlphaPrizeKind.Equipment =>
                prize.UnitId == 0 && prize.CharacterVariationId == 0 &&
                prize.EquipmentId > 0 && prize.AwardAnyType == 2501 &&
                prize.AwardAnyId == prize.EquipmentId,
            _ => false
        };
    }

    private static bool IsValidDrawPrizes(
        IReadOnlyList<NormalGachaAlphaPrizeRoll>? drawPrizes,
        NormalGachaAlphaButtonDefinition button) =>
        drawPrizes is not null &&
        drawPrizes.Count == button.DrawCount &&
        drawPrizes.All(prize => IsValidPrize(prize));
}
