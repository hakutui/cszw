using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class QuestBattleFinishFlowServiceTests
{
    [Theory]
    [MemberData(nameof(RecoveredRosterCases))]
    public void FixedStoryExhibitionRosterMatchesRecoveredPositionAndUnitIdentity(
        IReadOnlyList<StoryExhibitionDeckPosition> frozenDeck,
        IReadOnlyList<RecoveredExhibitionUnit> recoveredRoster)
    {
        Assert.True(QuestBattleFinishFlowService.HasFixedStoryExhibitionRoster(
            frozenDeck,
            recoveredRoster));
    }

    [Fact]
    public void FixedStoryExhibitionRosterRejectsWrongUnitAtRecoveredPosition()
    {
        var recoveredRoster = new[]
        {
            Unit(position: 1, unitId: 101),
            Unit(position: 2, unitId: 6201),
            Unit(position: 3, unitId: 5801),
            Unit(position: 5, unitId: 4801)
        };

        Assert.False(QuestBattleFinishFlowService.HasFixedStoryExhibitionRoster(
            [new(1, 101), new(2, 6201), new(3, 5801), new(5, 4802)],
            recoveredRoster));
    }

    public static IEnumerable<object[]> RecoveredRosterCases()
    {
        yield return
        [
            new StoryExhibitionDeckPosition[] { new(2, 101) },
            new RecoveredExhibitionUnit[] { Unit(position: 2, unitId: 101) }
        ];
        yield return
        [
            new StoryExhibitionDeckPosition[]
            {
                new(5, 4801), new(1, 101), new(3, 5801), new(2, 6201)
            },
            new RecoveredExhibitionUnit[]
            {
                Unit(position: 1, unitId: 101),
                Unit(position: 2, unitId: 6201),
                Unit(position: 3, unitId: 5801),
                Unit(position: 5, unitId: 4801)
            }
        ];
        yield return
        [
            new StoryExhibitionDeckPosition[]
            {
                new(1, 101), new(2, 201), new(3, 701), new(4, 5801), new(5, 6201)
            },
            new RecoveredExhibitionUnit[]
            {
                Unit(position: 1, unitId: 101),
                Unit(position: 2, unitId: 201),
                Unit(position: 3, unitId: 701),
                Unit(position: 4, unitId: 5801),
                Unit(position: 5, unitId: 6201)
            }
        ];
    }

    private static RecoveredExhibitionUnit Unit(int position, int unitId) =>
        new(position, unitId, Level: 1, UnitRank: 1);
}
