using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

// Caller owns the player lock and business transaction. Never mutate skills from a read path.
internal static class PostgresUnitRankPassivePersistence
{
    internal static async Task EnsureAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        int unitId,
        int unitRank,
        DateTimeOffset updatedAtUtc,
        UnitSkillLevelUpCatalog catalog,
        CancellationToken cancellationToken)
    {
        if (!catalog.TryGetRankPassive(unitId, unitRank, out var skill) || skill is null)
        {
            if (unitRank >= UnitSkillLevelUpCatalog.RankPassiveUnlockRank)
            {
                throw new InvalidOperationException("Owned unit has no supported Rank passive definition.");
            }
            return;
        }

        const string readSql = """
            SELECT skill_slot, skill_id, skill_level FROM player_unit_skills
            WHERE user_id=@user_id AND unit_id=@unit_id AND learning_type=0
              AND (skill_slot=3 OR skill_id=@skill_id) FOR UPDATE;
            """;
        var exists = false;
        await using (var read = new NpgsqlCommand(readSql, connection, transaction))
        {
            read.Parameters.AddWithValue("user_id", userId);
            read.Parameters.AddWithValue("unit_id", unitId);
            read.Parameters.AddWithValue("skill_id", skill.SkillId);
            await using var reader = await read.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (exists || reader.GetInt32(0) != skill.SkillSlot ||
                    reader.GetInt32(1) != skill.SkillId || reader.GetInt32(2) < 1)
                {
                    throw new InvalidOperationException("Rank passive conflicts with persisted skill state.");
                }
                exists = true;
            }
        }
        if (exists)
        {
            return;
        }

        const string insertSql = """
            INSERT INTO player_unit_skills
                (user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at)
            VALUES (@user_id,@unit_id,0,3,@skill_id,1,@updated_at);
            """;
        await using var insert = new NpgsqlCommand(insertSql, connection, transaction);
        insert.Parameters.AddWithValue("user_id", userId);
        insert.Parameters.AddWithValue("unit_id", unitId);
        insert.Parameters.AddWithValue("skill_id", skill.SkillId);
        insert.Parameters.AddWithValue("updated_at", updatedAtUtc);
        if (await insert.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new InvalidOperationException("Rank passive could not be persisted.");
        }
    }
}
