namespace LostFlag.Server.Storage;

/// <summary>One line of a recovery plan: spend <paramref name="ItemCount"/> of
/// <paramref name="ItemId"/>.</summary>
internal sealed record StaminaRecoveryItemUse(int ItemId, int ItemCount);

internal sealed record StaminaRecoveryCommand(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    int ItemId,
    int ItemCount,
    string OperationId,
    string RequestFingerprint,
    DateTimeOffset RequestedAtUtc,
    bool IsLegacyOperation = false,
    IReadOnlyList<StaminaRecoveryItemUse>? Items = null,
    int PreciousCoinCount = 0,
    string Route = StaminaRecoveryPolicy.ItemRoute)
{
    /// <summary>
    /// The plan this command spends. The single-item route leaves
    /// <see cref="Items"/> null and is projected from ItemId/ItemCount, so the
    /// store only ever walks one collection.
    /// </summary>
    public IReadOnlyList<StaminaRecoveryItemUse> ItemPlan =>
        Items ?? (ItemId > 0 ? [new StaminaRecoveryItemUse(ItemId, ItemCount)] : []);
}

internal enum StaminaRecoveryStatus
{
    Completed,
    Replayed,
    Conflict,
    OperationInProgress,
    Unauthorized,
    InsufficientItem,
    InsufficientPreciousCoin,
    StaminaFull,
    Unsupported,
    Failed
}

internal sealed record StaminaRecoveryResult(
    StaminaRecoveryStatus Status,
    string? ResponseJson,
    BattleStaminaState? BeforeStamina,
    BattleStaminaState? AfterStamina,
    PlayerAssetBalances? BeforeAssets,
    PlayerAssetBalances? AfterAssets,
    string? ErrorCode);

internal interface IPlayerStaminaRecoveryStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<StaminaRecoveryResult> RecoverAsync(
        StaminaRecoveryCommand command,
        Func<
            BattleStaminaState,
            BattleStaminaState,
            PlayerAssetBalances,
            PlayerAssetBalances,
            string> responseFactory,
        CancellationToken cancellationToken);

    /// <summary>
    /// Completed precious-coin recoveries for <paramref name="businessDate"/>.
    /// Journal counter; the native preload/home cost field is the price per charge.
    /// </summary>
    Task<int> CountPreciousCoinRecoveriesAsync(
        long userId,
        DateOnly businessDate,
        CancellationToken cancellationToken);
}

internal sealed record StoredStaminaRecoveryOperation(
    string RequestFingerprint,
    string State,
    int ItemId,
    int ItemCount,
    BattleStaminaState? BeforeStamina,
    BattleStaminaState? AfterStamina,
    PlayerAssetBalances? BeforeAssets,
    PlayerAssetBalances? AfterAssets,
    string? ResponseJson,
    string? ErrorCode,
    bool IsLegacyOperation = false,
    DateTimeOffset? ReplayUntilUtc = null,
    string? PolicyRevision = null,
    int? RecoveryAmount = null,
    int? RestoredStamina = null);

internal static class StaminaRecoveryPolicy
{
    public const string OperationRoute = "user/stamina_recover_item";

    public const string Operation = "stamina_recovery_item";

    public const string ItemRoute = "item";

    public const string MixedRoute = "mixed";

    public const string PreciousCoinRoute = "precious_coin";

    public const int ItemAssortmentType = FirstNormalStageSettlementPolicy.ItemAssortmentType;

    public const int PreciousCoinAssortmentType =
        FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType;

    /// <summary>
    /// Shared overfill ceiling for item, precious coin and mixed recovery.
    /// Natural regeneration still stops at the player's rank maximum.
    /// </summary>
    public const int ManualRecoveryStaminaLimit = 9999;

    public const int MaxItemCount = 1000;

    /// <summary>
    /// Entries one itemInfo list may carry. This allows the supported recovery
    /// items in a single plan and still bounds the ledger rows and
    /// the nominal total a single request can produce.
    /// </summary>
    public const int MaxPlanItemCount = 16;

    /// <summary>
    /// Precious coins spent per charge, and the stamina one charge restores.
    /// Source: the official wiki's stamina page — 「宝珠を100個使用することで活力を
    /// 100回復することができます」 (appmedia /utaware-lostflag/4677181).
    /// </summary>
    public const int PreciousCoinPrice = 100;

    public const int PreciousCoinRecoveryAmount = 100;

    /// <summary>
    /// Charges a single request may buy. The client's precious-coin window has no
    /// quantity control and always sends one; the mixed route carries a count, so
    /// this bounds it the same way <see cref="MaxItemCount"/> bounds items.
    /// </summary>
    public const int MaxPreciousCoinCount = 100;

    public const string PolicyRevision = "lostflag-stamina-recovery-master/v4";

    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public const string ItemNotOwnedErrorCode = "stamina_recovery_item_not_owned";

    public const string PreciousCoinShortageErrorCode = "not_enough_precious_coin";

    public const string StaminaFullErrorCode = "stamina_full";

    public const string UnsupportedErrorCode = "unsupported_stamina_recovery_item";

    /// <summary>
    /// The mixed route was called with neither items nor precious coins. It is a
    /// no-op rather than a malformed body, and it is reported separately so the
    /// player sees what to do instead of a generic shape error.
    /// </summary>
    public const string NothingSelectedErrorCode = "stamina_recovery_nothing_selected";

    private static readonly Lazy<Dictionary<int, int>> Recovery = new(() =>
    {
        var rows = CatalogInput.Read<Dictionary<int, int>>("stamina-recovery");
        if (rows.Any(row => row.Key <= 0 || row.Value <= 0))
            throw new InvalidDataException("Invalid stamina recovery table.");
        return rows;
    });
    public static IReadOnlyDictionary<int, int> RecoveryAmounts => Recovery.Value;

    public static bool TryGetRecoveryAmount(int itemId, out int amount) =>
        RecoveryAmounts.TryGetValue(itemId, out amount);

    public static string BuildLegacyOperationId(string requestFingerprint) =>
        $"legacy-stamina-recovery:{Guid.NewGuid():N}";

    public static string BuildAssetSourceKey(string operationId) =>
        $"stamina_recovery_item:{operationId}";

    /// <summary>
    /// Per-line ledger key. player_asset_ledger is UNIQUE (user_id, source_key), so a
    /// plan that spends more than one thing needs a distinct key per row. The
    /// single-item route keeps the original unsuffixed key so its rows stay
    /// comparable with everything written before the other two routes existed.
    /// </summary>
    public static string BuildAssetSourceKey(string operationId, string line) =>
        $"stamina_recovery_item:{operationId}:{line}";

    /// <summary>
    /// Collapses repeated item ids. The client builds itemInfo from a picker, so the
    /// same id can legitimately arrive twice; each item must still be validated,
    /// spent, and journalled exactly once.
    /// </summary>
    public static IReadOnlyList<StaminaRecoveryItemUse> AggregatePlan(
        IReadOnlyList<StaminaRecoveryItemUse> plan)
    {
        if (plan.Count <= 1)
        {
            return plan;
        }

        var totals = new Dictionary<int, int>();
        var order = new List<int>();
        foreach (var use in plan)
        {
            if (totals.TryGetValue(use.ItemId, out var running))
            {
                totals[use.ItemId] = checked(running + use.ItemCount);
            }
            else
            {
                totals[use.ItemId] = use.ItemCount;
                order.Add(use.ItemId);
            }
        }

        return [.. order.Select(itemId => new StaminaRecoveryItemUse(itemId, totals[itemId]))];
    }

    /// <summary>
    /// Total stamina a plan would restore if nothing capped it. Every item must
    /// already have passed <see cref="TryGetRecoveryAmount"/>; an unsupported id is
    /// a business outcome the caller reports, not something to price here.
    /// </summary>
    public static long CalculateRecoveryAmount(StaminaRecoveryCommand command)
    {
        var total = (long)command.PreciousCoinCount * PreciousCoinRecoveryAmount;
        foreach (var use in command.ItemPlan)
        {
            total = checked(total + (long)RecoveryAmounts[use.ItemId] * use.ItemCount);
        }

        return total;
    }

    public static void Validate(StaminaRecoveryCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        var plan = command.ItemPlan;
        var planIsValid =
            (plan.Count > 0 || command.PreciousCoinCount > 0) &&
            plan.Count <= MaxPlanItemCount;
        foreach (var use in plan)
        {
            if (use.ItemId <= 0 || use.ItemCount is < 1 or > MaxItemCount)
            {
                planIsValid = false;
            }
        }

        // The single-item route still fills ItemId/ItemCount, so they must agree
        // with the plan whenever an item is present at all.
        if (plan.Count > 0 &&
            (command.ItemId != plan[0].ItemId || command.ItemCount != plan[0].ItemCount))
        {
            planIsValid = false;
        }

        if (command.UserId <= 0 ||
            string.IsNullOrWhiteSpace(command.AccessToken) ||
            string.IsNullOrWhiteSpace(command.SessionId) ||
            string.IsNullOrWhiteSpace(command.DeviceUuid) ||
            !planIsValid ||
            command.PreciousCoinCount is < 0 or > MaxPreciousCoinCount ||
            command.Route is not (ItemRoute or MixedRoute or PreciousCoinRoute) ||
            !PlayerOperationIdPolicy.IsValid(command.OperationId) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.RequestedAtUtc == default)
        {
            throw new ArgumentException(
                "Invalid stamina recovery command.",
                nameof(command));
        }
    }

    public static string BuildFailureSnapshot(string errorCode) =>
        $"{{\"error_code\":\"{errorCode}\"}}";
}
