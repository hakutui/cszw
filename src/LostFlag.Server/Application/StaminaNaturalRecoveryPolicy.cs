using LostFlag.Server.Configuration;

namespace LostFlag.Server.Application;

/// <summary>
/// Server-side natural stamina recovery.
///
/// The client is told stamina refills on its own — game setting 9205 publishes
/// <see cref="NativeBattleGameSettingsProjectionPolicy.StaminaAutoRecoveryIntervalSeconds"/>
/// — but the server never implemented it. current_stamina only ever moved when
/// a battle spent it or a recovery item restored it, so a player who ran out
/// stayed at zero forever. Recovery is settled lazily from the
/// player_battle_stamina.updated_at column the row has always carried, so this
/// needs no schema change.
/// </summary>
internal static class StaminaNaturalRecoveryPolicy
{
    public static int IntervalSeconds =>
        NativeBattleGameSettingsProjectionPolicy.StaminaAutoRecoveryIntervalSeconds;

    public static int PointsPerInterval =>
        NativeBattleGameSettingsProjectionPolicy.StaminaAutoRecoveryValue;

    /// <summary>
    /// Projects <paramref name="current"/> forward from <paramref name="anchorUtc"/>
    /// to <paramref name="nowUtc"/>.
    /// </summary>
    /// <returns>
    /// The settled stamina, the anchor to persist alongside it, and how many
    /// seconds of the next interval that anchor has already accumulated. The
    /// anchor deliberately keeps the unconsumed remainder instead of jumping to
    /// <paramref name="nowUtc"/>, so partial progress toward the next point
    /// survives across requests.
    /// </returns>
    public static StaminaRecoverySettlement Settle(
        int current,
        int max,
        DateTimeOffset anchorUtc,
        DateTimeOffset nowUtc)
    {
        // A full bar does not accumulate, so its anchor tracks the clock: the
        // first point lost afterwards starts a fresh interval.
        if (current >= max || IntervalSeconds <= 0 || PointsPerInterval <= 0)
        {
            return new StaminaRecoverySettlement(current, nowUtc, 0);
        }

        var elapsed = nowUtc - anchorUtc;
        if (elapsed <= TimeSpan.Zero)
        {
            return new StaminaRecoverySettlement(current, anchorUtc, 0);
        }

        // long throughout: a deployment left running for months produces an
        // interval count that overflows int before the Min clamp can apply.
        var intervals = (long)(elapsed.TotalSeconds / IntervalSeconds);
        var settled = (int)Math.Min(max, current + (intervals * PointsPerInterval));
        if (settled >= max)
        {
            return new StaminaRecoverySettlement(max, nowUtc, 0);
        }

        var newAnchor = anchorUtc.AddSeconds(intervals * (double)IntervalSeconds);
        var remainder = (int)Math.Clamp(
            (nowUtc - newAnchor).TotalSeconds,
            0,
            IntervalSeconds - 1);
        return new StaminaRecoverySettlement(settled, newAnchor, remainder);
    }

    /// <summary>
    /// Seconds until the bar is full again, given a state already settled to
    /// "now" by <see cref="Settle"/>. Zero when the bar is full.
    /// </summary>
    public static long SecondsUntilFull(int current, int max, int recoveryElapsedSeconds)
    {
        var missing = max - current;
        if (missing <= 0 || IntervalSeconds <= 0 || PointsPerInterval <= 0)
        {
            return 0;
        }

        var intervals = (missing + PointsPerInterval - 1) / PointsPerInterval;
        return ((long)intervals * IntervalSeconds) - recoveryElapsedSeconds;
    }
}

/// <param name="Stamina">Stamina after natural recovery is applied.</param>
/// <param name="AnchorUtc">The updated_at value to persist with it.</param>
/// <param name="RecoveryElapsedSeconds">
/// Seconds already accumulated toward the next point, always less than one
/// interval.
/// </param>
internal readonly record struct StaminaRecoverySettlement(
    int Stamina,
    DateTimeOffset AnchorUtc,
    int RecoveryElapsedSeconds);
