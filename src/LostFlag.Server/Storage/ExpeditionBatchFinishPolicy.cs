using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal sealed record ExpeditionBatchFinishCommand(FriendSession Session, IReadOnlyList<long> AuthIds,
    string? OperationId, string RewardRevision, DateTimeOffset FinishedAtUtc,
    Func<long, string> SingleFingerprint, Func<ExpeditionSettlementOutcome, string> SingleResponseFactory,
    Func<ExpeditionBatchFinishOutcome, string> ResponseFactory);

internal sealed record ExpeditionBatchFinishOutcome(IReadOnlyList<ExpeditionRequestState> BeforeRequests,
    IReadOnlyList<ExpeditionRequestState> CompletedRequests, IReadOnlyList<ExpeditionRequestState> RemainingRequests,
    PlayerAssetBalances BeforeAssets, PlayerAssetBalances AfterAssets, IReadOnlyList<PlayerAssetLedgerEntry> Grants)
{
    /// <summary>
    /// The dispatched units aggregated across every settled request: <see cref="BeforeUnits"/>
    /// is each unit's state before the first request credited it, <see cref="AfterUnits"/> its
    /// state after the last one did. Taking a single request's snapshot would hide the EXP the
    /// other requests in the same batch granted to the same unit. Empty when no growth settled.
    /// </summary>
    public IReadOnlyList<PlayerUnitRecord> BeforeUnits { get; init; } = [];

    public IReadOnlyList<PlayerUnitRecord> AfterUnits { get; init; } = [];

    /// <summary>
    /// One entry per settled request, matching the client's
    /// <c>ExpeditionFinishAutoResponseExpData</c>. The per-request EXP is reported rather
    /// than a single total because the level cap can clamp a later request to zero.
    /// </summary>
    public IReadOnlyList<ExpeditionBatchUnitExp> UnitExpInfo { get; init; } = [];
    public IReadOnlyList<ExpeditionSettlementOutcome> Settlements { get; init; } = [];
}

internal sealed record ExpeditionBatchUnitExp(long AuthId, int UnitExp);

internal static class ExpeditionBatchFinishPolicy
{
    public static long[] Parse(JsonObject body)
    {
        if (body.Any(p => p.Key is not ("auth_ids" or "user_id" or "uuid")) || body["auth_ids"] is not JsonArray ids)
            throw Error("invalid_expedition_finish_auto", "批量领奖参数不正确，请重新选择远征。");
        var parsed = new List<long>();
        foreach (var node in ids)
        {
            if (node is not JsonValue)
                throw Error("invalid_expedition_finish_auto", "远征编号必须为整数。");
            if (!long.TryParse(node.ToJsonString(), System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out var auth))
                throw Error("invalid_expedition_finish_auto", "远征编号必须为整数。");
            parsed.Add(auth);
        }
        Validate(parsed, null);
        return parsed.Order().ToArray();
    }

    public static void Validate(IReadOnlyList<long> ids, string? operation)
    {
        if (ids.Count is < 1 or > 7 || ids.Any(id => id is < 1 or > int.MaxValue) || ids.Distinct().Count() != ids.Count)
            throw Error("invalid_expedition_finish_auto", "请选择1至7个不同的待领奖远征。");
        if (operation is { Length: > 128 } || operation is not null && string.IsNullOrWhiteSpace(operation))
            throw Error("invalid_expedition_finish_auto", "领奖操作编号无效，请重新操作。");
    }

    public static void RequireDue(ExpeditionRequestState state, DateTimeOffset now, string revision)
    {
        ExpeditionDiscardPolicy.RequireNotDiscarded(state);
        if (state.Status is not (ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable) || state.EndAtUtc > now)
            throw Error("expedition_batch_not_claimable", "所选远征尚未完成或已经领取，请刷新后重试。");
        PermanentExpeditionRewardPolicy.RequireMatchingRevision(state.RewardRevision, revision);
    }

    private static ProtocolException Error(string code, string message) => new(code, message);
}
