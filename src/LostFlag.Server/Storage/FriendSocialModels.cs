namespace LostFlag.Server.Storage;

internal sealed record FriendSession(long UserId, string AccessToken, string SessionId, string DeviceUuid);

internal sealed record FriendSocialLimits(
    int MaxFriends, int MaxOutgoingRequests, int MaxIncomingRequests, int MaxBlacklisted,
    int RecommendationLimit)
{
    // Explicit local operating limits; the original numeric Master values are unavailable.
    public const string Revision = "friend-social-limits-local/v1";
    public static FriendSocialLimits Default { get; } = new(100, 30, 30, 100, 20);
}

internal sealed record FriendPublicUser(
    long UserId, string UserName, string FriendCode, int UserRank, int FavoriteUnitId,
    bool IsViewPromotion, DateTimeOffset? LastLoginAt, int FriendCount, int IncomingRequestCount,
    int ProfileSettings, int FriendRequestSettings, int FriendStatus);

internal sealed record FriendListSnapshot(
    IReadOnlyList<FriendPublicUser> Friends, IReadOnlyList<FriendPublicUser> Outgoing,
    IReadOnlyList<FriendPublicUser> Incoming, IReadOnlyList<FriendPublicUser> Blacklist);

internal sealed record FriendDirectoryResult(bool Authorized, IReadOnlyList<FriendPublicUser> Users);

internal enum FriendSocialStatus
{
    Completed, Replayed, Unauthorized, TargetNotFound, Conflict, Blocked,
    IncomingRequestPending, NoIncomingRequest, LimitExceeded, RequestDisabled
}

internal sealed record FriendSocialResult(FriendSocialStatus Status, string? ResponseJson = null);

internal sealed record FriendMutationCommand(
    FriendSession Session, long TargetUserId, FriendRelationshipOperation Operation,
    int RequestType, string Route, string OperationId, string RequestFingerprint,
    DateTimeOffset RequestedAtUtc);

internal sealed record FriendSettingsCommand(
    FriendSession Session, int ProfileSettings, int FriendRequestSettings,
    string OperationId, string RequestFingerprint, DateTimeOffset RequestedAtUtc);

internal interface IFriendSocialStore
{
    Task<FriendPublicUser?> ReadSelfAsync(FriendSession session, CancellationToken cancellationToken);
    // Null/Authorized=false means an invalid current session, not an empty social list.
    Task<FriendListSnapshot?> ReadListAsync(FriendSession session, CancellationToken cancellationToken);
    // Null friendCode requests recommendations; otherwise an exact stable friend-code lookup.
    Task<FriendDirectoryResult> FindAsync(FriendSession session, string? friendCode, CancellationToken cancellationToken);
    Task<FriendSocialResult> MutateAsync(
        FriendMutationCommand command, Func<FriendListSnapshot, string> responseFactory,
        CancellationToken cancellationToken);
    Task<FriendSocialResult> ConfigureAsync(
        FriendSettingsCommand command, Func<FriendPublicUser, string> responseFactory,
        CancellationToken cancellationToken);
    Task<bool> CanReadProfileAsync(FriendSession session, long targetUserId, CancellationToken cancellationToken);
}
