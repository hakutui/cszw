using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventStageBattlePolicyTests
{
    private static readonly int[] P1PublishedStageIds =
    [
        5001101,
        5001102,
        5001103,
        5001104,
        5001105
    ];

    [Fact]
    public async Task P1PublicationProfileIncludesOnlyTheFirstFiveNormalStages()
    {
        var options = LoadP1EventOptions();
        var definition = Assert.Single(options.Definitions);

        Assert.Equal(P1PublishedStageIds, definition.PublishedStageIds);
        Assert.Equal([300001, 300002, 300003], definition.PublishedExhibitionStageIds);
        Assert.Equal(
            Enumerable.Range(30010001, 9),
            definition.PublishedEpisodeIds);

        var policy = CreatePolicy(options, new FixedStageProgressReader(), new InMemoryStoryStore());
        foreach (var stageId in P1PublishedStageIds)
        {
            var active = Assert.IsType<ActiveEventStage>(await policy.ResolveActivePublishedStageAsync(
                stageId,
                CancellationToken.None));
            Assert.Equal(stageId, active.Stage.StageId);
            Assert.Equal(1, active.Group.EventGroupId);
        }

        Assert.Null(await policy.ResolveActivePublishedStageAsync(5001106, CancellationToken.None));
        Assert.Null(await policy.ResolveActivePublishedStageAsync(5002101, CancellationToken.None));
    }

    [Fact]
    public async Task P1PublishedStagesKeepRecoveredTuplesButOnlyRequireBattleCompletion()
    {
        var stageProgress = new FixedStageProgressReader();
        var storyStore = new InMemoryStoryStore();
        var policy = CreatePolicy(LoadP1EventOptions(), stageProgress, storyStore);
        var active = Assert.IsType<ActiveEventStage>(await policy.ResolveActivePublishedStageAsync(
            5001104,
            CancellationToken.None));

        Assert.Equal(
            [
                new RecoveredUnlockCondition(4104, 5001103, 1),
                new RecoveredUnlockCondition(4203, 30010008, 0)
            ],
            active.Stage.RawUnlockConditionTuples.Where(condition => condition.Type != 0));
        Assert.False(await policy.IsUnlockedAsync(1001, active, CancellationToken.None));

        stageProgress.AddClearedStage(5001103);
        Assert.True(await policy.IsUnlockedAsync(1001, active, CancellationToken.None));

        await storyStore.SaveProgressAsync(
            1001,
            30010008,
            checkpoint: 1,
            completed: true,
            CancellationToken.None);

        Assert.True(await policy.IsUnlockedAsync(1001, active, CancellationToken.None));
    }

    [Fact]
    public async Task P1FifthStageKeepsRecoveredTuplesButOnlyRequiresBattleCompletion()
    {
        var stageProgress = new FixedStageProgressReader();
        var storyStore = new InMemoryStoryStore();
        var policy = CreatePolicy(LoadP1EventOptions(), stageProgress, storyStore);
        var active = Assert.IsType<ActiveEventStage>(await policy.ResolveActivePublishedStageAsync(
            5001105,
            CancellationToken.None));

        Assert.Equal(
            [
                new RecoveredUnlockCondition(4104, 5001104, 1),
                new RecoveredUnlockCondition(4203, 30010009, 0)
            ],
            active.Stage.RawUnlockConditionTuples.Where(condition => condition.Type != 0));
        Assert.False(await policy.IsUnlockedAsync(1001, active, CancellationToken.None));

        stageProgress.AddClearedStage(5001104);
        Assert.True(await policy.IsUnlockedAsync(1001, active, CancellationToken.None));

        await storyStore.SaveProgressAsync(
            1001,
            30010009,
            checkpoint: 1,
            completed: true,
            CancellationToken.None);

        Assert.True(await policy.IsUnlockedAsync(1001, active, CancellationToken.None));
    }

    private static EventStageBattlePolicy CreatePolicy(
        EventOptions eventOptions,
        IStageProgressReader stageProgressReader,
        IStoryStore storyStore) =>
        CreatePolicyCore(eventOptions, stageProgressReader, storyStore);

    [Fact]
    public async Task FirstClearAnnouncesOnlyNewlyUnlockedPublishedStagesWithoutStories()
    {
        var progress = new FixedStageProgressReader();
        var policy = CreatePolicy(LoadP1EventOptions(), progress, new InMemoryStoryStore());
        Assert.Equal([5001102], await policy.ListStagesReleasedByClearAsync(1001, 5001101, CancellationToken.None));
        progress.AddClearedStage(5001101);
        Assert.Empty(await policy.ListStagesReleasedByClearAsync(1001, 5001101, CancellationToken.None));
        Assert.Equal([5001103], await policy.ListStagesReleasedByClearAsync(1001, 5001102, CancellationToken.None));
        Assert.Empty(await policy.ListStagesReleasedByClearAsync(1001, 5001105, CancellationToken.None));
        Assert.Empty(await policy.ListStagesReleasedByClearAsync(1001, 5002101, CancellationToken.None));
    }

    private static EventStageBattlePolicy CreatePolicyCore(
        EventOptions eventOptions,
        IStageProgressReader stageProgressReader,
        IStoryStore storyStore)
    {
        var catalogPath = FindCatalogPath();
        var catalog = RecoveredEventCatalog.Load(catalogPath);
        var eventNativeCombatDependencies = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            Directory.GetParent(Path.GetDirectoryName(catalogPath)!)!.FullName,
            catalog);
        var lostFlagOptions = Options.Create(new LostFlagOptions());
        var releaseProjection = new EventReleaseProjectionService(
            new InMemoryEventReleaseStore(catalog, eventNativeCombatDependencies),
            catalog,
            eventNativeCombatDependencies,
            Options.Create(eventOptions),
            lostFlagOptions);
        return new EventStageBattlePolicy(
            stageProgressReader,
            storyStore,
            Options.Create(eventOptions),
            releaseProjection,
            catalog);
    }

    private static EventOptions LoadP1EventOptions()
    {
        var configPath = FindPublicationConfigPath();
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Path.GetDirectoryName(configPath)!)
            .AddJsonFile(Path.GetFileName(configPath), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Events:EnableStaticDefinitionFallback"] = "true"
            })
            .Build();

        return configuration.GetRequiredSection(EventOptions.SectionName).Get<EventOptions>()
               ?? throw new InvalidOperationException("Could not bind the LF-P9 event publication profile.");
    }

    private static string FindPublicationConfigPath() => FindRepositoryFile(
        "src",
        "LostFlag.Server",
        "appsettings.LfP9Event1.json");

    private static string FindCatalogPath() => FindRepositoryFile(
        "src",
        "LostFlag.Server",
        "Content",
        RecoveredEventCatalog.FileName);

    private static string FindRepositoryFile(params string[] segments)
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. segments]);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {Path.Combine(segments)}.");
    }

    private sealed class FixedStageProgressReader : IStageProgressReader
    {
        private readonly HashSet<int> clearedStageIds = [];

        public void AddClearedStage(int stageId) => clearedStageIds.Add(stageId);

        public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlySet<int>>(clearedStageIds);
        }
    }
}
