using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresPresentboxStore
{
    private async Task GrantUnitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long userId, PresentboxItem item, DateTimeOffset now, CancellationToken ct)
    {
        if (units is null || skills is null || !units.TryGetUnit(checked((int)item.AssetId), out var unit) || unit is null)
            throw new InvalidOperationException("The present-box character catalog is unavailable.");
        await using var insert = new NpgsqlCommand("""
            INSERT INTO player_units(user_id,unit_id,got_at,level,exp,promotion_level,unit_rank,
                skill_max_step,is_view_promotion,synonym_max_hp,synonym_attack)
            VALUES(@user,@unit,@now,1,0,0,@rank,@step,FALSE,0,0)
            ON CONFLICT(user_id,unit_id) DO NOTHING RETURNING unit_id;
            """, connection, transaction);
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("unit", unit.UnitId);
        insert.Parameters.AddWithValue("now", now);
        insert.Parameters.AddWithValue("rank", unit.BasicRank);
        insert.Parameters.AddWithValue("step", CompatibilityPlayerDefaults.StarterSkillMaxStep);
        // Preserve owned characters and their progress.
        if (await insert.ExecuteScalarAsync(ct) is not null)
            await PostgresNormalGachaAlphaStore.InsertInitialSkillsAsync(connection, transaction,
                userId, unit, unit.BasicRank, now, skills, ct);
    }
}
