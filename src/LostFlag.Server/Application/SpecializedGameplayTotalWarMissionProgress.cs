using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayMissionService
{
    internal sealed record FeaturedUnitProgress(int Rank, int Promotion);
    internal sealed record FeaturedVictory(int UnitId, DateTimeOffset At, long Count = 1);

    internal static async Task<(Dictionary<int, FeaturedUnitProgress> Units, HashSet<int> Stories,
        List<FeaturedVictory> Victories)> ReadFeaturedProgressAsync(NpgsqlConnection c, NpgsqlTransaction? t,
        long user, DateTimeOffset start, DateTimeOffset end, CancellationToken ct, DateTimeOffset[]? boundaries = null)
    {
        var units = new Dictionary<int, FeaturedUnitProgress>();
        await using (var cmd = Command(c, t, "SELECT unit_id,unit_rank,promotion_level FROM player_units WHERE user_id=@user;", ("user", user)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) units[reader.GetInt32(0)] = new(reader.GetInt32(1), reader.GetInt32(2));
        }
        var stories = new HashSet<int>();
        await using (var cmd = Command(c, t, "SELECT episode_id FROM story_progress WHERE user_id=@user AND is_completed;", ("user", user)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) stories.Add(reader.GetInt32(0));
        }
        // Whole hours use counters. Only hours containing an exact mission/window
        // boundary read narrow facts; neither path reads historical roster JSON.
        var victories = new List<FeaturedVictory>();
        var cuts = (boundaries ?? []).Append(start).Append(end).Select(at => at.ToUniversalTime()).Distinct().ToArray();
        await using (var cmd = Command(c, t, """
            WITH edges AS MATERIALIZED (
                SELECT DISTINCT date_bin('1 hour',cut,'2000-01-01Z') AS hour FROM unnest(@cuts::timestamptz[]) cut
                WHERE cut<>date_bin('1 hour',cut,'2000-01-01Z')
            )
            SELECT unit_id,hour,victory_count FROM featured_victory_hours h
            WHERE user_id=@user AND hour>=@start AND hour<@end AND victory_count<>0
                AND NOT EXISTS(SELECT 1 FROM unnest(@cuts::timestamptz[]) cut WHERE cut>h.hour AND cut<h.hour+interval '1 hour')
            UNION ALL
            SELECT unit_id,completed_at,victory_count FROM edges e JOIN featured_victory_facts f
                ON f.completed_at>=e.hour AND f.completed_at<e.hour+interval '1 hour'
            WHERE user_id=@user AND completed_at>=@start AND completed_at<@end
            ;
            """, ("user", user), ("start", start), ("end", end), ("cuts", cuts)))
        {
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) victories.Add(new(reader.GetInt32(0), reader.GetFieldValue<DateTimeOffset>(1), reader.GetInt64(2)));
        }
        return (units, stories, victories);
    }
}
