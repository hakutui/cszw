using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal static class MercenaryDirectoryStrengthProjection
{
    internal const string Revision = "mercenary-strength-ordinary-no-ornament/v1";

    public static JsonObject BuildInfo(MercenaryUnitSnapshot support,
        NativeUnitParameterCalculator parameters, UnitSkillLevelUpCatalog skills)
    {
        if (!parameters.TryCalculate(support.Unit, out var stats) || stats is null) throw Unavailable();
        try
        {
            var totalSkillLevels = 0;
            foreach (var skill in support.Skills)
            {
                if (!skills.TryGetSkill(support.Unit.UnitId, skill.LearningType, skill.SkillSlot, out var definition) ||
                    definition is null || definition.SkillId != skill.SkillId ||
                    definition.MasterType is not (1 or 2)) throw Unavailable();
                totalSkillLevels = checked(totalSkillLevels + skill.SkillLevel);
            }
            // Native guest initialization consumes only provided rows. Missing active means level0;
            // missing passive means no object. Do not add Master defaults or unlock skills on read.
            // Current equipment storage has no ornament skills/additional parameters. Native strength
            // includes those additions, NOT normal equipment base stats (which Unity computes itself).
            var totalPower = checked((int)(stats.NetMaxHp / 10 + stats.NetAttack + 10L * totalSkillLevels));
            return MercenaryDirectoryProtocolProjection.BuildInfo(support, totalPower, parameters.UnitCatalog);
        }
        catch (ArgumentException) { throw Unavailable(); }
        catch (OverflowException) { throw Unavailable(); }
    }

    private static ProtocolException Unavailable() =>
        new("mercenary_unavailable", "支援角色的数据不完整，请重新配置支援。");
}
