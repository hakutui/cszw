using LostFlag.Server.Configuration;

namespace LostFlag.Server.Storage;

internal sealed record ExpeditionDiscardCommand(
    long UserId, long AuthId, bool AllowPermanentOffer, DateTimeOffset DiscardedAtUtc,
    string? OperationId, Func<IReadOnlyList<ExpeditionRequestState>, string> ResponseFactory)
{
    public FriendSession? Session { get; init; }
}

internal static class ExpeditionDiscardPolicy
{
    public static string OperationKey(ExpeditionDiscardCommand command)
    {
        if (command.AuthId is < 1 or > int.MaxValue ||
            command.OperationId is { Length: > 128 } ||
            command.OperationId is not null && string.IsNullOrWhiteSpace(command.OperationId))
            throw new ExpeditionStateException("invalid_expedition_discard", "请选择有效的绘马后重试。");
        return command.OperationId is null ? $"legacy:{command.AuthId}" : $"explicit:{command.OperationId}";
    }

    public static ExpeditionRequestState Apply(ExpeditionRequestState? state, ExpeditionDiscardCommand command)
    {
        var permanentOffer = command.AllowPermanentOffer &&
            command.AuthId == PermanentExpeditionPolicy.ResolveAuthId(command.UserId) &&
            (state is null || state is { Status: ExpeditionLifecycleStatus.Claimed, SourceTicketId: null });
        if (permanentOffer)
        {
            var now = command.DiscardedAtUtc.ToUniversalTime();
            state = new ExpeditionRequestState(command.UserId, command.AuthId, Guid.NewGuid(),
                "expedition-discard-local/v1", null, ExpeditionLifecycleStatus.Before,
                PermanentExpeditionPolicy.Position, PermanentExpeditionPolicy.EventId,
                PermanentExpeditionPolicy.RequestId, 0, 0, now, now,
                now.AddSeconds(PermanentExpeditionPolicy.DurationSeconds), PermanentExpeditionPolicy.DurationSeconds,
                0, false, "[]", null, null, null);
        }
        if (state is null || state.UserId != command.UserId || state.AuthId != command.AuthId)
            throw new ExpeditionStateException("expedition_not_found", "未找到该绘马，请刷新远征列表。");
        if (state.Status != ExpeditionLifecycleStatus.Before)
            throw new ExpeditionStateException("expedition_discard_not_before", "只能废弃尚未出发的绘马，已出发的远征请完成后领奖。");
        return state with { Status = ExpeditionLifecycleStatus.Discarded, IsExpired = false, ReducedTime = 0 };
    }

    public static void RequireNotDiscarded(ExpeditionRequestState? state)
    {
        if (state?.Status == ExpeditionLifecycleStatus.Discarded)
            throw new ExpeditionStateException("expedition_discarded", "该绘马已废弃，请选择其他远征。");
    }

    // Native UserData ignores [], while Controller maps status40 to an empty slot.
    // Never let an older discarded row overwrite a newly acquired request at that position.
    public static IReadOnlyList<ExpeditionRequestState> ForProjection(IEnumerable<ExpeditionRequestState> states) =>
        states.GroupBy(s => s.Position)
            .Select(g => g.OrderBy(s => s.Status is ExpeditionLifecycleStatus.Discarded or ExpeditionLifecycleStatus.Claimed)
                .ThenByDescending(s => s.AuthId).First())
            .OrderBy(s => s.Position).ToArray();

    public static IReadOnlyList<ExpeditionRequestState> ForNativeProjection(
        IEnumerable<ExpeditionRequestState> states, bool reservePermanentSlot)
    {
        var projected = ForProjection(states);
        var capacity = NativeSlotCapacity(projected);
        var selected = projected
            .OrderBy(NativePriority)
            .ThenBy(state => state.Position)
            .ThenBy(state => state.AuthId)
            .Take(capacity - (reservePermanentSlot ? 1 : 0)).ToArray();
        // Native InitRequestInfo draws by position, but FinishRequest indexes the
        // response list by position - 1. Claimed rows disappear on the next list,
        // so preserving their old gaps selects another auth_id or goes out of
        // range. Compact only the outgoing view; never change stored positions.
        return selected.OrderBy(state => state.Position).ThenBy(state => state.AuthId)
            .Select((state, index) => state with { Position = index + (reservePermanentSlot ? 2 : 1) })
            .ToArray();
    }

    // Settled rows occur only in result responses. Keep all seven historical
    // trips available there, and shrink the view naturally as claims complete.
    public static int NativeSlotCapacity(IEnumerable<ExpeditionRequestState> states) =>
        Math.Max(ExpeditionOptions.PermanentRequestSlotCount, Math.Min(7, states.Count(state =>
            state.Status is ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable or
                ExpeditionLifecycleStatus.Claimed)));

    public static void RequireDispatchCapacity(IEnumerable<ExpeditionRequestState> states, int additional = 1)
    {
        var occupied = states.Count(state =>
            state.Status is ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable);
        if (additional > ExpeditionOptions.PermanentRequestSlotCount - occupied)
            throw new ExpeditionStateException(
                "expedition_capacity_reached", "同时远征上限为5个，请先领取已完成远征的奖励。");
    }

    public static bool ReservePermanentSlot(long userId, IReadOnlyList<ExpeditionRequestState> states) =>
        states.Count(state => state.Status is ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable ||
            state.Status == ExpeditionLifecycleStatus.Claimed &&
            state.AuthId != PermanentExpeditionPolicy.ResolveAuthId(userId)) < ExpeditionOptions.PermanentRequestSlotCount &&
        states.All(state => state.AuthId != PermanentExpeditionPolicy.ResolveAuthId(userId) ||
            state.Status == ExpeditionLifecycleStatus.Claimed);

    private static int NativePriority(ExpeditionRequestState state) => state.Status switch
    {
        // Claimed rows exist only in the current settlement response and must reach the result screen.
        ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable or
            ExpeditionLifecycleStatus.Claimed => 0,
        ExpeditionLifecycleStatus.Before => 1,
        ExpeditionLifecycleStatus.Discarded when state.IsExpired => 2,
        _ => 3
    };

    public static int TakeFreePosition(HashSet<int> occupied)
    {
        var position = PermanentExpeditionPolicy.Position + 1;
        while (!occupied.Add(position)) position = checked(position + 1);
        return position;
    }
}
