using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal interface IMercenaryRewardStore
{
    Task<MercenarySupportResult> ReceiveAsync(
        FriendSession session, string? operationId, CancellationToken cancellationToken);
}

internal sealed record MercenaryUseCount(long OwnerUserId, int MercenaryId, int AuthId, long UseCount)
{
    public DateTimeOffset? LastExpeditionAt { get; init; }
    public DateTimeOffset? LastRaidAt { get; init; }
    public DateTimeOffset? LastRuinAt { get; init; }
}

// Explicit local rules, not recovered official economic values. Frozen into each new ticket use.
internal static class MercenaryRewardPolicy
{
    public const string Revision = "mercenary-normal-rewards-local/v1";
    public const string ReceiveRoute = "mercenary/receive";
    public const int VictoryOrdinaryCoin = 1000;
    public const int ClaimBatchSize = 1000;
    public const long ClaimBalanceCeiling = int.MaxValue;
    public static readonly TimeSpan LegacyReplayWindow = TimeSpan.FromSeconds(15);

    internal static JsonObject ProjectUse(
        long borrowerId,
        MercenaryUseCount use,
        DateTimeOffset now,
        DateTimeOffset clientNow,
        bool enableDailyBorrowLimit = true,
        DateTimeOffset? raidNow = null,
        DateTimeOffset? ruinNow = null) => new()
    {
        ["user_id"] = borrowerId.ToString(CultureInfo.InvariantCulture),
        ["owner_user_id"] = use.OwnerUserId.ToString(CultureInfo.InvariantCulture),
        ["mercenary_id"] = use.MercenaryId.ToString(CultureInfo.InvariantCulture),
        ["auth_id"] = use.AuthId.ToString(CultureInfo.InvariantCulture),
        ["use_count"] = use.UseCount.ToString(CultureInfo.InvariantCulture),
        // Normal borrowing has no corresponding native timestamp. Never impose another mode's cooldown.
        ["last_use_time_raid"] = enableDailyBorrowLimit ? MercenaryBorrowCooldownPolicy.ProjectLastUse(use.LastRaidAt, raidNow ?? now, clientNow) : "",
        ["last_use_time_expedition"] = enableDailyBorrowLimit ? MercenaryBorrowCooldownPolicy.ProjectLastUse(use.LastExpeditionAt, now, clientNow) : "",
        ["last_use_time_ruin"] = enableDailyBorrowLimit ? MercenaryBorrowCooldownPolicy.ProjectLastUse(use.LastRuinAt, ruinNow ?? now, clientNow) : ""
    };
}
