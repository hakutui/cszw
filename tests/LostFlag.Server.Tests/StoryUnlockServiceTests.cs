using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryUnlockServiceTests
{
    [Fact]
    public async Task CatalogReplacementRecompilesStableIndexWhilePlayerProgressStaysIndependent()
    {
        const int episodeId = RecoveredStoryCatalog.ChapterOneEpisodeOneId;
        var store = new ReplacingStoryStore([ChapterWithEpisode(released: true)]);
        store.SetProgress(1, [CompletedProgress(1, episodeId)]);
        store.SetProgress(2, []);
        var service = CreateService(store);

        var firstUser = await service.ListUnlockedEpisodesAsync(NewPlayer(1), CancellationToken.None);
        var secondUser = await service.ListUnlockedEpisodesAsync(NewPlayer(2), CancellationToken.None);

        Assert.Equal([episodeId], firstUser.Select(episode => episode.EpisodeId));
        Assert.True(firstUser[0].IsRead);
        Assert.Equal([episodeId], secondUser.Select(episode => episode.EpisodeId));
        Assert.False(secondUser[0].IsRead);

        store.SetProgress(2, [CompletedProgress(2, episodeId)]);
        var updatedUser = await service.ListUnlockedEpisodesAsync(NewPlayer(2), CancellationToken.None);
        Assert.True(updatedUser[0].IsRead);

        store.Catalog = [ChapterWithEpisode(released: false)];

        Assert.Empty(await service.ListUnlockedEpisodesAsync(NewPlayer(1), CancellationToken.None));
        Assert.Empty(await service.ListUnlockedEpisodesAsync(NewPlayer(2), CancellationToken.None));
    }

    [Fact]
    public async Task CanceledRequestDoesNotPopulateTheCatalogIndex()
    {
        var store = new ReplacingStoryStore([ChapterWithEpisode(released: true)]);
        var service = CreateService(store);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => service.ListUnlockedEpisodesAsync(NewPlayer(1), cancellation.Token));

        var resolved = await service.ListUnlockedEpisodesAsync(NewPlayer(1), CancellationToken.None);
        Assert.Equal(
            [RecoveredStoryCatalog.ChapterOneEpisodeOneId],
            resolved.Select(episode => episode.EpisodeId));
    }

    private static StoryUnlockService CreateService(ReplacingStoryStore store)
    {
        var contentRoot = FindContentRoot();
        return new StoryUnlockService(
            store,
            new EmptyStageProgressReader(),
            Options.Create(new StoryOptions()),
            Options.Create(new EventOptions()),
            Options.Create(new LostFlagOptions()),
            RecoveredEventCatalog.LoadFromContentRoot(contentRoot),
            RecoveredEventStoryArchive.LoadFromContentRoot(contentRoot));
    }

    private static StoryChapter ChapterWithEpisode(bool released) =>
        new(
            RecoveredStoryCatalog.ChapterOneId,
            "第1章",
            released,
            [
                new StoryEpisode(
                    RecoveredStoryCatalog.ChapterOneEpisodeOneId,
                    RecoveredStoryCatalog.ChapterOneId,
                    "StoryData/10010001",
                    100,
                    "第1话",
                    released)
            ]);

    private static PlayerRecord NewPlayer(long userId) =>
        new(
            userId,
            $"unlock-device-{userId}",
            $"alias-{userId}",
            $"unlock-user-{userId}",
            "crypto",
            "access",
            "session",
            true,
            1,
            null,
            StoryUnlockPolicy.FirstTutorialCompletedCheckpoint,
            false,
            []);

    private static StoryProgress CompletedProgress(long userId, int episodeId) =>
        new(
            userId,
            episodeId,
            1,
            true,
            DateTimeOffset.UnixEpoch,
            DateTimeOffset.UnixEpoch);

    private static string FindContentRoot()
    {
        var outputContent = Path.Combine(AppContext.BaseDirectory, "Content");
        if (File.Exists(Path.Combine(outputContent, RecoveredEventCatalog.FileName)) &&
            File.Exists(Path.Combine(outputContent, RecoveredEventStoryArchive.FileName)))
        {
            return outputContent;
        }

        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var contentRoot = Path.Combine(directory.FullName, "src", "LostFlag.Server", "Content");
                if (File.Exists(Path.Combine(contentRoot, RecoveredEventCatalog.FileName)) &&
                    File.Exists(Path.Combine(contentRoot, RecoveredEventStoryArchive.FileName)))
                {
                    return contentRoot;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not find recovered story content.");
    }

    private sealed class ReplacingStoryStore(IReadOnlyList<StoryChapter> catalog) : IStoryStore
    {
        private readonly Dictionary<long, IReadOnlyList<StoryProgress>> progressByUser = [];

        public IReadOnlyList<StoryChapter> Catalog { get; set; } = catalog;

        public string ProviderName => "Test";

        public void SetProgress(long userId, IReadOnlyList<StoryProgress> progress) =>
            progressByUser[userId] = progress;

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoryChapter>> ListChaptersAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(Catalog);
        }

        public Task<IReadOnlyList<StoryProgress>> ListProgressAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                progressByUser.TryGetValue(userId, out var progress)
                    ? progress
                    : (IReadOnlyList<StoryProgress>)[]);
        }

        public Task<StoryChapter?> GetChapterAsync(int chapterId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StoryEpisode?> GetEpisodeAsync(int episodeId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StoryProgress?> GetProgressAsync(
            long userId,
            int episodeId,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StoryProgress> SaveProgressAsync(
            long userId,
            int episodeId,
            int checkpoint,
            bool completed,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<StoryProgress> CompleteEpisodeAsync(
            long userId,
            int episodeId,
            int checkpoint,
            PlayerAssetTransactionCommand? rewardTransaction,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
