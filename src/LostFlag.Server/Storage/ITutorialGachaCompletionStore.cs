namespace LostFlag.Server.Storage;

public sealed record TutorialGachaCompletionRequest(
    long UserId,
    string AccessToken,
    string SessionId,
    string DeviceUuid,
    string RewardRevision,
    DateTimeOffset RequestedAtUtc);

public interface ITutorialGachaCompletionStore
{
    Task InitializeAsync(CancellationToken cancellationToken);

    Task<TutorialGachaRewardCompletion> CompleteAsync(
        TutorialGachaCompletionRequest request,
        CancellationToken cancellationToken);
}
