namespace LostFlag.Server.Storage;

internal static class ExpeditionOfferExpiryPolicy
{
    // Explicit local rule; the recovered native Master does not prove an offer TTL.
    public const string LegacyRevision = "expedition-request-local/v1";
    public const int LifetimeSeconds = 86_400;

    public static DateTimeOffset Deadline(DateTimeOffset acquiredAtUtc) =>
        acquiredAtUtc.ToUniversalTime().AddSeconds(LifetimeSeconds);

    public static ExpeditionRequestState Refresh(ExpeditionRequestState state, DateTimeOffset nowUtc)
    {
        if (state.DrawingItemId is null || state.Status != ExpeditionLifecycleStatus.Before) return state;
        if (state.RequestRevision == LegacyRevision)
            state = state with { RequestRevision = ExpeditionRequestCompatibilityPolicy.Revision, OrderAvailableAtUtc = Deadline(nowUtc) };
        return state.RequestRevision == ExpeditionRequestCompatibilityPolicy.Revision && state.OrderAvailableAtUtc <= nowUtc
            ? state with { Status = ExpeditionLifecycleStatus.Discarded, IsExpired = true }
            : state;
    }

    public static void RequireAvailable(ExpeditionRequestState? state, DateTimeOffset nowUtc)
    {
        if (state is { DrawingItemId: not null, Status: ExpeditionLifecycleStatus.Before or ExpeditionLifecycleStatus.Discarded }
            && state.RequestRevision == ExpeditionRequestCompatibilityPolicy.Revision && state.OrderAvailableAtUtc <= nowUtc)
            throw new ExpeditionStateException("expedition_offer_expired", "该绘马的委托期限已过，请刷新远征列表后选择其他委托。");
    }

    public static bool OccupiesPosition(ExpeditionRequestState state) =>
        state.Status is ExpeditionLifecycleStatus.Before or ExpeditionLifecycleStatus.Running or ExpeditionLifecycleStatus.Claimable
        || state is { Status: ExpeditionLifecycleStatus.Discarded, IsExpired: true };
}
