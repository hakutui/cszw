using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitSkillBatchPolicyTests
{
    [Fact]
    public void SingleEntryFingerprintRemainsCompatibleWithTheLegacyPolicy()
    {
        var entry = ResolveEntry(skillSlot: 1);
        var batch = CreateCommand([entry]);

        Assert.Equal(
            UnitSkillLevelUpProgressionPolicy.BuildRequestFingerprint(
                201,
                entry.LearningType,
                entry.SkillSlot,
                entry.BeforeLevel,
                entry.AfterLevel,
                entry.UseSkillPoints),
            UnitSkillLevelUpBatchPolicy.BuildRequestFingerprint(201, [entry]));
        Assert.Equal(
            UnitSkillLevelUpProgressionPolicy.SerializeRuleSnapshot(entry.Rule),
            UnitSkillLevelUpBatchPolicy.SerializeRuleSnapshot(batch));
        Assert.Equal(
            UnitSkillLevelUpProgressionPolicy.BuildRuleFingerprint(entry.Rule),
            UnitSkillLevelUpBatchPolicy.BuildRuleFingerprint(batch));
    }

    [Fact]
    public void BatchFingerprintAndSnapshotPreserveTheSubmittedEntryOrder()
    {
        var active = ResolveEntry(skillSlot: 1);
        var passive = ResolveEntry(skillSlot: 2);
        var batch = CreateCommand([active, passive]);

        Assert.NotEqual(
            UnitSkillLevelUpBatchPolicy.BuildRequestFingerprint(201, [passive, active]),
            batch.RequestFingerprint);

        var snapshot = JsonNode.Parse(UnitSkillLevelUpBatchPolicy.SerializeRuleSnapshot(batch))!
            .AsObject();
        Assert.Equal(UnitSkillLevelUpCatalog.RevisionId, snapshot["revision"]!.GetValue<string>());
        Assert.Equal(201, snapshot["unit_id"]!.GetValue<int>());
        Assert.Equal(batch.TotalSkillPoints, snapshot["skill_point_cost"]!.GetValue<int>());
        var skills = snapshot["skills"]!.AsArray();
        Assert.Equal(new[] { active.SkillId, passive.SkillId }, skills
            .Select(skill => skill!["skill_id"]!.GetValue<int>()));
    }

    [Fact]
    public void ValidateAcceptsActiveBaseAndRankPassiveOfOneFrozenUnit()
    {
        var command = CreateCommand([
            ResolveEntry(skillSlot: 1),
            ResolveEntry(skillSlot: 2),
            ResolveEntry(skillSlot: 3)
        ]);

        UnitSkillLevelUpBatchPolicy.Validate(command, UnitSkillLevelUpCatalog.EmbeddedDefault);

        Assert.Equal(command.Entries.Sum(entry => entry.UseSkillPoints), command.TotalSkillPoints);
    }

    [Fact]
    public void ValidateRejectsMalformedDuplicateAndOverflowBatches()
    {
        var active = ResolveEntry(skillSlot: 1);
        var malformed = CreateCommand([active with { BeforeLevel = 0 }]);
        Assert.Throws<ArgumentException>(
            () => UnitSkillLevelUpBatchPolicy.Validate(malformed, UnitSkillLevelUpCatalog.EmbeddedDefault));

        var duplicate = CreateCommand([active, active]);
        Assert.Throws<ArgumentException>(
            () => UnitSkillLevelUpBatchPolicy.Validate(duplicate, UnitSkillLevelUpCatalog.EmbeddedDefault));

        var overflow = CreateCommand([
            OverflowEntry(active, 1, 400020101),
            OverflowEntry(active, 2, 400020102),
            OverflowEntry(active, 3, 400020103)
        ]);
        Assert.Throws<ArgumentException>(() => UnitSkillLevelUpBatchPolicy.Validate(overflow));
    }

    private static UnitSkillLevelUpEntry ResolveEntry(int skillSlot)
    {
        Assert.True(UnitSkillLevelUpCatalog.EmbeddedDefault.TryResolve(
            201, 0, skillSlot, 1, 2, 3, 0, out var rule));
        Assert.NotNull(rule);
        return new UnitSkillLevelUpEntry(
            0,
            skillSlot,
            rule!.SkillId,
            1,
            2,
            rule.SkillPointCost,
            rule);
    }

    private static UnitSkillLevelUpEntry OverflowEntry(
        UnitSkillLevelUpEntry source,
        int skillSlot,
        int skillId) => new(
        source.LearningType,
        skillSlot,
        skillId,
        source.BeforeLevel,
        source.AfterLevel,
        int.MaxValue,
        source.Rule with
        {
            SkillSlot = skillSlot,
            SkillId = skillId,
            SkillPointCost = int.MaxValue
        });

    private static UnitSkillLevelUpBatchCommand CreateCommand(
        IReadOnlyList<UnitSkillLevelUpEntry> entries) => new(
        1,
        "access-token",
        "session-id",
        "device-uuid",
        201,
        entries,
        "operation-id",
        UnitSkillLevelUpBatchPolicy.BuildRequestFingerprint(201, entries),
        new DateTimeOffset(2026, 9, 5, 0, 0, 0, TimeSpan.Zero),
        false);
}
