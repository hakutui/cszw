using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionDiscardPolicyTests
{
    [Theory]
    [InlineData(30)]
    [InlineData(50)]
    [InlineData(60)]
    public void OnlyBeforeDrawingCanBeDiscarded(int status) =>
        Assert.Equal("expedition_discard_not_before", Assert.Throws<ExpeditionStateException>(() =>
            ExpeditionDiscardPolicy.Apply(State(200, 2) with { Status = (ExpeditionLifecycleStatus)status }, Command(200))).Code);

    [Fact]
    public void ProjectionUsesRealDiscardedSlotButCurrentRequestWinsAfterReuse()
    {
        var dead = State(200, 2) with { Status = ExpeditionLifecycleStatus.Discarded };
        Assert.Equal(ExpeditionLifecycleStatus.Discarded, Assert.Single(ExpeditionDiscardPolicy.ForProjection([dead])).Status);
        Assert.Equal(100, Assert.Single(ExpeditionDiscardPolicy.ForProjection([dead, State(100, 2)])).AuthId);
        var slots = new HashSet<int> { 1, 3, 5 };
        Assert.Equal(2, ExpeditionDiscardPolicy.TakeFreePosition(slots));
        Assert.Equal(4, ExpeditionDiscardPolicy.TakeFreePosition(slots));
        Assert.Equal(6, ExpeditionDiscardPolicy.TakeFreePosition(slots));
    }

    [Fact]
    public void DiscardedStateCannotBeReusedOrAccelerated()
    {
        var discarded = ExpeditionDiscardPolicy.Apply(State(200, 2), Command(200));
        Assert.Equal("expedition_discarded", Assert.Throws<ExpeditionStateException>(() =>
            ExpeditionDiscardPolicy.RequireNotDiscarded(discarded)).Code);
        Assert.Equal("expedition_discarded", Assert.Throws<ExpeditionStateException>(() =>
            ExpeditionItemUsePolicy.Apply(discarded, 1, DateTimeOffset.UtcNow)).Code);
    }

    [Fact]
    public async Task MemoryDiscardIsAtomicReplayableAndNeverGrantsAssets()
    {
        var store = new InMemoryBattleSettlementStore();
        var command = Command(100) with { AllowPermanentOffer = true };
        var before = await store.GetAssetsAsync(100, CancellationToken.None);
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await store.DiscardAsync(command with
        { ResponseFactory = _ => throw new InvalidOperationException("response failure") }, CancellationToken.None));
        Assert.Empty(await store.ListAsync(100, DateTimeOffset.UtcNow, CancellationToken.None));
        var first = await store.DiscardAsync(command, CancellationToken.None);
        Assert.Equal(first, await store.DiscardAsync(command with { OperationId = "next-key" }, CancellationToken.None));
        Assert.Equal(ExpeditionLifecycleStatus.Discarded, Assert.Single(await store.ListAsync(100, DateTimeOffset.UtcNow, CancellationToken.None)).Status);
        Assert.Equal(before, await store.GetAssetsAsync(100, CancellationToken.None));
        await Assert.ThrowsAsync<ExpeditionStateException>(async () => await store.AcceptAsync(
            new(100, 100, 1, "[]", "accept", "v1", DateTimeOffset.UtcNow), CancellationToken.None));
        await Assert.ThrowsAsync<ExpeditionStateException>(async () => await store.FinishAsync(
            new(100, 100, "finish", "v1", DateTimeOffset.UtcNow, _ => "{}"), CancellationToken.None));
    }

    [Fact]
    public void SyntheticPermanentIsOnlyCreatedWhenVisibleAndCannotTargetAnotherPlayer()
    {
        Assert.Throws<ExpeditionStateException>(() => ExpeditionDiscardPolicy.Apply(null, Command(100)));
        Assert.Throws<ExpeditionStateException>(() => ExpeditionDiscardPolicy.Apply(State(200, 2) with { UserId = 101 }, Command(200)));
        var discarded = ExpeditionDiscardPolicy.Apply(null, Command(100) with { AllowPermanentOffer = true });
        Assert.Equal(ExpeditionLifecycleStatus.Discarded, discarded.Status);
        Assert.Equal(0, discarded.DeckId);
        Assert.Null(discarded.RewardRevision);
        Assert.Null(discarded.FinishResponseJson);
        Assert.Equal("[]", discarded.DeckJson);
    }

    private static ExpeditionDiscardCommand Command(long auth) => new(100, auth, false, DateTimeOffset.UtcNow, null, _ => "{}");

    [Fact]
    public void OverflowProjectionKeepsSettlementAndActiveRowsAndPreservesStoragePositions()
    {
        var queued = Enumerable.Range(2, 76).Select(position => State(1000 + position, position)).ToArray();
        var running = State(500, 70) with { Status = ExpeditionLifecycleStatus.Running };
        var completed = State(501, 71) with { Status = ExpeditionLifecycleStatus.Claimed };
        var projected = ExpeditionDiscardPolicy.ForNativeProjection(
            queued.Where(state => state.Position is not (70 or 71)).Concat([running, completed]), true);
        Assert.Equal(4, projected.Count);
        Assert.Equal(4, projected.Select(state => state.Position).Distinct().Count());
        Assert.All(projected, state => Assert.InRange(state.Position, 2, 5));
        Assert.Contains(projected, state => state.AuthId == running.AuthId);
        Assert.Contains(projected, state => state.AuthId == completed.AuthId);
        Assert.Equal(70, running.Position);
        Assert.Equal(71, completed.Position);
        Assert.Equal(77, queued[^1].Position);
    }

    [Fact]
    public void SevenSettledOrActiveRowsDoNotReserveASyntheticPermanentSlot()
    {
        var states = Enumerable.Range(2, 7).Select(position => State(1000 + position, position) with
        {
            Status = position == 8 ? ExpeditionLifecycleStatus.Claimed : ExpeditionLifecycleStatus.Running
        }).ToArray();
        Assert.False(ExpeditionDiscardPolicy.ReservePermanentSlot(100, states));
        var projected = ExpeditionDiscardPolicy.ForNativeProjection(states, false);
        Assert.Equal(7, projected.Count);
        Assert.Equal(Enumerable.Range(1, 7), projected.Select(state => state.Position));
        Assert.Equal(states.Select(state => state.AuthId).Order(), projected.Select(state => state.AuthId).Order());
    }

    private static ExpeditionRequestState State(long auth, int position) => new(100, auth, Guid.NewGuid(), "v1", null,
        ExpeditionLifecycleStatus.Before, position, 0, 1, 0, 0, DateTimeOffset.UtcNow,
        DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(3), 10800, 0, false, "[]", null, null, null);
}
