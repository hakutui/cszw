using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionFiveSlotPolicyTests
{
    [Theory]
    [InlineData(0, 5, true)] [InlineData(4, 1, true)]
    [InlineData(4, 2, false)] [InlineData(5, 1, false)]
    [InlineData(6, 1, false)] [InlineData(7, 1, false)]
    public void NewDispatchCountsRunningAndUnclaimedButNotQueuedOrClaimed(int count, int additional, bool allowed)
    {
        var active = Enumerable.Range(1, count).Select(i => State(i,
            i % 2 == 0 ? ExpeditionLifecycleStatus.Running : ExpeditionLifecycleStatus.Claimable));
        var states = active.Concat([State(20, ExpeditionLifecycleStatus.Before),
            State(21, ExpeditionLifecycleStatus.Claimed), State(22, ExpeditionLifecycleStatus.Discarded)]).ToArray();
        Assert.Equal(5, ExpeditionOptions.PermanentRequestSlotCount);
        if (allowed) ExpeditionDiscardPolicy.RequireDispatchCapacity(states, additional);
        else Assert.Equal("expedition_capacity_reached", Assert.Throws<ExpeditionStateException>(() =>
            ExpeditionDiscardPolicy.RequireDispatchCapacity(states, additional)).Code);
    }

    [Theory]
    [InlineData(0, 5)] [InlineData(4, 5)] [InlineData(5, 5)] [InlineData(6, 6)] [InlineData(7, 7)]
    public void ViewShrinksToFiveWithoutTruncatingLegacyTrips(int occupied, int expected)
    {
        var active = Enumerable.Range(1, occupied).Select(i => State(i, ExpeditionLifecycleStatus.Running)).ToArray();
        var queued = Enumerable.Range(20, 12).Select(i => State(i, ExpeditionLifecycleStatus.Before)).ToArray();
        var states = active.Concat(queued).ToArray();
        var reserve = ExpeditionDiscardPolicy.ReservePermanentSlot(999, states);
        var projection = ExpeditionDiscardPolicy.ForNativeProjection(states, reserve);
        Assert.Equal(expected, ExpeditionDiscardPolicy.NativeSlotCapacity(states));
        Assert.Equal(expected - (reserve ? 1 : 0), projection.Count);
        Assert.All(active, state => Assert.Contains(projection, row => row.AuthId == state.AuthId));
        Assert.Equal(Enumerable.Range(reserve ? 2 : 1, projection.Count), projection.Select(row => row.Position));
        Assert.Equal(12, queued.Length);
        Assert.All(queued, state => Assert.Equal(ExpeditionLifecycleStatus.Before, state.Status));
    }

    [Fact]
    public void SevenClaimResultRowsAndHighDeckIdsRemainCompatible()
    {
        var rows = Enumerable.Range(1, 7).Select(i => State(i, ExpeditionLifecycleStatus.Claimed)).ToArray();
        Assert.Equal(7, ExpeditionDiscardPolicy.ForNativeProjection(rows, false).Count);
        var body = new System.Text.Json.Nodes.JsonObject
        {
            ["accept_info"] = new System.Text.Json.Nodes.JsonArray(Enumerable.Range(1, 7).Select(i =>
                new System.Text.Json.Nodes.JsonObject { ["auth_id"] = i, ["deck_id"] = i }).ToArray()),
            ["decks"] = new System.Text.Json.Nodes.JsonArray()
        };
        // Old seven-member receipts must parse before the store checks replay.
        Assert.Equal(7, ExpeditionBatchAcceptPolicy.Parse(body).Selections.Count);
    }

    private static ExpeditionRequestState State(int id, ExpeditionLifecycleStatus status) => new(
        999, 1000 + id, Guid.NewGuid(), "expedition-permanent/v1", null, status, id, 0, 1,
        id <= 7 ? id : 0, 0, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow.AddHours(3), 10800, 0, false, "[]", null, null, null);
}
