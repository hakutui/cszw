using System.Security.Cryptography;
using System.Text;

namespace LostFlag.Server.Storage;

internal static class ExpeditionItemUsePolicy
{
    public const string Revision = "expedition-item-use-local/v1";
    public const string OperationRoute = "expedition/use_items";
    public const long AcceleratorItemId = 14_000_001;
    public const long CompletionItemId = 14_000_002;
    public const long SupportedItemId = AcceleratorItemId;
    public const int SecondsPerItem = 3_600;
    public const int ItemAssortmentType = FirstNormalStageSettlementPolicy.ItemAssortmentType;
    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    public static void Validate(ExpeditionUseItemsCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.UserId <= 0 ||
            command.Items is not { Count: > 0 } ||
            command.Items.Any(selection =>
                selection.AuthId <= 0 || selection.ItemId <= 0 || selection.Amount <= 0) ||
            string.IsNullOrWhiteSpace(command.RequestFingerprint) ||
            command.RequestFingerprint.Length > 128 ||
            command.UsedAtUtc == default ||
            command.ResponseFactory is null ||
            command.ClientOperationId is not null &&
            !PlayerOperationIdPolicy.IsValid(command.ClientOperationId))
        {
            throw Error(
                "expedition_item_use_invalid",
                "远征加速道具使用请求无效。");
        }

        if (command.Items.Select(selection => selection.AuthId).Distinct().Count() !=
            command.Items.Count)
        {
            throw Error(
                "expedition_item_use_duplicate_target",
                "远征请求不能重复选择。");
        }

        if (command.Items.Any(selection => selection.ItemId is not (AcceleratorItemId or CompletionItemId)))
        {
            throw Error(
                "expedition_item_use_unsupported_item",
                "该远征加速道具暂不支持。");
        }
    }

    /// <summary>
    /// Resolves an idempotency key for an expedition item use.
    ///
    /// A random GUID made every network retry a *new* operation, so a dropped
    /// response could spend items twice. The store first checks for a recent
    /// legacy retry under its player lock; only a new action gets a fresh key.
    /// A content-only key would replay identical legitimate uses forever.
    /// </summary>
    public static string ResolveOperationId(string? clientOperationId, string contentKey) =>
        clientOperationId ?? "legacy-expedition-item:" + Guid.NewGuid().ToString("N");

    public static string LegacyRunPrefix(IEnumerable<ExpeditionRequestState> states) =>
        "legacy-expedition-item:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            string.Join(";", states.OrderBy(state => state.AuthId)
                .Select(state => $"{state.AuthId}:{state.RunId:N}")))))[..32].ToLowerInvariant() + ":";

    public static string BuildAssetOperationKey(string operationId) =>
        "expedition_items:" + Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(operationId)));

    public static ExpeditionRequestState Apply(
        ExpeditionRequestState state,
        int amount,
        DateTimeOffset usedAtUtc)
        => Apply(state, AcceleratorItemId, amount, usedAtUtc);

    public static ExpeditionRequestState Apply(
        ExpeditionRequestState state,
        long itemId,
        int amount,
        DateTimeOffset usedAtUtc)
    {
        var usedAt = usedAtUtc.ToUniversalTime();
        RequireSupportedRunningState(state, usedAt);
        if (itemId == CompletionItemId)
        {
            if (amount != 1)
            {
                throw Error(
                    "expedition_item_use_excess_quantity",
                    "远征完成道具每次只能使用一个。");
            }

            var completionRemainingTicks = (state.EndAtUtc - usedAt).Ticks;
            var remainingSeconds = checked((int)(
                (completionRemainingTicks + TimeSpan.TicksPerSecond - 1) /
                TimeSpan.TicksPerSecond));
            return state with
            {
                Status = ExpeditionLifecycleStatus.Claimable,
                EndAtUtc = usedAt,
                ReducedTime = checked(state.ReducedTime + remainingSeconds),
                IsExpired = true
            };
        }

        if (itemId != AcceleratorItemId)
        {
            throw Error(
                "expedition_item_use_unsupported_item",
                "该远征加速道具暂不支持。");
        }
        var maximumAmount = GetMaximumAmount(state, usedAt);
        if (amount > maximumAmount)
        {
            throw Error(
                "expedition_item_use_excess_quantity",
                "使用数量超过该远征剩余时间允许的上限。");
        }

        var requestedTicks = checked((long)amount * TimeSpan.TicksPerSecond * SecondsPerItem);
        var remainingTicks = (state.EndAtUtc - usedAt).Ticks;
        var reducedTicks = Math.Min(requestedTicks, remainingTicks);
        var endAt = state.EndAtUtc - TimeSpan.FromTicks(reducedTicks);
        if (endAt < usedAt)
        {
            endAt = usedAt;
        }

        var reducedSeconds = checked((int)(reducedTicks / TimeSpan.TicksPerSecond));
        var isElapsed = endAt <= usedAt;
        return state with
        {
            Status = isElapsed
                ? ExpeditionLifecycleStatus.Claimable
                : ExpeditionLifecycleStatus.Running,
            EndAtUtc = endAt,
            ReducedTime = checked(state.ReducedTime + reducedSeconds),
            IsExpired = isElapsed
        };
    }

    public static IReadOnlyList<PlayerAssetMutation> BuildDebits(
        IReadOnlyList<ExpeditionItemUseSelection> selections) =>
        selections.GroupBy(selection => selection.ItemId)
            .Select(group => new PlayerAssetMutation(
                ItemAssortmentType,
                group.Key,
                -checked(group.Sum(selection => (long)selection.Amount))))
            .ToArray();

    private static int GetMaximumAmount(
        ExpeditionRequestState state,
        DateTimeOffset usedAtUtc)
    {
        var remainingTicks = (state.EndAtUtc - usedAtUtc).Ticks;
        if (remainingTicks <= 0)
        {
            throw Error(
                "expedition_item_use_already_elapsed",
                "远征已到达可领取时间，无法继续加速。");
        }

        var ticksPerItem = TimeSpan.TicksPerSecond * SecondsPerItem;
        var units = remainingTicks / ticksPerItem;
        if (remainingTicks % ticksPerItem != 0)
        {
            units++;
        }

        return checked((int)units);
    }

    private static void RequireSupportedRunningState(
        ExpeditionRequestState state,
        DateTimeOffset usedAtUtc)
    {
        ExpeditionDiscardPolicy.RequireNotDiscarded(state);
        if (state.EventId != PermanentExpeditionPolicy.EventId ||
            !ExpeditionRequestCompatibilityPolicy.IsSupported(state.RequestId))
        {
            throw Error(
                "expedition_item_use_unsupported_request",
                "该远征请求暂不支持加速。");
        }

        if (state.Status == ExpeditionLifecycleStatus.Before)
        {
            throw Error(
                "expedition_item_use_not_started",
                "远征请求尚未接受，无法加速。");
        }

        if (state.Status == ExpeditionLifecycleStatus.Claimed)
        {
            throw Error(
                "expedition_item_use_claimed",
                "远征请求已领取，无法加速。");
        }

        if (state.Status != ExpeditionLifecycleStatus.Running || state.IsExpired ||
            state.EndAtUtc <= usedAtUtc)
        {
            throw Error(
                "expedition_item_use_already_elapsed",
                "远征已到达可领取时间，无法继续加速。");
        }
    }

    private static ExpeditionStateException Error(string code, string message) =>
        new(code, message);
}
