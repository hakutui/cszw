using System.Text;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RecoveredEventCatalogTests
{
    [Fact]
    public void LoadIndexesTheCompleteStaticCatalog()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());

        Assert.Equal(5, catalog.Groups.Count);
        Assert.Equal(65, catalog.TotalEpisodeCount);
        Assert.Equal(63, catalog.TotalStageCount);
        Assert.Equal(18, catalog.TotalExhibitionStageCount);
        Assert.Equal(6, catalog.TotalExpeditionGroupCount);
        Assert.Equal([18, 0, 22, 0, 25], catalog.Groups.Select(group => group.Episodes.Count));
        Assert.Equal([15, 9, 15, 9, 15], catalog.Groups.Select(group => group.Stages.Count));

        Assert.True(catalog.TryGetGroup(3, out var groupThree));
        Assert.NotNull(groupThree);
        Assert.Equal(303, groupThree.EventTopGroupId);
        Assert.Equal(Enumerable.Range(5003101, 15), groupThree.Stages.Select(stage => stage.StageId));

        Assert.True(catalog.TryGetTopGroup(401, out var groupFour));
        Assert.NotNull(groupFour);
        Assert.Equal(4, groupFour.EventGroupId);
        Assert.True(catalog.MatchesGroupMapping(4, 401));
        Assert.False(catalog.MatchesGroupMapping(4, 402));

        foreach (var (episodeId, eventGroupId) in new[]
                 {
                     (30010001, 1),
                     (30030001, 3),
                     (30050001, 5)
                 })
        {
            Assert.True(catalog.TryGetGroupByEpisode(episodeId, out var episodeGroup));
            Assert.NotNull(episodeGroup);
            Assert.Equal(eventGroupId, episodeGroup.EventGroupId);
        }

        Assert.False(catalog.TryGetGroupByEpisode(10010001, out _));

        Assert.True(catalog.TryGetEpisode(30010002, out var storyBattleEpisode));
        Assert.NotNull(storyBattleEpisode);
        Assert.Equal(300001, storyBattleEpisode.ExhibitionStageId);
        Assert.True(catalog.TryGetExhibitionStage(300001, out var exhibition));
        Assert.NotNull(exhibition);
        Assert.Equal(30010002, exhibition.EpisodeId);
        Assert.Equal(140003, exhibition.FieldBackgroundId);
        Assert.Equal(5001, exhibition.BgmPath);
        Assert.Equal(90, exhibition.TimeLimitSeconds);
        Assert.Equal(630010001, exhibition.EnemyDeckId);
        Assert.Equal([(1, 201), (2, 101), (3, 901)], exhibition.FixedRoster.Select(unit => (unit.Position, unit.UnitId)));
        Assert.All(exhibition.FixedRoster, unit =>
        {
            Assert.Equal(5, unit.Level);
            Assert.Equal(1, unit.UnitRank);
        });
        Assert.Equal([2, 3], exhibition.EnemyPositions);

        Assert.Equal(
            [300001, 300002, 300003, 300004],
            catalog.Groups.Single(group => group.EventGroupId == 1)
                .ExhibitionStages.Select(stage => stage.ExhibitionStageId));
        Assert.Equal(
            [300005, 300006, 300007, 300008, 300009, 300010],
            groupThree.ExhibitionStages.Select(stage => stage.ExhibitionStageId));
        Assert.Equal(
            [300011, 300012, 300013, 300014, 300015, 300016, 300017, 300018],
            catalog.Groups.Single(group => group.EventGroupId == 5)
                .ExhibitionStages.Select(stage => stage.ExhibitionStageId));

        Assert.True(catalog.TryGetEpisode(30030021, out var groupThreeBattleEpisode));
        Assert.Equal(300010, groupThreeBattleEpisode!.ExhibitionStageId);
        Assert.True(catalog.TryGetExhibitionStage(300010, out var groupThreeBattle));
        Assert.NotNull(groupThreeBattle);
        Assert.Equal(30030021, groupThreeBattle.EpisodeId);
        Assert.Equal([(1, 101), (2, 6201), (3, 5801), (5, 4801)],
            groupThreeBattle.FixedRoster.Select(unit => (unit.Position, unit.UnitId)));
        Assert.Equal([2], groupThreeBattle.EnemyPositions);

        Assert.True(catalog.TryGetEpisode(30050024, out var groupFiveBattleEpisode));
        Assert.Equal(300018, groupFiveBattleEpisode!.ExhibitionStageId);
        Assert.True(catalog.TryGetExhibitionStage(300018, out var groupFiveBattle));
        Assert.NotNull(groupFiveBattle);
        Assert.Equal(30050024, groupFiveBattle.EpisodeId);
        Assert.Equal([(2, 6001)], groupFiveBattle.FixedRoster.Select(unit => (unit.Position, unit.UnitId)));
        Assert.Equal([2], groupFiveBattle.EnemyPositions);

        Assert.True(catalog.TryGetStage(5003114, out var stage));
        Assert.NotNull(stage);
        Assert.Equal(500311401, stage.EnemyDeck.EnemyDeckId);
        Assert.Equal(9, stage.EnemyDeck.Slots.Count);
        Assert.Equal(3, stage.RawUnlockConditionTuples.Count);

        Assert.True(catalog.TryGetEpisode(30030022, out var episode));
        Assert.NotNull(episode);
        Assert.Equal(300300, episode.ChapterId);
        Assert.Equal(310, episode.SortNo);
        Assert.Equal("第22話", episode.Name);
        Assert.Equal("0", episode.ScriptPath);
        Assert.Equal("unknown", episode.ResourceState);
        Assert.False(episode.IsFirstEpisode);

        Assert.True(catalog.TryGetRelatedEvent(42, out var relatedEvent));
        Assert.NotNull(relatedEvent);
        Assert.Equal(30, relatedEvent.EventType);

        Assert.True(catalog.TryGetExpedition(500211, out var expedition));
        Assert.NotNull(expedition);
        Assert.Equal(22, expedition.EventId);
        Assert.Equal([50001, 50002, 50003], expedition.RequestIds);
    }

    [Fact]
    public void LoadPreservesP1FourthStagePrerequisitesDeckAndStoryChain()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());

        Assert.True(catalog.TryGetStage(5001104, out var stage));
        Assert.NotNull(stage);
        Assert.Equal(13, stage.Cost);
        Assert.Equal(
            [
                new RecoveredUnlockCondition(4104, 5001103, 1),
                new RecoveredUnlockCondition(4203, 30010008, 0)
            ],
            stage.RawUnlockConditionTuples.Where(condition => condition.Type != 0));
        Assert.Equal(500110400, stage.EnemyDeck.EnemyDeckId);
        Assert.Equal(
            [(1, 4100010), (3, 4100010), (5, 4100011)],
            stage.EnemyDeck.Slots
                .Where(slot => slot.EnemyId != 0)
                .Select(slot => (slot.Slot, slot.EnemyId)));

        Assert.True(catalog.TryGetEpisode(30010006, out var episodeSix));
        Assert.True(catalog.TryGetEpisode(30010007, out var episodeSeven));
        Assert.True(catalog.TryGetEpisode(30010008, out var episodeEight));
        Assert.NotNull(episodeSix);
        Assert.NotNull(episodeSeven);
        Assert.NotNull(episodeEight);
        foreach (var episodeId in new[] { 30010006, 30010007, 30010008 })
        {
            Assert.True(catalog.TryGetGroupByEpisode(episodeId, out var episodeGroup));
            Assert.NotNull(episodeGroup);
            Assert.Equal(1, episodeGroup.EventGroupId);
        }

        Assert.True(episodeSix.SortNo < episodeSeven.SortNo);
        Assert.True(episodeSeven.SortNo < episodeEight.SortNo);
        Assert.Equal(300003, episodeEight.ExhibitionStageId);
        Assert.True(catalog.TryGetExhibitionStage(300003, out var exhibition));
        Assert.NotNull(exhibition);
        Assert.Equal(30010008, exhibition.EpisodeId);
    }

    [Fact]
    public void LoadPreservesP1FifthStagePrerequisitesDeckAndStoryChain()
    {
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());

        Assert.True(catalog.TryGetStage(5001105, out var stage));
        Assert.NotNull(stage);
        Assert.Equal(14, stage.Cost);
        Assert.Equal(
            [
                new RecoveredUnlockCondition(4104, 5001104, 1),
                new RecoveredUnlockCondition(4203, 30010009, 0)
            ],
            stage.RawUnlockConditionTuples.Where(condition => condition.Type != 0));
        Assert.Equal(500110500, stage.EnemyDeck.EnemyDeckId);
        Assert.Equal(
            [(2, 4100013), (3, 4100012), (4, 4100014)],
            stage.EnemyDeck.Slots
                .Where(slot => slot.EnemyId != 0)
                .Select(slot => (slot.Slot, slot.EnemyId)));

        Assert.True(catalog.TryGetEpisode(30010008, out var episodeEight));
        Assert.True(catalog.TryGetEpisode(30010009, out var episodeNine));
        Assert.NotNull(episodeEight);
        Assert.NotNull(episodeNine);
        Assert.True(episodeEight.SortNo < episodeNine.SortNo);
        Assert.Null(episodeNine.ExhibitionStageId);
    }

    [Fact]
    public void LoadRejectsInvalidUtf8()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lost-flag-event-catalog-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllBytes(path, [0xc3, 0x28]);

            Assert.Throws<DecoderFallbackException>(() => RecoveredEventCatalog.Load(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void LoadRejectsInventedEconomicEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lost-flag-event-catalog-{Guid.NewGuid():N}.json");
        try
        {
            var original = File.ReadAllText(FindCatalogPath(), Encoding.UTF8);
            var modified = original.Replace(
                "\"event_rewards\": [],",
                "\"event_rewards\": [{}],",
                StringComparison.Ordinal);
            Assert.NotEqual(original, modified);
            File.WriteAllText(path, modified, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            var exception = Assert.Throws<InvalidOperationException>(() => RecoveredEventCatalog.Load(path));

            Assert.Contains("event_rewards must remain empty", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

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

        throw new FileNotFoundException(
            $"Could not find {RecoveredEventCatalog.FileName} in test output or the repository source tree.");
    }
}
