using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitRankUpProgressionPolicyTests
{
    private static readonly UnitRankUpRule Rule = new(
        SourceId: 20102,
        UnitId: 201,
        BeforeRank: 1,
        AfterRank: 2,
        SegmentItemId: 2000201,
        CommonMaterialItemId: 2000001,
        TotalMaterialCost: 50,
        EquipSlotNum: 1,
        SkillStepMaxLevel: 4,
        SkillPassiveMaxLevel: 4,
        AdditionalMaxHp: 300,
        AdditionalAttack: 30,
        AdditionalDefense: 0,
        AdditionalRatio: 13000);

    [Theory]
    [InlineData(50, 0, 50, 0)]
    [InlineData(25, 25, 25, 25)]
    [InlineData(0, 50, 0, 50)]
    [InlineData(60, 60, 50, 0)]
    public void AllocationConsumesExclusiveSoulFirstAndCommonSoulForRemainder(
        long exclusive,
        long common,
        int expectedExclusive,
        int expectedCommon)
    {
        var balances = new Dictionary<int, long>
        {
            [Rule.SegmentItemId] = exclusive,
            [Rule.CommonMaterialItemId] = common
        };

        Assert.True(UnitRankUpProgressionPolicy.TryAllocateMaterials(Rule, balances, out var debits));
        Assert.Equal(50, debits.Sum(debit => debit.Count));
        Assert.Equal(expectedExclusive,
            debits.SingleOrDefault(debit => debit.ItemId == Rule.SegmentItemId)?.Count ?? 0);
        Assert.Equal(expectedCommon,
            debits.SingleOrDefault(debit => debit.ItemId == Rule.CommonMaterialItemId)?.Count ?? 0);
    }

    [Fact]
    public void AllocationRejectsInsufficientCombinedBalance()
    {
        Assert.False(
            UnitRankUpProgressionPolicy.TryAllocateMaterials(
                Rule,
                new Dictionary<int, long>
                {
                    [Rule.SegmentItemId] = 20,
                    [Rule.CommonMaterialItemId] = 29
                },
                out var debits));
        Assert.Empty(debits);
    }
}
