using System.Collections;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryUnlockPolicyTests
{
    [Theory]
    [InlineData(0, false)]
    [InlineData(19, false)]
    [InlineData(20, true)]
    [InlineData(21, true)]
    public void ChapterOneEpisodeOneRequiresTutorialCompletion(
        int checkpoint,
        bool expectedOpen)
    {
        var resolved = StoryUnlockPolicy.Resolve(
            NewPlayer(checkpoint),
            RecoveredStoryCatalog.Build(
                new HashSet<int> { RecoveredStoryCatalog.ChapterOneEpisodeOneId }),
            [],
            new HashSet<int>());

        Assert.Equal(expectedOpen, resolved.Count == 1);
    }

    [Fact]
    public void UnpublishedAndPrologueEpisodesStayOutOfOrdinaryStoryProjection()
    {
        var resolved = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            RecoveredStoryCatalog.Build(new HashSet<int> { 10000001 }),
            [
                NewProgress(10000001, completed: true),
                NewProgress(10010001, completed: true)
            ],
            new HashSet<int>());

        Assert.Empty(resolved);
    }

    [Fact]
    public void StoryEventRootRequiresItsActiveEventGroupProjection()
    {
        var episodeId = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId;
        var catalog = RecoveredStoryCatalog.Build(new HashSet<int> { episodeId });

        var inactive = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            catalog,
            [],
            new HashSet<int>());
        var active = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            catalog,
            [],
            new HashSet<int>(),
            new HashSet<int> { episodeId });

        Assert.Empty(inactive);
        Assert.Equal([episodeId], active.Select(entry => entry.EpisodeId));
    }

    [Fact]
    public void StoryEventEpisodesUnlockSequentiallyWithinTheActiveGroup()
    {
        var first = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId;
        var second = first + 1;
        var catalog = RecoveredStoryCatalog.Build(new HashSet<int> { first, second });
        var activeEpisodes = new HashSet<int> { first, second };

        var beforeFirstCompletion = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            catalog,
            [],
            new HashSet<int>(),
            activeEpisodes);
        var afterFirstCompletion = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            catalog,
            [NewProgress(first, completed: true)],
            new HashSet<int>(),
            activeEpisodes);

        Assert.Equal([first], beforeFirstCompletion.Select(entry => entry.EpisodeId));
        Assert.Equal([first, second], afterFirstCompletion.Select(entry => entry.EpisodeId));
        Assert.True(afterFirstCompletion[0].IsRead);
        Assert.False(afterFirstCompletion[1].IsRead);
    }

    [Fact]
    public void DirectArchiveViewingOpensEveryPublishedArchiveEpisodeImmediately()
    {
        var first = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId;
        var second = first + 1;
        var catalog = RecoveredStoryCatalog.Build(new HashSet<int> { first, second });
        var publishedArchiveEpisodes = new HashSet<int> { first, second };

        var resolved = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            catalog,
            [],
            new HashSet<int>(),
            new HashSet<int>(),
            publishedArchiveEpisodes,
            directArchiveView: true);

        Assert.Equal([first, second], resolved.Select(entry => entry.EpisodeId));
        Assert.All(resolved, entry => Assert.False(entry.IsRead));
    }

    [Fact]
    public void DirectActiveEventViewingOpensOnlyThePublishedActiveEpisodes()
    {
        var first = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId;
        var second = first + 1;
        var third = second + 1;
        var catalog = RecoveredStoryCatalog.Build(new HashSet<int> { first, second, third });

        var resolved = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            catalog,
            [],
            new HashSet<int>(),
            new HashSet<int> { first, third },
            directActiveEventView: true);

        Assert.Equal([first, third], resolved.Select(entry => entry.EpisodeId));
    }

    [Fact]
    public void StoryEventRulesMatchTheRecoveredChapterSizesAndPreviousEpisodeChain()
    {
        var rules = StoryUnlockPolicy.GetStoryEventRules();

        Assert.Equal(65, rules.Count);
        Assert.Equal(
            new StoryUnlockRule(30010001, null, null),
            rules[0]);
        Assert.Equal(
            new StoryUnlockRule(30010002, null, 30010001),
            rules[1]);
        Assert.Equal(
            new StoryUnlockRule(30030001, null, null),
            rules[RecoveredStoryCatalog.FirstStoryEventEpisodeCount]);
        Assert.Equal(
            new StoryUnlockRule(30050025, null, 30050024),
            rules[^1]);
    }

    [Fact]
    public void ChapterOneEpisodeTwoRequiresPublishedPreviousReadAndStageClear()
    {
        var published = new HashSet<int> { 10010001, 10010002 };
        var progress = new[] { NewProgress(10010001, completed: true) };

        var withoutStage = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            RecoveredStoryCatalog.Build(published),
            progress,
            new HashSet<int>());
        var withStage = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            RecoveredStoryCatalog.Build(published),
            progress,
            new HashSet<int> { 110110101 });

        Assert.Equal([10010001], withoutStage.Select(entry => entry.EpisodeId));
        Assert.Equal([10010001, 10010002], withStage.Select(entry => entry.EpisodeId));
        Assert.True(withoutStage[0].IsRead);
        Assert.False(withStage[1].IsRead);
    }

    [Fact]
    public void StageClearProjectionDoesNotSkipAnIncompletePreviousEpisode()
    {
        var published = new HashSet<int> { 10010001, 10020001, 10030001 };

        Assert.Empty(
            StageClearUnlockProjection.BuildReleasedEpisodeIds(
                110110108,
                completedEpisodeIds: new HashSet<int>(),
                releasedEpisodeIds: published));

        Assert.Equal(
            ["10020001"],
            StageClearUnlockProjection.BuildReleasedEpisodeIds(
                    110110108,
                    completedEpisodeIds: new HashSet<int> { 10010017 },
                    releasedEpisodeIds: published)
                .Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public void StageClearProjectionRequiresThePreviousChapterChainForChapterThree()
    {
        var published = new HashSet<int> { 10020052, 10030001 };

        Assert.Empty(
            StageClearUnlockProjection.BuildReleasedEpisodeIds(
                110110810,
                completedEpisodeIds: new HashSet<int>(),
                releasedEpisodeIds: published));

        Assert.Equal(
            ["10030001"],
            StageClearUnlockProjection.BuildReleasedEpisodeIds(
                    110110810,
                    completedEpisodeIds: new HashSet<int> { 10020052 },
                    releasedEpisodeIds: published)
                .Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public void ChapterOneRulesMatchRecoveredMasterTargets()
    {
        var rules = StoryUnlockPolicy.GetMainlineRules();

        Assert.Equal(319, rules.Count);
        Assert.Equal(
            new StoryUnlockRule(10010001, null, null),
            rules[0]);
        Assert.Equal(
            new StoryUnlockRule(10010002, 110110101, 10010001),
            rules[1]);
        Assert.Equal(
            new StoryUnlockRule(10010003, 110110101, 10010002),
            rules[2]);
        Assert.Equal(
            new StoryUnlockRule(10010013, 110110105, 10010012),
            rules[12]);
        Assert.Equal(
            new StoryUnlockRule(10010014, 110110105, 10010013),
            rules[13]);
        Assert.Equal(
            new StoryUnlockRule(10010016, 110110106, 10010015),
            rules[15]);
        Assert.Equal(
            new StoryUnlockRule(10010017, 110110107, 10010016),
            rules[16]);
    }

    [Fact]
    public void MainlineRulesCoverEveryNativeChapter()
    {
        var rules = StoryUnlockPolicy.GetMainlineRules();
        var byEpisode = rules.ToDictionary(rule => rule.EpisodeId);

        // All twelve shipped chapters are present with their native episode counts.
        Assert.Equal(
            [17, 52, 30, 30, 28, 25, 31, 24, 24, 23, 18, 17],
            RecoveredMainlineCatalog.Chapters.Select(chapter => chapter.EpisodeIds.Count));

        // The unlock chain is linear across chapter boundaries: the first episode
        // of a chapter requires the last episode of the previous one.
        Assert.Equal(10010017, byEpisode[10020001].RequiredPreviousEpisodeId);
        Assert.Equal(10120017, rules[^1].EpisodeId);

        // Only the very first mainline episode is unconditional.
        Assert.Single(
            rules,
            rule => rule.RequiredStageId is null && rule.RequiredPreviousEpisodeId is null);

        // The six chapter-12 episodes that originally gated on a retired event
        // mission fall back to the episode chain with no stage requirement.
        foreach (var episodeId in Enumerable.Range(10120012, 6))
        {
            Assert.Null(byEpisode[episodeId].RequiredStageId);
            Assert.Equal(episodeId - 1, byEpisode[episodeId].RequiredPreviousEpisodeId);
        }

        // Stage gates carry the native 4104 conditions.
        Assert.Equal(251, RecoveredMainlineCatalog.StageGates.Count);
        Assert.Equal(110110101, byEpisode[10010002].RequiredStageId);
    }

    [Fact]
    public void OwnedCharacterOpensFirstEpisodeAndCompletedEpisodesRemainReplayable()
    {
        var chapter = CharacterStoryChapter(801, 2);
        var catalog = new[] { chapter };

        var first = StoryUnlockPolicy.Resolve(
            NewPlayer(0),
            catalog,
            [],
            new HashSet<int>(),
            ownedCharacterVariationIds: new HashSet<int> { 801 });
        var afterFirst = StoryUnlockPolicy.Resolve(
            NewPlayer(0),
            catalog,
            [NewProgress(20080100, completed: true)],
            new HashSet<int>(),
            ownedCharacterVariationIds: new HashSet<int> { 801 });

        Assert.Equal([20080100], first.Select(entry => entry.EpisodeId));
        Assert.Equal([20080100, 20080101], afterFirst.Select(entry => entry.EpisodeId));
        Assert.True(afterFirst[0].IsRead);
        Assert.False(afterFirst[1].IsRead);
    }

    [Fact]
    public void UnownedCharacterStoryRemainsLockedEvenAfterProgress()
    {
        var resolved = StoryUnlockPolicy.Resolve(
            NewPlayer(20),
            [CharacterStoryChapter(801, 2)],
            [NewProgress(20080100, completed: true)],
            new HashSet<int>(),
            ownedCharacterVariationIds: new HashSet<int>());

        Assert.Empty(resolved);
    }

    [Fact]
    public void RecoveredCharacterStoryCatalogMapsTheFirstEpisodeToItsStoryData()
    {
        Assert.Equal(60, RecoveredCharacterStoryCatalog.Entries.Count);

        var story = RecoveredCharacterStoryCatalog.Entries
            .Single(entry => entry.CharacterVariationId == 801);
        var chapter = Assert.Single(
            RecoveredStoryCatalog.Build(),
            entry => entry.ChapterId == story.ChapterId);
        var episode = Assert.Single(chapter.Episodes, e => e.EpisodeId == story.EpisodeId);

        Assert.Equal(200801, story.ChapterId);
        Assert.Equal(20080100, story.EpisodeId);
        Assert.Equal(story.EpisodeId, episode.EpisodeId);
        Assert.Equal($"StoryData/{story.EpisodeId}", episode.StoryDataKey);
    }

    [Fact]
    public void CompleteCharacterDirectoryCanBeViewedWithoutOwnershipOrPriorProgress()
    {
        var options = new LostFlag.Server.Configuration.StoryOptions { EnableAllCharacterStoryViewing = true };
        var catalog = RecoveredStoryCatalog.Build(options.GetPublishedEpisodeIds());
        var unlocked = StoryUnlockPolicy.Resolve(NewPlayer(0), catalog, [], new HashSet<int>(),
            ownedCharacterVariationIds: new HashSet<int>(), directCharacterView: true);
        Assert.Equal(514, unlocked.Count);
        Assert.Equal(245, catalog.Count(c => RecoveredStoryCatalog.CharacterStoryChapterIds.Contains(c.ChapterId)));
        Assert.Equal(RecoveredCharacterStoryCatalog.CompleteEntries.Select(e => e.EpisodeId).Order(),
            unlocked.Select(e => e.EpisodeId).Order());
        Assert.All(unlocked, e => Assert.False(e.IsRead));
        Assert.Empty(StoryUnlockPolicy.Resolve(NewPlayer(0), catalog, [], new HashSet<int>(),
            ownedCharacterVariationIds: new HashSet<int>()));
    }

    [Fact]
    public void CompiledCatalogIndexAvoidsRescanningLargeArchiveForFreshProgressResolutions()
    {
        var archive = RecoveredEventStoryArchive.Load(FindEventStoryArchivePath());
        var archivedEpisodeIds = archive.Chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .SelectMany(chapter => chapter.Episodes)
            .Select(episode => episode.EpisodeId)
            .ToHashSet();
        var catalog = new CountingReadOnlyList<StoryChapter>(
            RecoveredStoryCatalog.Build(archivedEpisodeIds, archive));
        var index = StoryUnlockPolicy.CompileCatalogIndex(catalog, archive);
        var expectedEpisodeIds = archive.Chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .SelectMany(
                chapter => chapter.Episodes
                    .OrderBy(episode => episode.SortNo)
                    .ThenBy(episode => episode.EpisodeId))
            .Select(episode => episode.EpisodeId)
            .ToArray();

        Assert.Equal(2, catalog.EnumerationCount);

        for (var userId = 1; userId <= 3; userId++)
        {
            var resolved = StoryUnlockPolicy.Resolve(
                NewPlayer(20) with { UserId = userId },
                catalog,
                [NewProgress(expectedEpisodeIds[0], completed: true) with { UserId = userId }],
                new HashSet<int>(),
                new HashSet<int>(),
                archivedEpisodeIds,
                archive,
                directArchiveView: true,
                compiledRules: index.Rules,
                compiledReleasedEpisodeIds: index.ReleasedEpisodeIds,
                compiledEpisodeIds: index.EpisodeIds);

            Assert.Equal(expectedEpisodeIds, resolved.Select(entry => entry.EpisodeId));
            Assert.True(resolved[0].IsRead);
        }

        Assert.Equal(2, catalog.EnumerationCount);
    }

    [Fact]
    public void CompiledCatalogIndexPreservesCustomCharacterChainPrerequisites()
    {
        var chapter = CharacterStoryChapter(801, 8);
        var catalog = new[] { chapter };
        var index = StoryUnlockPolicy.CompileCatalogIndex(catalog, eventStoryArchive: null);
        var completedEpisodeIds = chapter.Episodes
            .Take(6)
            .Select(episode => episode.EpisodeId)
            .ToArray();

        var resolved = StoryUnlockPolicy.Resolve(
            NewPlayer(0),
            catalog,
            completedEpisodeIds.Select(episodeId => NewProgress(episodeId, completed: true)).ToArray(),
            new HashSet<int>(),
            ownedCharacterVariationIds: new HashSet<int> { 801 },
            compiledRules: index.Rules,
            compiledReleasedEpisodeIds: index.ReleasedEpisodeIds,
            compiledEpisodeIds: index.EpisodeIds);

        Assert.Equal(
            chapter.Episodes.Take(7).Select(episode => episode.EpisodeId),
            resolved.Select(episode => episode.EpisodeId));
        Assert.All(resolved.Take(6), episode => Assert.True(episode.IsRead));
        Assert.False(resolved[^1].IsRead);
    }

    [Fact]
    public void CompiledCatalogIndexUsesFreshActiveEventIdsAndDoesNotAdmitMissingEpisodes()
    {
        var first = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId;
        var second = first + 1;
        var catalog = RecoveredStoryCatalog.Build(new HashSet<int>());
        var index = StoryUnlockPolicy.CompileCatalogIndex(catalog, null);

        IReadOnlyList<UserEpisodeState> Resolve(IReadOnlySet<int> activeIds) =>
            StoryUnlockPolicy.Resolve(
                NewPlayer(20), catalog, [], new HashSet<int>(), activeIds,
                directActiveEventView: true,
                compiledRules: index.Rules,
                compiledReleasedEpisodeIds: index.ReleasedEpisodeIds,
                compiledEpisodeIds: index.EpisodeIds);

        Assert.Equal([first, second], Resolve(new HashSet<int> { first, second }).Select(x => x.EpisodeId));
        Assert.Equal([second], Resolve(new HashSet<int> { second }).Select(x => x.EpisodeId));
        Assert.Empty(Resolve(new HashSet<int>()));

        var emptyCatalog = Array.Empty<StoryChapter>();
        var emptyIndex = StoryUnlockPolicy.CompileCatalogIndex(emptyCatalog, null);
        Assert.Empty(StoryUnlockPolicy.Resolve(
            NewPlayer(20), emptyCatalog, [], new HashSet<int>(), new HashSet<int> { first },
            directActiveEventView: true,
            compiledRules: emptyIndex.Rules,
            compiledReleasedEpisodeIds: emptyIndex.ReleasedEpisodeIds,
            compiledEpisodeIds: emptyIndex.EpisodeIds));
    }

    private static StoryChapter CharacterStoryChapter(int variationId, int episodeCount)
    {
        var chapterId = 200000 + variationId;
        return new StoryChapter(
            chapterId,
            "角色剧情",
            true,
            Enumerable.Range(0, episodeCount)
                .Select(index => new StoryEpisode(
                    chapterId * 100 + index,
                    chapterId,
                    $"StoryData/{chapterId * 100 + index}",
                    100 + index * 10,
                    $"第{index + 1}话",
                    true))
                .ToArray());
    }

    private static PlayerRecord NewPlayer(int checkpoint) =>
        new(
            1001,
            "unlock-device",
            "alias",
            "unlock-user",
            "crypto",
            "access",
            "session",
            true,
            1,
            null,
            checkpoint,
            false,
            []);

    private static StoryProgress NewProgress(int episodeId, bool completed) =>
        new(
            1001,
            episodeId,
            completed ? 1 : 0,
            completed,
            completed ? DateTimeOffset.UtcNow : null,
            DateTimeOffset.UtcNow);

    private static string FindEventStoryArchivePath()
    {
        var outputPath = Path.Combine(AppContext.BaseDirectory, "Content", RecoveredEventStoryArchive.FileName);
        if (File.Exists(outputPath))
        {
            return outputPath;
        }

        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventStoryArchive.FileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventStoryArchive.FileName}.");
    }

    private sealed class CountingReadOnlyList<T>(IReadOnlyList<T> values) : IReadOnlyList<T>
    {
        public int EnumerationCount { get; private set; }

        public int Count => values.Count;

        public T this[int index] => values[index];

        public IEnumerator<T> GetEnumerator()
        {
            EnumerationCount++;
            return values.GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
