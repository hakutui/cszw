namespace LostFlag.Server.Storage;

public enum StoryExhibitionBattleState
{
    Pending,
    Victory
}

public sealed record StoryExhibitionBattleAttempt(
    StoryExhibitionBattleState State,
    string SessionFingerprint,
    IReadOnlyList<StoryExhibitionDeckPosition> Deck,
    string StartRequestFingerprint,
    string? FinishRequestFingerprint,
    string? StoredResponseJson,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset? FinishedAtUtc);

public sealed record StoryExhibitionBattleRecord(
    long UserId,
    int EpisodeId,
    int ExhibitionStageId,
    bool HasVictory,
    DateTimeOffset? FirstVictoryAtUtc,
    StoryExhibitionBattleAttempt CurrentAttempt);

public sealed record StoryExhibitionDeckPosition(int Position, int UnitId);

public enum StoryExhibitionBattleStartStatus
{
    Started,
    Replayed
}

public sealed record StoryExhibitionBattleStartResult(
    StoryExhibitionBattleStartStatus Status,
    StoryExhibitionBattleRecord Record);

public enum StoryExhibitionBattleFinishStatus
{
    Victory,
    Replayed,
    AlreadyFinished,
    Missing
}

public sealed record StoryExhibitionBattleFinishResult(
    StoryExhibitionBattleFinishStatus Status,
    StoryExhibitionBattleRecord? Record,
    string? StoredResponseJson);

public interface IStoryExhibitionBattleStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<StoryExhibitionBattleRecord?> GetAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        CancellationToken cancellationToken);

    Task<StoryExhibitionBattleRecord?> GetCurrentAsync(
        long userId,
        string sessionId,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken);

    Task<bool> HasVictoryAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        CancellationToken cancellationToken);

    Task<StoryExhibitionBattleStartResult> StartAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        string sessionId,
        IReadOnlyList<StoryExhibitionDeckPosition> deck,
        string requestFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken);

    Task<StoryExhibitionBattleFinishResult> FinishVictoryAsync(
        long userId,
        int episodeId,
        int exhibitionStageId,
        string sessionId,
        string requestFingerprint,
        string responseJson,
        DateTimeOffset finishedAtUtc,
        CancellationToken cancellationToken);
}

public static class StoryExhibitionBattleStages
{
    public const int FirstRecoveredStageId = 300001;
    public const int LastRecoveredStageId = 300051;
    public static readonly TimeSpan AttemptLifetime = TimeSpan.FromHours(2);

    public static bool IsSupported(int exhibitionStageId) =>
        exhibitionStageId is >= FirstRecoveredStageId and <= LastRecoveredStageId;
}
