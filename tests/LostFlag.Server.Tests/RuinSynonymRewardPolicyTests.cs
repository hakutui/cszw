using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinSynonymRewardPolicyTests
{
    [Fact]
    public void PositiveCombinedTitleCopiesAddMatchingUnlockItemsAndPreserveOriginalMutations()
    {
        PlayerAssetMutation[] grants =
        [
            new(2602, 11001, 2), new(2602, 11001, 3), new(2602, 11002, 4),
            new(2602, 11003, -10), new(2602, 11004, 0),
            new(2601, 11005, 7), new(2201, 21000001, 5), new(2201, 40020001, 6)
        ];
        var before = grants.ToArray();

        var expanded = RuinSynonymRewardPolicy.WithSlotUnlockItems(grants);

        Assert.Equal(before, grants);
        Assert.Equal(before, expanded.Take(before.Length));
        Assert.Equal(before.Length + 1, expanded.Count);
        Assert.Equal(new PlayerAssetMutation(2201, 21000001, 9), expanded[^1]);
    }

    [Fact]
    public void BareTitlesAndNonPositiveCombinedTitlesDoNotAddUnlockItems()
    {
        PlayerAssetMutation[] grants =
        [new(2601, 11001, 2), new(2602, 11002, 0), new(2602, 11003, -1), new(2201, 21000001, 3)];

        Assert.Equal(grants, RuinSynonymRewardPolicy.WithSlotUnlockItems(grants));
        Assert.Empty(RuinSynonymRewardPolicy.WithSlotUnlockItems([]));
    }
}
