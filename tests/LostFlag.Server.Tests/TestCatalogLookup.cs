using LostFlag.Server.Application;

namespace LostFlag.Server.Tests;

internal static class TestCatalogLookup
{
    internal static int RankPassive(int unitId)
    {
        if (!UnitSkillLevelUpCatalog.EmbeddedDefault.TryGetSkill(
                unitId, UnitSkillLevelUpCatalog.LearningType, UnitSkillLevelUpCatalog.RankPassiveSlot, out var skill)
            || skill is null)
            throw new InvalidDataException("The fixture requires a rank passive.");
        return skill.SkillId;
    }
}
