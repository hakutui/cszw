using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendRelationshipPolicyTests
{
    [Theory]
    [InlineData(1L, 2L)]
    [InlineData(2L, 1L)]
    public void RequestApproveReleaseWorksForEitherOrientation(long requester, long recipient)
    {
        var requested = Transition(Empty, requester, FriendRelationshipOperation.Apply);
        var approved = Transition(requested.Snapshot, recipient, FriendRelationshipOperation.Approve);
        var released = Transition(approved.Snapshot, requester, FriendRelationshipOperation.Release);

        AssertState(requested, FriendRelationshipTransitionStatus.Success, true, requester, false);
        AssertState(approved, FriendRelationshipTransitionStatus.Success, true, null, true);
        AssertState(released, FriendRelationshipTransitionStatus.Success, true, null, false);
    }

    [Theory]
    [InlineData(1L, 2L)]
    [InlineData(2L, 1L)]
    public void RequestCanBeCancelledOrRejectedByTheCorrectSide(long requester, long recipient)
    {
        var requested = Transition(Empty, requester, FriendRelationshipOperation.Apply).Snapshot;

        AssertState(
            Transition(requested, requester, FriendRelationshipOperation.Cancel),
            FriendRelationshipTransitionStatus.Success,
            true,
            null,
            false);
        AssertState(
            Transition(requested, recipient, FriendRelationshipOperation.Reject),
            FriendRelationshipTransitionStatus.Success,
            true,
            null,
            false);
    }

    [Theory]
    [InlineData(1L, 2L)]
    [InlineData(2L, 1L)]
    public void ReverseApplyReportsIncomingPendingAndWrongSidesDoNothing(long requester, long recipient)
    {
        var pending = Transition(Empty, requester, FriendRelationshipOperation.Apply).Snapshot;

        AssertUnchanged(
            pending,
            Transition(pending, recipient, FriendRelationshipOperation.Apply),
            FriendRelationshipTransitionStatus.IncomingRequestPending);
        AssertUnchanged(
            pending,
            Transition(pending, recipient, FriendRelationshipOperation.Cancel),
            FriendRelationshipTransitionStatus.Success);
        AssertUnchanged(
            pending,
            Transition(pending, requester, FriendRelationshipOperation.Reject),
            FriendRelationshipTransitionStatus.Success);
    }

    [Theory]
    [InlineData(1L)]
    [InlineData(2L)]
    public void ApproveWithoutAnIncomingRequestIsAStableFailure(long actor)
    {
        AssertUnchanged(
            Empty,
            Transition(Empty, actor, FriendRelationshipOperation.Approve),
            FriendRelationshipTransitionStatus.NoIncomingRequest);
    }

    [Theory]
    [InlineData(1L, 2L)]
    [InlineData(2L, 1L)]
    public void BlockingClearsPendingOrFriendshipAndUnblockingDoesNotRestore(long blocker, long other)
    {
        var pending = Transition(Empty, other, FriendRelationshipOperation.Apply).Snapshot;
        var blockedPending = Transition(pending, blocker, FriendRelationshipOperation.ToggleOwnBlock);
        var unblockedPending = Transition(blockedPending.Snapshot, blocker, FriendRelationshipOperation.ToggleOwnBlock);

        AssertState(blockedPending, FriendRelationshipTransitionStatus.Success, true, null, false);
        Assert.False(IsBlockedBy(blockedPending.Snapshot, other));
        AssertState(unblockedPending, FriendRelationshipTransitionStatus.Success, true, null, false);

        var friend = Transition(
            Transition(Empty, other, FriendRelationshipOperation.Apply).Snapshot,
            blocker,
            FriendRelationshipOperation.Approve).Snapshot;
        AssertState(
            Transition(friend, blocker, FriendRelationshipOperation.ToggleOwnBlock),
            FriendRelationshipTransitionStatus.Success,
            true,
            null,
            false);
    }

    [Theory]
    [InlineData(1L, 2L)]
    [InlineData(2L, 1L)]
    public void IndependentBlocksRemainIndependent(long firstActor, long secondActor)
    {
        var firstBlocked = Transition(Empty, firstActor, FriendRelationshipOperation.ToggleOwnBlock).Snapshot;
        var bothBlocked = Transition(firstBlocked, secondActor, FriendRelationshipOperation.ToggleOwnBlock).Snapshot;
        var firstUnblocked = Transition(bothBlocked, firstActor, FriendRelationshipOperation.ToggleOwnBlock);

        Assert.True(IsBlockedBy(bothBlocked, firstActor));
        Assert.True(IsBlockedBy(bothBlocked, secondActor));
        Assert.False(IsBlockedBy(firstUnblocked.Snapshot, firstActor));
        Assert.True(IsBlockedBy(firstUnblocked.Snapshot, secondActor));
    }

    [Theory]
    [InlineData((int)FriendRelationshipOperation.Apply)]
    [InlineData((int)FriendRelationshipOperation.Cancel)]
    [InlineData((int)FriendRelationshipOperation.Approve)]
    [InlineData((int)FriendRelationshipOperation.Reject)]
    [InlineData((int)FriendRelationshipOperation.Release)]
    public void DuplicateNonToggleOperationIsANoOp(int operationValue)
    {
        var operation = (FriendRelationshipOperation)operationValue;
        var first = Transition(Empty, 1, operation);
        var second = Transition(first.Snapshot, 1, operation);

        Assert.False(second.Changed);
        Assert.Same(first.Snapshot, second.Snapshot);
    }

    [Fact]
    public void InvalidStatesActorsAndOperationsThrowArgumentException()
    {
        var invalidStates = new[]
        {
            new FriendRelationshipSnapshot(0, 2, null, false, false, false),
            new FriendRelationshipSnapshot(1, 1, null, false, false, false),
            new FriendRelationshipSnapshot(2, 1, null, false, false, false),
            new FriendRelationshipSnapshot(1, 2, 3, false, false, false),
            new FriendRelationshipSnapshot(1, 2, 1, true, false, false),
            new FriendRelationshipSnapshot(1, 2, 1, false, true, false),
            new FriendRelationshipSnapshot(1, 2, null, true, true, false)
        };

        Assert.All(invalidStates, state => Assert.Throws<ArgumentException>(
            () => Transition(state, 1, FriendRelationshipOperation.Apply)));
        Assert.Throws<ArgumentException>(() => Transition(Empty, 3, FriendRelationshipOperation.Apply));
        Assert.Throws<ArgumentException>(() => Transition(
            Empty,
            1,
            (FriendRelationshipOperation)999));
    }

    [Fact]
    public void ExhaustiveSmallValidStatesFollowTheExpectedOutcomeTableAndPreserveInvariants()
    {
        foreach (var stateCase in StateCases)
        {
            foreach (var actor in new[] { 1L, 2L })
            {
                foreach (var operation in Enum.GetValues<FriendRelationshipOperation>())
                {
                    var before = stateCase.Snapshot;
                    var result = Transition(before, actor, operation);
                    var expected = Expected(stateCase.Kind, actor, operation);

                    Assert.Equal(expected.Status, result.Status);
                    Assert.Equal(expected.Changed, result.Changed);
                    Assert.Equal(SnapshotFor(expected.After), result.Snapshot);
                    AssertValid(result.Snapshot);
                    if (!result.Changed)
                    {
                        Assert.Same(before, result.Snapshot);
                    }
                    else
                    {
                        Assert.NotSame(before, result.Snapshot);
                    }
                }
            }
        }
    }

    private static readonly FriendRelationshipSnapshot Empty = new(1, 2, null, false, false, false);

    private static readonly StateCase[] StateCases =
    [
        new(RelationshipCase.Empty, Empty),
        new(RelationshipCase.LowRequest, Empty with { RequesterUserId = 1 }),
        new(RelationshipCase.HighRequest, Empty with { RequesterUserId = 2 }),
        new(RelationshipCase.Friend, Empty with { IsFriend = true }),
        new(RelationshipCase.LowBlocked, Empty with { LowUserBlocked = true }),
        new(RelationshipCase.HighBlocked, Empty with { HighUserBlocked = true }),
        new(RelationshipCase.BothBlocked, Empty with { LowUserBlocked = true, HighUserBlocked = true })
    ];

    private static FriendRelationshipTransitionResult Transition(
        FriendRelationshipSnapshot snapshot,
        long actor,
        FriendRelationshipOperation operation) =>
        FriendRelationshipPolicy.Apply(snapshot, actor, operation);

    private static void AssertState(
        FriendRelationshipTransitionResult result,
        FriendRelationshipTransitionStatus status,
        bool changed,
        long? requester,
        bool isFriend)
    {
        Assert.Equal(status, result.Status);
        Assert.Equal(changed, result.Changed);
        Assert.Equal(requester, result.Snapshot.RequesterUserId);
        Assert.Equal(isFriend, result.Snapshot.IsFriend);
    }

    private static void AssertUnchanged(
        FriendRelationshipSnapshot before,
        FriendRelationshipTransitionResult result,
        FriendRelationshipTransitionStatus status)
    {
        Assert.Equal(status, result.Status);
        Assert.False(result.Changed);
        Assert.Same(before, result.Snapshot);
    }

    private static bool IsBlockedBy(FriendRelationshipSnapshot snapshot, long actor) =>
        actor == snapshot.LowUserId ? snapshot.LowUserBlocked : snapshot.HighUserBlocked;

    private static void AssertValid(FriendRelationshipSnapshot snapshot)
    {
        Assert.True(snapshot.LowUserId > 0 && snapshot.LowUserId < snapshot.HighUserId);
        Assert.True(snapshot.RequesterUserId is null or 1 or 2);
        Assert.False(snapshot.IsFriend && snapshot.RequesterUserId is not null);
        Assert.False(
            (snapshot.LowUserBlocked || snapshot.HighUserBlocked) &&
            (snapshot.RequesterUserId is not null || snapshot.IsFriend));
    }

    private static FriendRelationshipSnapshot SnapshotFor(RelationshipCase stateCase) =>
        StateCases.Single(item => item.Kind == stateCase).Snapshot;

    private static ExpectedOutcome Expected(
        RelationshipCase state,
        long actor,
        FriendRelationshipOperation operation)
    {
        var isLowActor = actor == 1;
        var otherRequest = state == (isLowActor ? RelationshipCase.HighRequest : RelationshipCase.LowRequest);
        var ownRequest = state == (isLowActor ? RelationshipCase.LowRequest : RelationshipCase.HighRequest);
        var blocked = state is RelationshipCase.LowBlocked or RelationshipCase.HighBlocked or RelationshipCase.BothBlocked;
        var ownBlock = state == (isLowActor ? RelationshipCase.LowBlocked : RelationshipCase.HighBlocked) ||
            state == RelationshipCase.BothBlocked;

        return operation switch
        {
            FriendRelationshipOperation.Apply when blocked => new(FriendRelationshipTransitionStatus.Blocked, false, state),
            FriendRelationshipOperation.Apply when state == RelationshipCase.Friend || ownRequest => new(FriendRelationshipTransitionStatus.Success, false, state),
            FriendRelationshipOperation.Apply when otherRequest => new(FriendRelationshipTransitionStatus.IncomingRequestPending, false, state),
            FriendRelationshipOperation.Apply => new(FriendRelationshipTransitionStatus.Success, true, isLowActor ? RelationshipCase.LowRequest : RelationshipCase.HighRequest),

            FriendRelationshipOperation.Cancel when ownRequest => new(FriendRelationshipTransitionStatus.Success, true, RelationshipCase.Empty),
            FriendRelationshipOperation.Cancel => new(FriendRelationshipTransitionStatus.Success, false, state),

            FriendRelationshipOperation.Approve when blocked => new(FriendRelationshipTransitionStatus.Blocked, false, state),
            FriendRelationshipOperation.Approve when state == RelationshipCase.Friend => new(FriendRelationshipTransitionStatus.Success, false, state),
            FriendRelationshipOperation.Approve when otherRequest => new(FriendRelationshipTransitionStatus.Success, true, RelationshipCase.Friend),
            FriendRelationshipOperation.Approve => new(FriendRelationshipTransitionStatus.NoIncomingRequest, false, state),

            FriendRelationshipOperation.Reject when otherRequest => new(FriendRelationshipTransitionStatus.Success, true, RelationshipCase.Empty),
            FriendRelationshipOperation.Reject => new(FriendRelationshipTransitionStatus.Success, false, state),

            FriendRelationshipOperation.Release when state == RelationshipCase.Friend => new(FriendRelationshipTransitionStatus.Success, true, RelationshipCase.Empty),
            FriendRelationshipOperation.Release => new(FriendRelationshipTransitionStatus.Success, false, state),

            FriendRelationshipOperation.ToggleOwnBlock when ownBlock => new(
                FriendRelationshipTransitionStatus.Success,
                true,
                state == RelationshipCase.BothBlocked
                    ? (isLowActor ? RelationshipCase.HighBlocked : RelationshipCase.LowBlocked)
                    : RelationshipCase.Empty),
            FriendRelationshipOperation.ToggleOwnBlock => new(
                FriendRelationshipTransitionStatus.Success,
                true,
                blocked
                    ? RelationshipCase.BothBlocked
                    : (isLowActor ? RelationshipCase.LowBlocked : RelationshipCase.HighBlocked)),
            _ => throw new InvalidOperationException("Expected outcome table is incomplete.")
        };
    }

    private enum RelationshipCase
    {
        Empty,
        LowRequest,
        HighRequest,
        Friend,
        LowBlocked,
        HighBlocked,
        BothBlocked
    }

    private sealed record StateCase(RelationshipCase Kind, FriendRelationshipSnapshot Snapshot);

    private sealed record ExpectedOutcome(
        FriendRelationshipTransitionStatus Status,
        bool Changed,
        RelationshipCase After);
}
