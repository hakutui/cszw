using LostFlag.Server.Application;
using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

internal sealed record OrdinaryBattleSkipCommand(
    long UserId,
    string SessionId,
    int StageId,
    int DeckId,
    int SkipCount,
    IReadOnlyList<BattleDeckPositionSnapshot> Deck,
    string RequestFingerprint,
    string? OperationId,
    DateTimeOffset RequestedAtUtc,
    Guid? ContentReleaseRevisionId,
    string GrowthRevision,
    PlayerRecord PlayerSnapshot,
    Func<OrdinaryBattleDropSnapshot> DropSnapshotFactory,
    Func<OrdinaryBattleSkipSettlement, string> ResponseFactory)
{
    public EventBattleSkipSnapshot? EventSnapshot { get; init; }
    public DateTimeOffset? MainlineCompatibilityTime { get; init; }
    public Func<IReadOnlyList<BattleDeckPositionSnapshot>, OrdinaryBattleDropSnapshot>? FrozenDeckDropSnapshotFactory { get; init; }
}

internal sealed record EventBattleSkipSnapshot(
    int EventGroupId,
    int StaminaCost,
    int EventPointDelta,
    BattleStageRewardSnapshot RewardSnapshot,
    EventBattleCombatSnapshot CombatSnapshot)
{
    public int BaseEventPoint { get; init; }
    public int BonusEventPoint { get; init; }
}

internal sealed record OrdinaryBattleSkipRunSettlement(
    BattleTicketSnapshot Ticket,
    BattleGrowthSettlement Growth,
    IReadOnlyList<PlayerAssetLedgerEntry> GrantedAssets)
{
    public BattleEventPointSettlement? EventPointSettlement { get; init; }
}

internal sealed record OrdinaryBattleSkipSettlement(
    Guid OperationId,
    int StageId,
    int DeckId,
    int SkipCount,
    BattleStageProgressState BeforeProgress,
    BattleStageProgressState AfterProgress,
    BattleStaminaState BeforeStamina,
    BattleStaminaState AfterStamina,
    PlayerAssetBalances BeforeAssets,
    PlayerAssetBalances AfterAssets,
    PlayerRecord BeforePlayer,
    PlayerRecord AfterPlayer,
    IReadOnlyList<PlayerUnitSkillRecord> UnitSkills,
    IReadOnlyList<OrdinaryBattleSkipRunSettlement> Runs)
{
    public BattleEventPointSettlement? EventPointSettlement { get; init; }
}

internal enum OrdinaryBattleSkipStatus
{
    Completed,
    Replayed,
    Conflict,
    Unauthorized,
    StageUnavailable,
    StageNotCleared,
    DeckUnavailable,
    BattleAlreadyActive,
    InsufficientStamina,
    InsufficientSkipTickets,
    UnitStateUnavailable,
    EquipmentUnavailable,
    EquipmentInWarehouse,
    ReplayExpired
}

internal sealed record OrdinaryBattleSkipResult(
    OrdinaryBattleSkipStatus Status,
    string? ResponseJson,
    PlayerRecord? Player);

internal interface IOrdinaryBattleSkipStore
{
    Task ExpireActiveBattleTicketsAsync(
        long userId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<OrdinaryBattleSkipResult> SkipAsync(
        OrdinaryBattleSkipCommand command,
        CancellationToken cancellationToken);
}

internal static class OrdinaryBattleSkipPolicy
{
    public const string Route = "quest/battle_skip";
    public const string RuleRevision =
        OrdinaryBattleSkipGameSettingsProjectionPolicy.LocalRuleRevision;
    public const int SkipTicketAssortmentType =
        FirstNormalStageSettlementPolicy.ItemAssortmentType;
    public const int SkipTicketItemId =
        OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId;
    public const int MaximumSkipCount =
        OrdinaryBattleSkipGameSettingsProjectionPolicy.LimitSkipNum;

    public static void Validate(OrdinaryBattleSkipCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            command.StageId <= 0 ||
            command.DeckId <= 0 ||
            command.SkipCount is < 1 or > MaximumSkipCount ||
            command.Deck is not { Count: > 0 and <= 9 } ||
            !BattleUnitStateSnapshotPolicy.IsComplete(command.Deck) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.OperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.OperationId) ||
            command.RequestedAtUtc == default ||
            string.IsNullOrWhiteSpace(command.GrowthRevision) ||
            command.GrowthRevision.Length > 160 ||
            command.PlayerSnapshot.UserId != command.UserId ||
            command.DropSnapshotFactory is null ||
            command.ResponseFactory is null)
        {
            throw new ArgumentException("Invalid ordinary battle skip command.", nameof(command));
        }

        if (command.EventSnapshot is { } eventSnapshot &&
            (eventSnapshot.EventGroupId <= 0 ||
             eventSnapshot.StaminaCost < 0 ||
             eventSnapshot.EventPointDelta <= 0 ||
             eventSnapshot.RewardSnapshot is null ||
             !EventBattleCombatSnapshotPolicy.IsComplete(eventSnapshot.CombatSnapshot, command.StageId)))
        {
            throw new ArgumentException("Invalid event battle skip snapshot.", nameof(command));
        }
    }

    public static long GetSkipTicketBalance(PlayerAssetBalances assets) =>
        assets.Items
            .Where(item => item.ItemId == SkipTicketItemId)
            .Sum(item => item.Amount);

    public static PlayerAssetLedgerEntry BuildSkipTicketDebit(
        Guid operationId,
        long userId,
        int stageId,
        int skipCount,
        DateTimeOffset createdAtUtc) =>
        new(
            null,
            userId,
            $"battle_skip:{operationId:N}:ticket",
            "battle_skip_ticket",
            stageId,
            SkipTicketAssortmentType,
            SkipTicketItemId,
            -skipCount,
            createdAtUtc);
}
