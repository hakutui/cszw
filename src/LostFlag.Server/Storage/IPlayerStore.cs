namespace LostFlag.Server.Storage;

public interface IPlayerStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<PlayerRecord> GetOrCreatePendingAsync(
        string deviceUuid,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> GetByDeviceUuidAsync(
        string deviceUuid,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> GetByUserIdAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<string?> GetUserNameAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> GetAuthorizedAsync(
        long userId,
        string accessToken,
        string sessionId,
        bool requireSessionId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> MarkCreatedAsync(
        long userId,
        string accessToken,
        CancellationToken cancellationToken);

    Task<PlayerRecord> LoginAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> RevokeGameSessionAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> AdvanceIntroductionCheckpointAsync(
        long userId,
        string accessToken,
        int checkpoint,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetUserNameAsync(
        long userId,
        string accessToken,
        string sessionId,
        string userName,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetUserCommentAsync(
        long userId,
        string accessToken,
        string sessionId,
        string userComment,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetProfileSettingAsync(
        long userId,
        string accessToken,
        string sessionId,
        PlayerProfileSettingRecord profileSetting,
        CancellationToken cancellationToken,
        int clientVersion = 0);

    Task<TutorialGachaCompletion> CompleteTutorialGachaAsync(
        long userId,
        string accessToken,
        string sessionId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> ReplaceCheckedFunctionIdsAsync(
        long userId,
        string accessToken,
        string sessionId,
        IReadOnlyCollection<int> functionIds,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetFavoriteUnitAsync(
        long userId,
        string accessToken,
        string sessionId,
        int unitId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetUnitViewPromotionAsync(
        long userId,
        string accessToken,
        string sessionId,
        int unitId,
        bool isViewPromotion,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetHomeBackgroundAsync(
        long userId,
        string accessToken,
        string sessionId,
        int itemId,
        CancellationToken cancellationToken);

    Task<PlayerRecord?> SetHomeBgmAsync(
        long userId,
        string accessToken,
        string sessionId,
        int itemId,
        CancellationToken cancellationToken);

    // Replace only the supplied deck IDs atomically. Omitted decks are preserved;
    // an explicit deck with no positions clears that deck, and an empty list is a no-op.
    Task<PlayerRecord?> ReplaceNormalDecksAsync(
        long userId,
        string accessToken,
        string sessionId,
        IReadOnlyList<PlayerDeckRecord> decks,
        CancellationToken cancellationToken);
}
