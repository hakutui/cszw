using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryExhibitionBattlePolicyTests
{
    private const int ExhibitionStageId = 300001;
    private const int ExhibitionEpisodeId = 30010002;
    private static readonly DateTimeOffset ActiveScheduleTime =
        new(2019, 12, 10, 12, 0, 0, TimeSpan.FromHours(9));

    [Theory]
    [InlineData(300001, true)]
    [InlineData(300051, true)]
    [InlineData(300000, false)]
    [InlineData(300052, false)]
    public void SupportedStoryExhibitionStageRangeIsBounded(int stageId, bool expected)
    {
        Assert.Equal(expected, StoryExhibitionBattleStages.IsSupported(stageId));
    }

    [Fact]
    public async Task StartedAttemptKeepsItsKnownStageAfterTheActivityWindowCloses()
    {
        var expired = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [ExhibitionStageId],
            publishedEpisodeIds: [ExhibitionEpisodeId],
            scheduleTime: ActiveScheduleTime.AddYears(2)));
        Assert.Null(await expired.Policy.ResolveActivePublishedStageAsync(ExhibitionStageId, CancellationToken.None));
        Assert.Equal(ExhibitionEpisodeId,
            expired.Policy.ResolveStartedStage(ExhibitionStageId, ExhibitionEpisodeId)!.EpisodeId);
        Assert.Null(expired.Policy.ResolveStartedStage(ExhibitionStageId, ExhibitionEpisodeId + 1));
        Assert.Null(expired.Policy.ResolveStartedStage(300052, ExhibitionEpisodeId));
    }

    [Fact]
    public async Task ResolveRequiresEnabledActiveEventAndExplicitEpisodeAndExhibitionPublication()
    {
        var disabled = CreatePolicy(new EventOptions());
        Assert.Null(await disabled.Policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId,
            CancellationToken.None));

        var unpublishedExhibition = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [],
            publishedEpisodeIds: [ExhibitionEpisodeId]));
        Assert.Null(await unpublishedExhibition.Policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId,
            CancellationToken.None));

        var unpublishedEpisode = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [ExhibitionStageId],
            publishedEpisodeIds: []));
        Assert.Null(await unpublishedEpisode.Policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId,
            CancellationToken.None));

        var inactive = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [ExhibitionStageId],
            publishedEpisodeIds: [ExhibitionEpisodeId],
            scheduleTime: ActiveScheduleTime.AddYears(2)));
        Assert.Null(await inactive.Policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId,
            CancellationToken.None));
    }

    [Fact]
    public async Task ResolveRequiresTheRecoveredEpisodeToLinkThePublishedExhibitionStage()
    {
        var result = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [ExhibitionStageId],
            publishedEpisodeIds: [ExhibitionEpisodeId]));

        var active = await result.Policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId,
            CancellationToken.None);

        Assert.NotNull(active);
        Assert.Equal(1, active!.Group!.EventGroupId);
        Assert.Equal(ExhibitionEpisodeId, active.Episode.EpisodeId);
        Assert.Equal(ExhibitionStageId, active.Episode.ExhibitionStageId);
        Assert.Equal(ExhibitionEpisodeId, active.ExhibitionStage.EpisodeId);
        Assert.Null(await result.Policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId + 1,
            CancellationToken.None));
    }

    [Fact]
    public async Task DatabaseReleaseDrivesExhibitionPublicationWithoutStaticFallback()
    {
        var catalogPath = FindCatalogPath();
        var catalog = RecoveredEventCatalog.Load(catalogPath);
        var eventNativeCombatDependencies = EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
            Directory.GetParent(Path.GetDirectoryName(catalogPath)!)!.FullName,
            catalog);
        var releaseStore = new InMemoryEventReleaseStore(catalog, eventNativeCombatDependencies);
        await releaseStore.InitializeAsync(CancellationToken.None);
        var now = DateTimeOffset.UtcNow;
        var revision = await releaseStore.CreateProtocolVerifiedRevisionAsync(
            eventGroupId: 1,
            createdAtUtc: now,
            cancellationToken: CancellationToken.None,
            publishedStageIds: eventNativeCombatDependencies.RuntimePublishedStageIds,
            publishedExhibitionStageIds: [ExhibitionStageId],
            publishedEpisodeIds: [ExhibitionEpisodeId]);
        await releaseStore.PublishAsync(
            revision.RevisionId,
            now.AddMinutes(-1),
            now.AddMinutes(1),
            now,
            CancellationToken.None);

        var eventOptions = new EventOptions
        {
            EnablePublishedEvents = true,
            EnableEventStageBattles = true,
            EnableStaticDefinitionFallback = false
        };
        var lostFlagOptions = new LostFlagOptions
        {
            CompatibilityServerTime = ActiveScheduleTime
        };
        var projection = new EventReleaseProjectionService(
            releaseStore,
            catalog,
            eventNativeCombatDependencies,
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions));
        var policy = new StoryExhibitionBattlePolicy(
            new InMemoryStoryStore(),
            Options.Create(eventOptions),
            Options.Create(lostFlagOptions),
            catalog,
            projection);

        var active = await policy.ResolveActivePublishedStageAsync(
            ExhibitionStageId,
            CancellationToken.None);

        Assert.NotNull(active);
        Assert.Equal(1, active!.Definition!.EventGroupId);
        Assert.Equal(ExhibitionEpisodeId, active.Episode.EpisodeId);
    }

    [Theory]
    [InlineData(300001, 30010002, 30010001)]
    [InlineData(300002, 30010006, 30010005)]
    [InlineData(300003, 30010008, 30010007)]
    [InlineData(300004, 30010016, 30010015)]
    public async Task EachExhibitionBattleRequiresItsImmediatelyPreviousEpisode(
        int exhibitionStageId,
        int exhibitionEpisodeId,
        int previousEpisodeId)
    {
        var result = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [exhibitionStageId],
            publishedEpisodeIds: [previousEpisodeId, exhibitionEpisodeId]));
        var active = Assert.IsType<ActiveStoryExhibitionBattle>(
            await result.Policy.ResolveActivePublishedStageAsync(
                exhibitionStageId,
                CancellationToken.None));

        Assert.False(await result.Policy.IsUnlockedAsync(1001, active, CancellationToken.None));

        await result.Store.SaveProgressAsync(
            1001,
            exhibitionEpisodeId,
            checkpoint: 1,
            completed: true,
            CancellationToken.None);
        Assert.False(await result.Policy.IsUnlockedAsync(1001, active, CancellationToken.None));

        await result.Store.SaveProgressAsync(
            1001,
            previousEpisodeId,
            checkpoint: 1,
            completed: true,
            CancellationToken.None);
        Assert.True(await result.Policy.IsUnlockedAsync(1001, active, CancellationToken.None));
    }

    [Theory]
    [InlineData(3, 303, 300005, 30030002, new[] { 2 }, new[] { 101 }, new[] { 2 })]
    [InlineData(3, 303, 300010, 30030021, new[] { 1, 2, 3, 5 }, new[] { 101, 6201, 5801, 4801 }, new[] { 2 })]
    [InlineData(5, 501, 300011, 30050002, new[] { 1, 2, 3 }, new[] { 101, 701, 201 }, new[] { 2 })]
    [InlineData(5, 501, 300018, 30050024, new[] { 2 }, new[] { 6001 }, new[] { 2 })]
    public async Task LaterRecoveredExhibitionBattlesResolveAndUseTheirCatalogRosterAndEnemies(
        int eventGroupId,
        int eventTopGroupId,
        int exhibitionStageId,
        int episodeId,
        int[] rosterPositions,
        int[] rosterUnitIds,
        int[] enemyPositions)
    {
        var result = CreatePolicy(CreateEventOptions(
            eventGroupId,
            eventTopGroupId,
            publishedExhibitionStageIds: [exhibitionStageId],
            publishedEpisodeIds: [episodeId]));

        var active = Assert.IsType<ActiveStoryExhibitionBattle>(
            await result.Policy.ResolveActivePublishedStageAsync(
                exhibitionStageId,
                CancellationToken.None));

        Assert.Equal(eventGroupId, active.Group!.EventGroupId);
        Assert.Equal(episodeId, active.Episode.EpisodeId);
        Assert.True(StoryExhibitionBattlePolicy.HasFixedRoster(
            active,
            rosterPositions.Zip(rosterUnitIds, (position, unitId) => new StoryExhibitionDeckPosition(position, unitId)).ToArray()));
        Assert.False(StoryExhibitionBattlePolicy.HasFixedRoster(
            active,
            rosterPositions.Zip(rosterUnitIds, (position, unitId) => new StoryExhibitionDeckPosition(position, unitId + 1)).ToArray()));
        Assert.True(StoryExhibitionBattlePolicy.HasExpectedEnemyPositions(active, enemyPositions));
        Assert.False(StoryExhibitionBattlePolicy.HasExpectedEnemyPositions(
            active,
            enemyPositions.Concat(enemyPositions).ToArray()));
    }

    [Theory]
    [InlineData(3, 303, 5, 501, 300005, 30030002)]
    [InlineData(5, 501, 3, 303, 300011, 30050002)]
    public async Task LaterRecoveredExhibitionBattlesFailClosedWhenUnpublishedOrMappedToTheWrongGroup(
        int expectedEventGroupId,
        int expectedEventTopGroupId,
        int wrongEventGroupId,
        int wrongEventTopGroupId,
        int exhibitionStageId,
        int episodeId)
    {
        Assert.Null(await CreatePolicy(CreateEventOptions(
            expectedEventGroupId,
            expectedEventTopGroupId,
            publishedExhibitionStageIds: [],
            publishedEpisodeIds: [episodeId]))
            .Policy.ResolveActivePublishedStageAsync(
                exhibitionStageId,
                CancellationToken.None));

        Assert.Null(await CreatePolicy(CreateEventOptions(
            wrongEventGroupId,
            wrongEventTopGroupId,
            publishedExhibitionStageIds: [exhibitionStageId],
            publishedEpisodeIds: [episodeId]))
            .Policy.ResolveActivePublishedStageAsync(
                exhibitionStageId,
                CancellationToken.None));
    }

    [Fact]
    public async Task FixedRosterAndEnemyPositionsMustMatchTheRecoveredMetadataExactly()
    {
        var result = CreatePolicy(CreateEventOptions(
            publishedExhibitionStageIds: [ExhibitionStageId],
            publishedEpisodeIds: [ExhibitionEpisodeId]));
        var active = Assert.IsType<ActiveStoryExhibitionBattle>(
            await result.Policy.ResolveActivePublishedStageAsync(
                ExhibitionStageId,
                CancellationToken.None));

        Assert.True(
            StoryExhibitionBattlePolicy.HasFixedRoster(
                active,
                [new(3, 901), new(1, 201), new(2, 101)]));
        Assert.False(
            StoryExhibitionBattlePolicy.HasFixedRoster(
                active,
                [new(1, 201), new(2, 901), new(3, 101)]));
        Assert.False(
            StoryExhibitionBattlePolicy.HasFixedRoster(
                active,
                [new(1, 201), new(1, 101), new(3, 901)]));

        Assert.True(StoryExhibitionBattlePolicy.HasExpectedEnemyPositions(active, [3, 2]));
        Assert.False(StoryExhibitionBattlePolicy.HasExpectedEnemyPositions(active, [2, 2]));
        Assert.False(StoryExhibitionBattlePolicy.HasExpectedEnemyPositions(active, [2, 4]));
    }

    private static (StoryExhibitionBattlePolicy Policy, InMemoryStoryStore Store) CreatePolicy(
        EventOptions eventOptions)
    {
        var store = new InMemoryStoryStore();
        return (
            new StoryExhibitionBattlePolicy(
                store,
                Options.Create(eventOptions),
                Options.Create(new LostFlagOptions { CompatibilityServerTime = ActiveScheduleTime }),
                RecoveredEventCatalog.Load(FindCatalogPath())),
            store);
    }

    private static EventOptions CreateEventOptions(
        IReadOnlyList<int> publishedExhibitionStageIds,
        IReadOnlyList<int> publishedEpisodeIds,
        DateTimeOffset? scheduleTime = null) =>
        CreateEventOptions(
            eventGroupId: 1,
            eventTopGroupId: 101,
            publishedExhibitionStageIds,
            publishedEpisodeIds,
            scheduleTime);

    private static EventOptions CreateEventOptions(
        int eventGroupId,
        int eventTopGroupId,
        IReadOnlyList<int> publishedExhibitionStageIds,
        IReadOnlyList<int> publishedEpisodeIds,
        DateTimeOffset? scheduleTime = null) =>
        new()
        {
            EnablePublishedEvents = true,
            EnableEventStageBattles = true,
            ScheduleTime = scheduleTime ?? ActiveScheduleTime,
            Definitions =
            [
                new EventDefinition
                {
                    EventTopGroupId = eventTopGroupId,
                    EventGroupId = eventGroupId,
                    Key = "story-event",
                    Template = "StoryEvent",
                    StartsAt = ActiveScheduleTime.AddDays(-1),
                    EndsAt = ActiveScheduleTime.AddDays(1),
                    PublishedExhibitionStageIds = publishedExhibitionStageIds.ToList(),
                    PublishedEpisodeIds = publishedEpisodeIds.ToList()
                }
            ]
        };

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var outputPath = Path.Combine(
                    directory.FullName,
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(outputPath))
                {
                    return outputPath;
                }

                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventCatalog.FileName}.");
    }

}
