namespace LostFlag.Server.Tests;

// Reviewed weekly identities from activity-gacha-plan-all-20261014/full-character-plan.json.
// Keep the expected selection independent of the runtime catalog and plan generators.
internal static class FullFollowupRolloutPlan
{
    public static readonly DateTimeOffset StartsAtUtc = new(2026, 10, 15, 16, 0, 0, TimeSpan.Zero);

    public static DateTimeOffset StartsAt(int index) => StartsAtUtc.AddDays(index * 7);

    // The reviewed final group keeps its three pools for four weeks.
    public static DateTimeOffset EndsAt(int index) => index == Weeks.Length - 1
        ? new DateTimeOffset(2027, 7, 29, 16, 0, 0, TimeSpan.Zero) : StartsAt(index + 1);

    private sealed record Week(int EventGroupId, int[] PoolIds);
    public static readonly (int EventGroupId, int[] PoolIds)[] Weeks =
        CatalogInput.Read<Week[]>("scheduled-weeks").Select(w => (w.EventGroupId, w.PoolIds)).ToArray();
}
