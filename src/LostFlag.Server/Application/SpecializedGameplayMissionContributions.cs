using System.Globalization;
using System.Numerics;
using LostFlag.Server.Configuration;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayMissionService
{
    // Full hours and lifetime rescue earnings use transactionally maintained
    // counters. Only the two partial boundary hours read individual ledger rows.
    internal static async Task<(Dictionary<int, BigInteger> Contribution, BigInteger RescueEarned)>
        ReadContributionProgressAsync(NpgsqlConnection c, NpgsqlTransaction? t, long user,
            GameplayPublicationOptions options, GameplayPublicationOptions totalWarWindow,
            IReadOnlyList<int> raidPeriods, CancellationToken ct)
    {
        var periods = options.EnableRaidMonthlyCalendar ? raidPeriods.Distinct().ToArray() : [];
        var groups = periods.Select(id => RaidCalendar.EventGroups[id - 1]).ToArray();
        var starts = periods.Select(id => options.ForRaidPeriod(id).StartsAtUtc.ToUniversalTime()).ToArray();
        var ends = periods.Select(id => options.ForRaidPeriod(id).EndsAtUtc.ToUniversalTime()).ToArray();
        var contribution = new Dictionary<int, BigInteger>();
        await using var cmd = Command(c, t, """
            WITH raid_windows AS (
                SELECT * FROM unnest(@groups::integer[],@starts::timestamptz[],@ends::timestamptz[])
                    AS w(group_id,starts_at,ends_at)
            ), windows AS (
                SELECT 1031 assortment_type,NULL::bigint asset_id,@start::timestamptz starts_at,@end::timestamptz ends_at
                WHERE @start<@end
                UNION ALL
                SELECT 1031,group_id::bigint,starts_at,ends_at FROM raid_windows WHERE starts_at<ends_at
                UNION ALL
                SELECT 1032,NULL::bigint,@tw_start,@tw_end WHERE @tw_start<@tw_end
            ), edges AS (
                SELECT assortment_type,asset_id,starts_at,
                    LEAST(ends_at,date_bin('1 hour',starts_at,'2000-01-01Z')+interval '1 hour') ends_at
                FROM windows WHERE starts_at<>date_bin('1 hour',starts_at,'2000-01-01Z')
                UNION
                SELECT assortment_type,asset_id,GREATEST(starts_at,date_bin('1 hour',ends_at,'2000-01-01Z')),ends_at
                FROM windows WHERE ends_at<>date_bin('1 hour',ends_at,'2000-01-01Z')
            ), contributions AS (
                SELECT h.asset_id,h.earned_amount amount FROM windows w JOIN mission_contribution_hours h
                    ON h.user_id=@user AND h.assortment_type=w.assortment_type
                    AND h.hour>=w.starts_at AND h.hour<w.ends_at AND h.hour+interval '1 hour'<=w.ends_at
                    AND (h.asset_id=w.asset_id OR (w.asset_id IS NULL AND NOT(h.asset_id=ANY(@groups))))
                UNION ALL
                SELECT l.asset_id,l.delta::numeric FROM edges w JOIN player_asset_ledger l
                    ON l.user_id=@user AND l.assortment_type=w.assortment_type
                    AND l.created_at>=w.starts_at AND l.created_at<w.ends_at
                    AND (l.asset_id=w.asset_id OR (w.asset_id IS NULL AND NOT(l.asset_id=ANY(@groups))))
                WHERE l.delta>0 AND ((l.assortment_type=1031 AND l.source_kind='specialized-event')
                    OR (l.assortment_type=1032 AND l.source_kind IN ('specialized-event','specialized-mission')))
            )
            SELECT 0,asset_id,SUM(amount)::text FROM contributions GROUP BY asset_id
            UNION ALL
            SELECT 1040,0::bigint,earned_amount::text FROM mission_rescue_earned_totals WHERE user_id=@user;
            """, ("user", user), ("groups", groups), ("starts", starts), ("ends", ends),
            ("start", options.StartsAtUtc), ("end", options.EndsAtUtc),
            ("tw_start", totalWarWindow.StartsAtUtc), ("tw_end", totalWarWindow.EndsAtUtc));
        var rescueEarned = BigInteger.Zero;
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var amount = BigInteger.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
            if (reader.GetInt32(0) == 1040) rescueEarned = amount;
            else contribution[checked((int)reader.GetInt64(1))] = amount;
        }
        foreach (var group in groups) contribution.TryAdd(group, BigInteger.Zero);
        return (contribution, rescueEarned);
    }
}
