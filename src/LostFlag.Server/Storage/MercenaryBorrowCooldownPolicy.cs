using LostFlag.Server.Protocol;

namespace LostFlag.Server.Storage;

internal static class MercenaryBorrowCooldownPolicy
{
    public static readonly TimeSpan Duration = TimeSpan.FromHours(2);

    internal static string ProjectLastUse(DateTimeOffset? lastUse, DateTimeOffset now, DateTimeOffset clientNow)
    {
        // Native IsOverOfSpecifiedDateAtDateline only understands a daily lock.
        // Project a current-day marker while the real rolling cooldown is active,
        // then clear it on the next directory refresh. Never rewrite stored history.
        return lastUse is { } used && used > now - Duration ? ProtocolTime.Format(clientNow) : string.Empty;
    }
}
