using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PermanentExpeditionDropsTests
{
    [Theory]
    [InlineData(1, 1, 1)] [InlineData(1, 2, 2)]
    [InlineData(1, 3, 2)] [InlineData(1, 4, 3)]
    [InlineData(20, 1, 1)] [InlineData(20, 2, 2)]
    [InlineData(20, 3, 2)] [InlineData(20, 4, 3)]
    public void NativeRatingControlsPickCountIncludingGood(int request, int rating, int count)
    {
        var calls = 0;
        var rewards = PermanentExpeditionDrops.Roll(request, rating, n => { calls++; return 0; });
        Assert.Equal(count, rewards.Count);
        Assert.Equal(count, calls);
    }

    [Fact]
    public void EveryPositiveWeightBoundaryMatchesIndependentNativeBox3()
    {
        // Native Master56002 box3: enumerate every ticket, including boundaries.
        var expected = new (int Type, long Id, int Amount, int Weight)[]
        {
            (2201,4000101,2,30),(2201,4000201,2,30),(2201,4000301,2,30),(2201,4000401,2,30),(2201,4000501,2,30),(2201,4000601,2,30),(2201,4000701,2,45),(2201,4001102,1,100),(2201,4001202,1,100),(2201,4001302,1,100),(2201,4001402,1,100),(2201,4001502,1,100),(2501,13001,1,10),(2501,23001,1,10),(2501,22001,1,40),(2501,32001,1,40),(2202,13000003,1,11)
        };
        Assert.NotEmpty(expected);
        var ticket = 0;
        foreach (var row in expected)
            for (var i = 0; i < row.Weight; i++, ticket++)
            {
                var chosenTicket = ticket;
                var actual = Assert.Single(PermanentExpeditionDrops.Roll(20, 1, n => chosenTicket));
                Assert.Equal((row.Type, row.Id, row.Amount), (actual.AnyType, actual.AnyId, actual.Amount));
            }
    }

    [Fact]
    public void AllSupportedRequestsAndRatingsResolveOnlySupportedAssetsOrDrawings()
    {
        for (var request = 1; request <= 28; request++)
        for (var rating = 1; rating <= 4; rating++)
        {
            var first = PermanentExpeditionDrops.Roll(request, rating, n => 0);
            var last = PermanentExpeditionDrops.Roll(request, rating, n => n - 1);
            // Four-star ratings1/2 also have nonzero picks alongside explicit zero rows.
            Assert.NotEmpty(first);
            Assert.Equal(first.Count, last.Count);
            Assert.All(first.Concat(last), reward => Assert.True(reward.AnyType == 2202
                || PlayerAssetPolicy.IsSupported(reward.AnyType, reward.AnyId)));
        }
    }

    [Theory]
    [InlineData(-1)] [InlineData(1000000)]
    public void OutOfRangeRandomValuesFailClosed(int value) =>
        Assert.Throws<InvalidOperationException>(() => PermanentExpeditionDrops.Roll(20, 1, _ => value));
}
