namespace LostFlag.Server.Storage;

internal sealed record FriendNiceRules(int DailyTargetLimit, int HistoryLimit)
{
    public const string Revision = "friend-nice-local/v1";
    public static FriendNiceRules Default { get; } = new(100, 100);
}

internal sealed record FriendNiceCommand(
    FriendSession Session, long TargetUserId, string OperationId,
    string RequestFingerprint, DateTimeOffset RequestedAtUtc);

internal sealed record FriendNiceHistoryEntry(FriendPublicUser Sender, DateTimeOffset ReceivedAtUtc);

internal sealed record FriendNiceHistorySnapshot(
    long ReceivedCount, int FriendCount, int IncomingRequestCount,
    IReadOnlyList<FriendNiceHistoryEntry> Entries);

internal interface IFriendNiceStore
{
    // Null means invalid current session, not an empty history/sent list.
    Task<IReadOnlyList<long>?> ReadSentNiceAsync(
        FriendSession session, DateTimeOffset nowUtc, CancellationToken cancellationToken);
    Task<FriendNiceHistorySnapshot?> ReadNiceHistoryAsync(
        FriendSession session, CancellationToken cancellationToken);
    Task<FriendSocialResult> SendNiceAsync(
        FriendNiceCommand command, Func<IReadOnlyList<long>, string> responseFactory,
        CancellationToken cancellationToken);
}
