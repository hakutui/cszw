using System.Globalization;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal readonly record struct CharacterMissionCounters(
    long UnitBattleWins,
    long KoikoiWins,
    IReadOnlySet<int> KoikoiYaku)
{
    /// <summary>
    /// Skill levels for this unit, keyed by the player-skill reader's
    /// (learning type, slot) identity.
    /// </summary>
    internal IReadOnlyDictionary<(int LearningType, int SkillSlot), int>?
        UnitSkillLevelsByTypeAndSlot { get; init; }

    /// <summary>
    /// Highest winning mission score including the actual victory transfer;
    /// legacy v1 records retain their prior mission interpretation.
    /// </summary>
    internal long KoikoiBestWinningPoint { get; init; }
}

internal static class CharacterMissionEvaluator
{
    /// <summary>
    /// Resolves the display progress for one character mission. The counters
    /// are already scoped to the unit represented by <paramref name="unit"/>.
    /// </summary>
    internal static long ResolveProgress(
        CharacterMissionDefinition mission,
        PlayerUnitRecord unit,
        CharacterMissionCounters counters)
    {
        ArgumentNullException.ThrowIfNull(mission);
        ArgumentNullException.ThrowIfNull(unit);

        return mission.ConditionType switch
        {
            204 => unit.PromotionLevel,
            202 => unit.Level,
            1202 => ResolveKoikoiProgress(mission, counters),
            311 => counters.UnitBattleWins,
            1204 => ResolveKoikoiYakuProgress(mission, counters),
            203 => unit.UnitRank,
            // These tracks were matched against the official Master unit and
            // skill rows: 205 is the generic active/連撃 track, while 206 and
            // 207 name the unit's base and Rank passive skills respectively.
            205 => ResolveSkillProgress(counters, UnitSkillLevelUpCatalog.ActiveSlot),
            206 => ResolveSkillProgress(counters, UnitSkillLevelUpCatalog.BasePassiveSlot),
            207 => ResolveSkillProgress(counters, UnitSkillLevelUpCatalog.RankPassiveSlot),
            _ => 0
        };
    }

    /// <summary>Progress reaches the catalog threshold inclusively.</summary>
    internal static bool IsAchieved(CharacterMissionDefinition mission, long progress)
    {
        ArgumentNullException.ThrowIfNull(mission);
        return progress >= mission.ConditionValue;
    }

    private static long ResolveSkillProgress(
        CharacterMissionCounters counters,
        int skillSlot)
    {
        if (counters.UnitSkillLevelsByTypeAndSlot is null)
        {
            return 0;
        }

        if (counters.UnitSkillLevelsByTypeAndSlot.TryGetValue(
                (UnitSkillLevelUpCatalog.LearningType, skillSlot),
                out var skillLevel))
        {
            return Math.Max(0, skillLevel);
        }

        // An absent reader row represents the native level-one baseline for
        // active/base-passive skills. The rank passive has no usable skill row
        // until unlocked, so its missing-row progress remains zero.
        return skillSlot == UnitSkillLevelUpCatalog.RankPassiveSlot ? 0 : 1;
    }

    private static long ResolveKoikoiProgress(
        CharacterMissionDefinition mission,
        CharacterMissionCounters counters) => mission.SubConditionType switch
        {
            0 => Math.Max(0, counters.KoikoiWins),
            4 => HasWonKoikoiAtOrAbovePointThreshold(mission, counters) ? 1 : 0,
            _ => 0
        };

    private static bool HasWonKoikoiAtOrAbovePointThreshold(
        CharacterMissionDefinition mission,
        CharacterMissionCounters counters) =>
        int.TryParse(
            mission.SubCondition,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var pointThreshold) &&
        counters.KoikoiBestWinningPoint > 0 &&
        counters.KoikoiBestWinningPoint >=
            pointThreshold;

    private static long ResolveKoikoiYakuProgress(
        CharacterMissionDefinition mission,
        CharacterMissionCounters counters) =>
        mission.SubConditionType == 5 &&
        int.TryParse(
            mission.SubCondition,
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out var yakuId) &&
        counters.KoikoiYaku is not null &&
        counters.KoikoiYaku.Contains(yakuId)
            ? 1
            : 0;
}
