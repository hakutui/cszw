using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleFinishTimeLimitTests
{
    [Theory]
    [InlineData(10, 90)]
    [InlineData(11, 110)]
    [InlineData(15, 110)]
    public void HakuContractAdditionUsesFrozenLearnedSkill(int skillLevel, int expected)
    {
        var snapshot = Snapshot();
        Assert.Equal(90, snapshot.TimeLimitSeconds);
        Assert.Equal(expected, QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(
            snapshot, [Haku(skillLevel)]));
        Assert.Equal(90, snapshot.TimeLimitSeconds);
    }

    [Fact]
    public void ValidatedSupportGetsSameExtensionOnlyOnce()
    {
        var haku = Haku(15) with { Mercenary = new(2, 1, 123, "test") };
        Assert.Equal(110, QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(
            Snapshot(), [haku, haku with { Position = 2 }]));
    }

    [Fact]
    public void UnitIdentityAloneAndLegacyMissingSkillDoNotGrantExtension()
    {
        Assert.Equal(90, QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(
            Snapshot(), [new(1, 8901)]));
        Assert.Equal(90, QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(
            Snapshot(), [Haku(15) with { UnitState = Haku(15).UnitState! with { SkillOverrides = [] } }]));
        Assert.Null(QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(null, [Haku(15)]));
    }

    [Theory]
    [InlineData(987654321, 2, 0)]
    [InlineData(100890101, 3, 0)]
    [InlineData(100890101, 2, 1)]
    public void DifferentSkillSlotOrLearningTypeDoesNotGrantExtension(int skillId, int slot, int learningType)
    {
        var haku = Haku(15);
        haku = haku with { UnitState = haku.UnitState! with
            { SkillOverrides = [new(learningType, slot, skillId, 15)] } };
        Assert.Equal(90, QuestBattleFinishFlowService.GetFrozenElapsedTimeLimitSeconds(Snapshot(), [haku]));
    }

    private static BattleDeckPositionSnapshot Haku(int skillLevel) => new(1, 8901)
    {
        UnitState = new(8901, 53, 160295, 15, 5, 3)
        { SkillOverrides = [new(0, 2, 100890101, skillLevel)] }
    };

    private static BattleStageCombatSnapshot Snapshot() => BattleStageCombatSnapshotPolicy.ResolveMainline(
        110131101, MainlineStageLedgerCatalog.LoadFromContentRoot(AppContext.BaseDirectory))!;
}
