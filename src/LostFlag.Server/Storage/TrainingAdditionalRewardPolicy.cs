using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal static class TrainingAdditionalRewardPolicy
{
    internal static TrainingStageDefinition Freeze(TrainingStageDefinition stage, bool enabled, int count,
        Func<int, int>? choose = null)
    {
        if (!enabled || stage.IsPractice) return stage;
        // The recovered training drop boxes are guaranteed ordinary drops.
        var pool = stage.Rewards.Where(reward => reward.RewardType == TrainingContentCatalog.DropRewardType).ToArray();
        if (pool.Length == 0) return stage;
        return stage with { AdditionalSkillRewards = Enumerable.Range(0, count)
            .Select(_ => pool[(choose ?? System.Security.Cryptography.RandomNumberGenerator.GetInt32)(pool.Length)]).ToArray() };
    }

    internal static bool HasSkill(PlayerRecord player, IReadOnlyList<PlayerUnitSkillRecord> skills,
        IReadOnlyList<TrainingDeckPosition> deck) =>
        BattleStartMechanismPolicy.HasAdditionalRewardSlot(deck.Where(p => !p.IsMercenary)
            .Select(p => player.Units.SingleOrDefault(u => u.UnitId == p.UnitId)).OfType<PlayerUnitRecord>()
            .Select(unit => Position(unit, skills)).ToArray());

    private static BattleDeckPositionSnapshot Position(PlayerUnitRecord unit, IReadOnlyList<PlayerUnitSkillRecord> skills) =>
        new(1, unit.UnitId)
        {
            UnitState = new(unit.UnitId, unit.Level, unit.Exp, unit.PromotionLevel, unit.UnitRank, unit.SkillMaxStep)
            {
                SkillOverrides = skills.Where(s => s.UnitId == unit.UnitId).Select(s =>
                    new BattleUnitSkillSnapshot(s.LearningType, s.SkillSlot, s.SkillId, s.SkillLevel)).ToArray()
            }
        };

    internal static async Task<bool> HasSkillAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        IReadOnlyList<TrainingDeckPosition> deck, CancellationToken ct)
    {
        var ids = deck.Where(p => !p.IsMercenary).Select(p => p.UnitId).Distinct().Order().ToArray();
        if (ids.Length == 0) return false;
        var units = new List<PlayerUnitRecord>();
        await using (var q = new NpgsqlCommand("SELECT unit_id,level,exp,promotion_level,unit_rank,skill_max_step FROM player_units WHERE user_id=@user AND unit_id=ANY(@ids) ORDER BY unit_id FOR UPDATE;", c, t))
        {
            q.Parameters.AddWithValue("user", user); q.Parameters.AddWithValue("ids", ids);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) units.Add(new PlayerUnitRecord(r.GetInt32(0), DateTimeOffset.UnixEpoch,
                r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), false, 0, 0));
        }
        var skills = new List<PlayerUnitSkillRecord>();
        await using (var q = new NpgsqlCommand("SELECT unit_id,learning_type,skill_slot,skill_id,skill_level FROM player_unit_skills WHERE user_id=@user AND unit_id=ANY(@ids) ORDER BY unit_id,learning_type,skill_slot FOR UPDATE;", c, t))
        {
            q.Parameters.AddWithValue("user", user); q.Parameters.AddWithValue("ids", ids);
            await using var r = await q.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) skills.Add(new(r.GetInt32(0), r.GetInt32(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4)));
        }
        return BattleStartMechanismPolicy.HasAdditionalRewardSlot(units.Select(unit => Position(unit, skills)).ToArray());
    }
}
