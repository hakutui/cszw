using System.Collections.Concurrent;

namespace LostFlag.Server.Storage;

public sealed class InMemoryStoryStore : IStoryStore
{
    private readonly IReadOnlyList<StoryChapter> chapters;
    private readonly IReadOnlyList<StoryEpisode> episodes;
    private readonly RecoveredEventStoryArchive? eventStoryArchive;
    private readonly IPlayerAssetTransactionStore? assetTransactionStore;

    public InMemoryStoryStore(
        IReadOnlySet<int>? releasedEpisodeIds = null,
        RecoveredEventStoryArchive? eventStoryArchive = null,
        IPlayerAssetTransactionStore? assetTransactionStore = null)
    {
        this.eventStoryArchive = eventStoryArchive;
        this.assetTransactionStore = assetTransactionStore;
        chapters = RecoveredStoryCatalog.Build(releasedEpisodeIds, eventStoryArchive);
        episodes = chapters.SelectMany(chapter => chapter.Episodes).ToArray();
    }

    private readonly ConcurrentDictionary<(long UserId, int EpisodeId), StoryProgress> progress = new();

    public string ProviderName => "InMemory";

    public Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<StoryChapter>> ListChaptersAsync(
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyList<StoryChapter>>(BuildChapters());
    }

    public Task<StoryChapter?> GetChapterAsync(
        int chapterId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult<StoryChapter?>(
            BuildChapters().SingleOrDefault(chapter => chapter.ChapterId == chapterId));
    }

    public Task<StoryEpisode?> GetEpisodeAsync(
        int episodeId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(episodes.SingleOrDefault(episode => episode.EpisodeId == episodeId));
    }

    public Task<IReadOnlyList<StoryProgress>> ListProgressAsync(
        long userId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var values = progress.Values
            .Where(
                value => value.UserId == userId &&
                         RecoveredStoryCatalog.ContainsEpisode(value.EpisodeId, eventStoryArchive))
            .OrderBy(value => value.EpisodeId)
            .ToArray();
        return Task.FromResult<IReadOnlyList<StoryProgress>>(values);
    }

    public Task<StoryProgress?> GetProgressAsync(
        long userId,
        int episodeId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            return Task.FromResult<StoryProgress?>(null);
        }

        return Task.FromResult(
            progress.TryGetValue((userId, episodeId), out var value) ? value : null);
    }

    public Task<StoryProgress> SaveProgressAsync(
        long userId,
        int episodeId,
        int checkpoint,
        bool completed,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            throw new ArgumentOutOfRangeException(
                nameof(episodeId),
                episodeId,
                "The episode is not part of the recovered story catalog.");
        }

        var key = (userId, episodeId);
        while (true)
        {
            progress.TryGetValue(key, out var current);
            var now = DateTimeOffset.UtcNow;
            var updated = new StoryProgress(
                userId,
                episodeId,
                Math.Max(current?.Checkpoint ?? 0, checkpoint),
                (current?.IsCompleted ?? false) || completed,
                current?.CompletedAt ?? (completed ? now : null),
                now);
            if (current is null)
            {
                if (progress.TryAdd(key, updated))
                {
                    return Task.FromResult(updated);
                }
            }
            else if (progress.TryUpdate(key, updated, current))
            {
                return Task.FromResult(updated);
            }
        }
    }

    public async Task<StoryProgress> CompleteEpisodeAsync(
        long userId,
        int episodeId,
        int checkpoint,
        PlayerAssetTransactionCommand? rewardTransaction,
        CancellationToken cancellationToken)
    {
        if (!RecoveredStoryCatalog.ContainsEpisode(episodeId, eventStoryArchive))
        {
            throw new ArgumentOutOfRangeException(
                nameof(episodeId),
                episodeId,
                "The episode is not part of the recovered story catalog.");
        }

        if (rewardTransaction is not null)
        {
            if (assetTransactionStore is null ||
                rewardTransaction.UserId != userId ||
                rewardTransaction.SourceId != episodeId)
            {
                throw new InvalidOperationException(
                    "The story reward transaction is not available for this episode.");
            }

            var reward = await assetTransactionStore.TransactAsync(
                rewardTransaction,
                cancellationToken);
            if (reward.Status is not PlayerAssetTransactionStatus.Completed and
                not PlayerAssetTransactionStatus.Replayed)
            {
                throw new InvalidOperationException(
                    $"Story reward {episodeId} could not be settled: {reward.Status}.");
            }

            // Once the reward is committed, finish the in-memory progress without
            // observing a late request cancellation that would split the operation.
            cancellationToken = CancellationToken.None;
        }

        return await SaveProgressAsync(
            userId,
            episodeId,
            checkpoint,
            completed: true,
            cancellationToken);
    }

    private IReadOnlyList<StoryChapter> BuildChapters() => chapters;
}
