namespace LostFlag.Server.Storage;

internal enum FriendRelationshipOperation
{
    Apply,
    Cancel,
    Approve,
    Reject,
    Release,
    ToggleOwnBlock
}

internal enum FriendRelationshipTransitionStatus
{
    Success,
    Blocked,
    IncomingRequestPending,
    NoIncomingRequest
}

internal sealed record FriendRelationshipSnapshot(
    long LowUserId,
    long HighUserId,
    long? RequesterUserId,
    bool IsFriend,
    bool LowUserBlocked,
    bool HighUserBlocked);

internal sealed record FriendRelationshipTransitionResult(
    FriendRelationshipTransitionStatus Status,
    bool Changed,
    FriendRelationshipSnapshot Snapshot);

internal static class FriendRelationshipPolicy
{
    public const string Revision = "friend-relationships-local/v1";

    public static FriendRelationshipTransitionResult Apply(
        FriendRelationshipSnapshot snapshot,
        long actorUserId,
        FriendRelationshipOperation operation)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateSnapshot(snapshot);
        ValidateActor(snapshot, actorUserId);

        if (!Enum.IsDefined(operation))
        {
            throw new ArgumentException("The relationship operation is not supported.", nameof(operation));
        }

        return operation switch
        {
            FriendRelationshipOperation.Apply => ApplyRequest(snapshot, actorUserId),
            FriendRelationshipOperation.Cancel => CancelRequest(snapshot, actorUserId),
            FriendRelationshipOperation.Approve => ApproveRequest(snapshot, actorUserId),
            FriendRelationshipOperation.Reject => RejectRequest(snapshot, actorUserId),
            FriendRelationshipOperation.Release => ReleaseFriendship(snapshot),
            FriendRelationshipOperation.ToggleOwnBlock => ToggleOwnBlock(snapshot, actorUserId),
            _ => throw new ArgumentException("The relationship operation is not supported.", nameof(operation))
        };
    }

    private static FriendRelationshipTransitionResult ApplyRequest(
        FriendRelationshipSnapshot snapshot,
        long actorUserId)
    {
        if (HasBlock(snapshot))
        {
            return Unchanged(FriendRelationshipTransitionStatus.Blocked, snapshot);
        }

        if (snapshot.IsFriend || snapshot.RequesterUserId == actorUserId)
        {
            return Unchanged(FriendRelationshipTransitionStatus.Success, snapshot);
        }

        if (snapshot.RequesterUserId is not null)
        {
            return Unchanged(FriendRelationshipTransitionStatus.IncomingRequestPending, snapshot);
        }

        return Changed(
            FriendRelationshipTransitionStatus.Success,
            snapshot with { RequesterUserId = actorUserId });
    }

    private static FriendRelationshipTransitionResult CancelRequest(
        FriendRelationshipSnapshot snapshot,
        long actorUserId) =>
        snapshot.RequesterUserId == actorUserId
            ? Changed(FriendRelationshipTransitionStatus.Success, snapshot with { RequesterUserId = null })
            : Unchanged(FriendRelationshipTransitionStatus.Success, snapshot);

    private static FriendRelationshipTransitionResult ApproveRequest(
        FriendRelationshipSnapshot snapshot,
        long actorUserId)
    {
        if (HasBlock(snapshot))
        {
            return Unchanged(FriendRelationshipTransitionStatus.Blocked, snapshot);
        }

        if (snapshot.IsFriend)
        {
            return Unchanged(FriendRelationshipTransitionStatus.Success, snapshot);
        }

        return snapshot.RequesterUserId == OtherUserId(snapshot, actorUserId)
            ? Changed(
                FriendRelationshipTransitionStatus.Success,
                snapshot with { RequesterUserId = null, IsFriend = true })
            : Unchanged(FriendRelationshipTransitionStatus.NoIncomingRequest, snapshot);
    }

    private static FriendRelationshipTransitionResult RejectRequest(
        FriendRelationshipSnapshot snapshot,
        long actorUserId) =>
        snapshot.RequesterUserId == OtherUserId(snapshot, actorUserId)
            ? Changed(FriendRelationshipTransitionStatus.Success, snapshot with { RequesterUserId = null })
            : Unchanged(FriendRelationshipTransitionStatus.Success, snapshot);

    private static FriendRelationshipTransitionResult ReleaseFriendship(
        FriendRelationshipSnapshot snapshot) =>
        snapshot.IsFriend
            ? Changed(FriendRelationshipTransitionStatus.Success, snapshot with { IsFriend = false })
            : Unchanged(FriendRelationshipTransitionStatus.Success, snapshot);

    private static FriendRelationshipTransitionResult ToggleOwnBlock(
        FriendRelationshipSnapshot snapshot,
        long actorUserId)
    {
        var wasBlocked = actorUserId == snapshot.LowUserId
            ? snapshot.LowUserBlocked
            : snapshot.HighUserBlocked;
        var after = actorUserId == snapshot.LowUserId
            ? snapshot with
            {
                LowUserBlocked = !wasBlocked,
                RequesterUserId = wasBlocked ? snapshot.RequesterUserId : null,
                IsFriend = wasBlocked ? snapshot.IsFriend : false
            }
            : snapshot with
            {
                HighUserBlocked = !wasBlocked,
                RequesterUserId = wasBlocked ? snapshot.RequesterUserId : null,
                IsFriend = wasBlocked ? snapshot.IsFriend : false
            };
        return Changed(FriendRelationshipTransitionStatus.Success, after);
    }

    private static bool HasBlock(FriendRelationshipSnapshot snapshot) =>
        snapshot.LowUserBlocked || snapshot.HighUserBlocked;

    private static long OtherUserId(FriendRelationshipSnapshot snapshot, long actorUserId) =>
        actorUserId == snapshot.LowUserId ? snapshot.HighUserId : snapshot.LowUserId;

    private static FriendRelationshipTransitionResult Changed(
        FriendRelationshipTransitionStatus status,
        FriendRelationshipSnapshot snapshot) =>
        new(status, Changed: true, Snapshot: snapshot);

    private static FriendRelationshipTransitionResult Unchanged(
        FriendRelationshipTransitionStatus status,
        FriendRelationshipSnapshot snapshot) =>
        new(status, Changed: false, Snapshot: snapshot);

    private static void ValidateSnapshot(FriendRelationshipSnapshot snapshot)
    {
        if (snapshot.LowUserId <= 0 ||
            snapshot.HighUserId <= 0 ||
            snapshot.LowUserId >= snapshot.HighUserId)
        {
            throw new ArgumentException("Relationship user IDs must be positive and canonical.", nameof(snapshot));
        }

        if (snapshot.RequesterUserId is not null &&
            snapshot.RequesterUserId != snapshot.LowUserId &&
            snapshot.RequesterUserId != snapshot.HighUserId)
        {
            throw new ArgumentException("The requester must belong to the relationship pair.", nameof(snapshot));
        }

        if (snapshot.IsFriend && snapshot.RequesterUserId is not null)
        {
            throw new ArgumentException("A relationship cannot be both pending and accepted.", nameof(snapshot));
        }

        if (HasBlock(snapshot) && (snapshot.RequesterUserId is not null || snapshot.IsFriend))
        {
            throw new ArgumentException("A blocked relationship cannot be pending or accepted.", nameof(snapshot));
        }
    }

    private static void ValidateActor(FriendRelationshipSnapshot snapshot, long actorUserId)
    {
        if (actorUserId != snapshot.LowUserId && actorUserId != snapshot.HighUserId)
        {
            throw new ArgumentException("The actor must belong to the relationship pair.", nameof(actorUserId));
        }
    }
}
