using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal enum UnitExpItemUseStatus
{
    Completed,
    Replayed,
    Conflict,
    Unauthorized,
    UnitNotOwned,
    InsufficientItem,
    LevelCapReached,
    UnitStateConflict,
    Unsupported
}

internal sealed record UnitExpItemUseLine(int ItemId, int ItemCount);

internal sealed record UnitExpItemUseCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int UnitId,
    IReadOnlyList<UnitExpItemUseLine> Items,
    int PlayerRankLimit,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation = false);

internal sealed record UnitExpItemUseResult(
    UnitExpItemUseStatus Status,
    string? StoredResponseJson,
    PlayerUnitRecord? BeforeUnit,
    PlayerUnitRecord? AfterUnit,
    PlayerAssetBalances? AfterAssets);

internal interface IUnitExpItemUseStore
{
    Task<UnitExpItemUseResult> UseExpItemsAsync(
        UnitExpItemUseCommand command,
        Func<PlayerUnitRecord, PlayerAssetBalances, string> responseFactory,
        CancellationToken cancellationToken);
}

internal sealed record StoredUnitExpItemUseOperation(
    string RequestFingerprint,
    string ResponseJson,
    bool IsLegacyOperation,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? ReplayUntilUtc);

/// <summary>
/// Versioned local compatibility rule for the four EXP books exposed by the
/// 7.4.0 client. Item values and the level curve are evidence-backed; batching,
/// rank capping and overflow truncation are explicit local server semantics.
/// </summary>
internal static class UnitExpItemProgressionPolicy
{
    public const string Revision = "unit-exp-items-growth-41802/v1";

    public const string Operation = "unit_exp_item_use";

    public const int ItemAssortmentType = FirstNormalStageSettlementPolicy.ItemAssortmentType;

    public const int MaxItemKinds = 4;

    public const int MaxItemCountPerKind = 1_000_000;

    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public static IReadOnlyDictionary<int, int> ExperienceByItemId { get; } =
        new Dictionary<int, int>
        {
            [3000001] = 40,
            [3000002] = 150,
            [3000003] = 500,
            [3000004] = 10_000
        };

    public static void Validate(UnitExpItemUseCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            command.UnitId <= 0 ||
            command.PlayerRankLimit is < 1 or > BattleGrowthCatalog.ExpectedPlayerRankCount ||
            !PlayerOperationIdPolicy.IsValid(command.OperationId) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default ||
            command.Items is not { Count: > 0 and <= MaxItemKinds } ||
            command.Items.Any(line =>
                line.ItemCount is < 1 or > MaxItemCountPerKind ||
                !ExperienceByItemId.ContainsKey(line.ItemId)) ||
            command.Items.GroupBy(line => line.ItemId).Any(group => group.Count() != 1))
        {
            throw new ArgumentException("Invalid unit EXP-item command.", nameof(command));
        }
    }

    public static bool TryApply(
        UnitExpItemUseCommand command,
        PlayerUnitRecord unit,
        BattleGrowthCatalog catalog,
        out PlayerUnitRecord afterUnit,
        out int creditedExperience)
    {
        Validate(command);
        ArgumentNullException.ThrowIfNull(unit);
        ArgumentNullException.ThrowIfNull(catalog);

        if (unit.UnitId != command.UnitId ||
            unit.Level is < 1 or > BattleGrowthCatalog.ExpectedUnitLevelCount ||
            unit.Exp < 0 ||
            !catalog.TryGetUnitLevel(unit.Level, out var currentLevel) ||
            currentLevel is null ||
            unit.Exp < currentLevel.CumulativeExp)
        {
            throw new InvalidOperationException(
                "The persisted unit state is outside the approved growth curve.");
        }

        var effectiveLevelCap = Math.Min(
            BattleGrowthCatalog.ExpectedUnitLevelCount,
            Math.Max(unit.Level, command.PlayerRankLimit));
        var expCap = effectiveLevelCap == BattleGrowthCatalog.ExpectedUnitLevelCount
            ? catalog.UnitLevels[^1].CumulativeExp
            : catalog.UnitLevels[effectiveLevelCap].CumulativeExp - 1;
        if (unit.Exp >= expCap)
        {
            afterUnit = unit;
            creditedExperience = 0;
            return false;
        }

        var requestedExperience = command.Items.Aggregate(
            0L,
            (total, line) => checked(
                total + checked((long)ExperienceByItemId[line.ItemId] * line.ItemCount)));
        var afterExp = Math.Min(expCap, checked((long)unit.Exp + requestedExperience));
        var resolvedLevel = catalog.UnitLevels.Last(
            level => level.CumulativeExp <= afterExp).Level;
        afterUnit = unit with
        {
            Level = Math.Max(unit.Level, Math.Min(effectiveLevelCap, resolvedLevel)),
            Exp = checked((int)afterExp)
        };
        creditedExperience = checked(afterUnit.Exp - unit.Exp);
        return creditedExperience > 0;
    }

    public static string BuildLegacyOperationId() =>
        $"legacy-unit-exp-items:{Guid.NewGuid():N}";

    public static string BuildAssetSourceKey(string operationId, int itemId) =>
        $"unit_exp_items:v1:{operationId}:{itemId}";
}

/// <summary>
/// Historical constants retained for old evidence and migration tests. New
/// transactions use <see cref="UnitExpItemProgressionPolicy"/>.
/// </summary>
internal static class PreviewBoundMinagiExpItemUsePolicy
{
    public const int UnitId = CompatibilityPlayerDefaults.FavoriteUnitId;

    public const int ItemId = 3000001;

    public const int ItemCount = 1;

    public const int BeforeLevel = CompatibilityPlayerDefaults.StarterLevel;

    public const int BeforeExp = CompatibilityPlayerDefaults.StarterExp;

    public const int AfterLevel = 2;

    public const int AfterExp = 40;

    public const int ItemAssortmentType = UnitExpItemProgressionPolicy.ItemAssortmentType;

    public const string Operation = "unit_use_exp_items_preview_v1";

    public static string BuildAssetSourceKey(string requestFingerprint) =>
        $"unit_exp_item_preview:v1:{requestFingerprint}";
}
