using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionDrawingSelectionPolicyTests
{
    public static IEnumerable<object[]> MasterDrawings()
    {
        yield return new object[] { 13000001L, new[] { 1, 2, 3, 4, 5, 6 }, new[] { 30, 30, 20, 20, 10, 10 } };
        yield return new object[] { 13000002L, new[] { 9, 10, 11, 12, 7, 8 }, new[] { 30, 30, 20, 20, 10, 10 } };
        yield return new object[] { 13000003L, new[] { 17, 18, 13, 14, 15, 16, 19, 20, 21, 22, 23, 24 }, new[] { 35, 35, 20, 20, 10, 10, 60, 60, 40, 40, 20, 20 } };
        yield return new object[] { 13000029L, new[] { 25, 26, 27, 28 }, new[] { 1, 1, 1, 1 } };
        yield return new object[] { 13000007L, new[] { 50010, 50011, 50012 }, new[] { 1, 1, 1 } };
        yield return new object[] { 13000008L, new[] { 50013, 50014, 50015 }, new[] { 1, 1, 1 } };
        yield return new object[] { 13000009L, new[] { 50016, 50017, 50018 }, new[] { 1, 1, 1 } };
    }

    [Theory]
    [MemberData(nameof(MasterDrawings))]
    public void EveryTicketAndCumulativeBoundaryMatchesMaster(long itemId, int[] requests, int[] weights)
    {
        Assert.Equal(requests, OrdinaryBattleDropSnapshotPolicy.GetExpeditionRequests(itemId));
        Assert.Equal(weights, ExpeditionDrawingSelectionPolicy.GetWeights(itemId));
        var offset = 0;
        var total = weights.Sum();
        for (var index = 0; index < requests.Length; index++)
        {
            // Exhaust the finite ticket domain, including both sides of every boundary.
            for (var ticket = offset; ticket < offset + weights[index]; ticket++)
            {
                var value = ticket;
                Assert.Equal(requests[index], ExpeditionDrawingSelectionPolicy.SelectRequest(itemId, upper =>
                {
                    Assert.Equal(total, upper);
                    return value;
                }));
            }
            offset += weights[index];
        }
        Assert.Equal(total, offset);
        Assert.Throws<InvalidOperationException>(() => ExpeditionDrawingSelectionPolicy.SelectRequest(itemId, _ => -1));
        Assert.Throws<InvalidOperationException>(() => ExpeditionDrawingSelectionPolicy.SelectRequest(itemId, upper => upper));
    }

    [Fact]
    public void UnknownDrawingIsRejectedBeforeRandomIsCalled()
    {
        Assert.Throws<InvalidOperationException>(() => ExpeditionDrawingSelectionPolicy.SelectRequest(0, _ =>
            throw new Xunit.Sdk.XunitException("Unknown drawing must not consume randomness.")));
    }
}
