namespace LostFlag.Server.Storage;

public sealed record StoryChapter(
    int ChapterId,
    string Title,
    bool IsReleased,
    IReadOnlyList<StoryEpisode> Episodes);

public sealed record StoryEpisode(
    int EpisodeId,
    int ChapterId,
    string StoryDataKey,
    int SortOrder,
    string Title,
    bool IsReleased);

public sealed record StoryProgress(
    long UserId,
    int EpisodeId,
    int Checkpoint,
    bool IsCompleted,
    DateTimeOffset? CompletedAt,
    DateTimeOffset UpdatedAt);

public interface IStoryStore
{
    string ProviderName { get; }

    Task InitializeAsync(CancellationToken cancellationToken);

    Task<IReadOnlyList<StoryChapter>> ListChaptersAsync(
        CancellationToken cancellationToken);

    Task<StoryChapter?> GetChapterAsync(
        int chapterId,
        CancellationToken cancellationToken);

    Task<StoryEpisode?> GetEpisodeAsync(
        int episodeId,
        CancellationToken cancellationToken);

    Task<IReadOnlyList<StoryProgress>> ListProgressAsync(
        long userId,
        CancellationToken cancellationToken);

    Task<StoryProgress?> GetProgressAsync(
        long userId,
        int episodeId,
        CancellationToken cancellationToken);

    Task<StoryProgress> SaveProgressAsync(
        long userId,
        int episodeId,
        int checkpoint,
        bool completed,
        CancellationToken cancellationToken);

    Task<StoryProgress> CompleteEpisodeAsync(
        long userId,
        int episodeId,
        int checkpoint,
        PlayerAssetTransactionCommand? rewardTransaction,
        CancellationToken cancellationToken);
}
