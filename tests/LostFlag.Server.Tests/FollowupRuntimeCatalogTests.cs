using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FollowupRuntimeCatalogTests
{
    [Fact]
    public void DesignedFollowupCatalogAndClosureLoadWithClosedStageSets()
    {
        var content = FindContentDirectory();
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(
            content,
            "recovered-followup-events-740.json");
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            content,
            "launch-event-stage-closure-followup-v1.json");

        Assert.Equal(
            new[] { 1, 2, 3, 4, 5 }.Concat(catalog.Groups.Select(group => group.EventGroupId).Where(id => id >= 7)),
            catalog.Groups.Select(group => group.EventGroupId));
        Assert.Equal(catalog.Groups.Where(group => group.EventGroupId >= 7).Select(group => group.EventGroupId),
            closure.Groups.Where(group => group.EventGroupId >= 7).Select(group => group.EventGroupId));
        closure.ValidateAgainst(catalog);
        Assert.Equal(53, closure.Groups.Count);
        Assert.Equal(641, closure.Groups.Sum(group => group.Stages.Count));
        Assert.All(closure.Groups, group => Assert.True(
            closure.IsPublishedStageSetClosed(group.EventGroupId, group.StageIds)));
    }

    [Fact]
    public void AuditedFollowupStagesKeepTheirMasterEventStageBindingsInBothArtifacts()
    {
        var content = FindContentDirectory();
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(
            content,
            "recovered-followup-events-740.json");
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            content,
            "launch-event-stage-closure-followup-v1.json");
        var expected = new Dictionary<int, int>();
        AddExpectedBindings(expected, 5011101, 11101, 16);
        AddExpectedBindings(expected, 5013101, 13101, 8);
        AddExpectedBindings(expected, 5014101, 14101, 16);

        foreach (var (stageId, eventStageId) in expected)
        {
            Assert.True(catalog.TryGetStage(stageId, out var recovered));
            Assert.NotNull(recovered);
            Assert.Equal(eventStageId, recovered!.EventStageId);

            var group = catalog.Groups.Single(candidate => candidate.Stages.Any(stage => stage.StageId == stageId));
            var closureStage = closure.Groups.Single(candidate => candidate.EventGroupId == group.EventGroupId)
                .Stages.Single(stage => stage.StageId == stageId);
            Assert.Equal(eventStageId, closureStage.EventStageId);
        }
    }

    [Fact]
    public void FollowupCandidateProfileBindsHistoricalWindowsAndClosedStages()
    {
        var server = FindServerRoot();
        var configuration = new ConfigurationManager();
        configuration.SetBasePath(server);
        configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        configuration.AddJsonFile("appsettings.FollowupActivitiesCandidate.json", optional: false, reloadOnChange: false);
        configuration.AddRuntimeTierDefaults("FollowupActivitiesCandidate");
        var options = configuration.GetRequiredSection(EventOptions.SectionName).Get<EventOptions>()!;

        Assert.Equal(48, options.Definitions.Count);
        Assert.Contains(options.Definitions, definition => definition.EventGroupId == 15);
        Assert.True(options.HasValidDefinitions());
        Assert.True(options.HasNonOverlappingEnabledWindows());
        Assert.Equal(48, options.Definitions.Count);
        Assert.Equal(new DateTimeOffset(2020, 7, 31, 17, 0, 0, TimeSpan.FromHours(8)), options.ScheduleTime);
    }

    [Fact]
    public void EveryFollowupBattleProgressesFromItsOwnEntryWithoutAnImpossibleStageZero()
    {
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(
            FindContentDirectory(), "recovered-followup-events-740.json");
        var verified = 0;
        foreach (var group in catalog.Groups.Where(group => group.EventGroupId >= 7))
        {
            var cleared = new HashSet<int>();
            foreach (var stage in group.Stages.OrderBy(stage => stage.StageId))
            {
                Assert.True(EventStageUnlockPolicy.IsUnlocked(stage, cleared, new HashSet<int>()),
                    $"Group {group.EventGroupId}, stage {stage.StageId} cannot progress from its own entry.");
                cleared.Add(stage.StageId);
                verified++;
            }
        }
        Assert.Equal(578, verified);
    }

    [Fact]
    public void FollowupDefinitionsBelongToCatalogAndStoryLinksArePublishedTogether()
    {
        var server = FindServerRoot();
        var content = FindContentDirectory();
        var configuration = new ConfigurationManager();
        configuration.SetBasePath(server);
        configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        configuration.AddJsonFile("appsettings.FollowupActivitiesCandidate.json", optional: false, reloadOnChange: false);
        configuration.AddRuntimeTierDefaults("FollowupActivitiesCandidate");
        var options = configuration.GetRequiredSection(EventOptions.SectionName).Get<EventOptions>()!;
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(content, "recovered-followup-events-740.json");

        foreach (var definition in options.Definitions)
        {
            Assert.True(catalog.TryGetGroup(definition.EventGroupId, out var group));
            Assert.NotNull(group);
            Assert.All(definition.PublishedStageIds, stageId =>
                Assert.Contains(group!.Stages, stage => stage.StageId == stageId));
            Assert.All(definition.PublishedEpisodeIds, episodeId =>
                Assert.Contains(group!.Episodes, episode => episode.EpisodeId == episodeId));
            Assert.All(definition.PublishedExhibitionStageIds, exhibitionStageId =>
                Assert.Contains(group!.ExhibitionStages, stage => stage.ExhibitionStageId == exhibitionStageId));

            var publishedEpisodes = definition.PublishedEpisodeIds.ToHashSet();
            var publishedExhibitions = definition.PublishedExhibitionStageIds.ToHashSet();
            Assert.All(group!.ExhibitionStages, stage =>
            {
                Assert.True(StoryExhibitionBattleStages.IsSupported(stage.ExhibitionStageId));
                Assert.Contains(stage.EpisodeId, publishedEpisodes);
            });
            Assert.All(group.Episodes, episode =>
            {
                if (episode.ExhibitionStageId is int exhibitionStageId)
                {
                    Assert.True(StoryExhibitionBattleStages.IsSupported(exhibitionStageId));
                    Assert.Contains(exhibitionStageId, publishedExhibitions);
                }
            });
        }
    }

    [Fact]
    public void FollowupStageRewardsLoadFromTheVerifiedClientRows()
    {
        var content = FindContentDirectory();
        var catalog = RecoveredEventPointCatalog.Load(Path.Combine(
            content,
            RecoveredEventPointCatalog.FileName));

        Assert.Equal(39, RequireRule(catalog, 5009101).RewardUserExperience);
        Assert.Equal(39, RequireRule(catalog, 5009101).RewardUnitExperience);
        Assert.Equal(1000, RequireRule(catalog, 5014101).FirstClearRewardUserExperience);
        Assert.Equal(8, RequireRule(catalog, 5007201).EventGroupId);
        var followupIds = new[]
        {
            Enumerable.Range(5007101, 17), Enumerable.Range(5007201, 17),
            Enumerable.Range(5009101, 16), Enumerable.Range(5011101, 16),
            Enumerable.Range(5013101, 8), Enumerable.Range(5014101, 16)
        }.SelectMany(ids => ids);
        Assert.Equal(90, followupIds.Count(stageId => catalog.TryGetStage(stageId, out _)));
    }

    private static RecoveredEventPointRule RequireRule(RecoveredEventPointCatalog catalog, int stageId)
    {
        Assert.True(catalog.TryGetStage(stageId, out var rule));
        return Assert.IsType<RecoveredEventPointRule>(rule);
    }

    private static void AddExpectedBindings(
        IDictionary<int, int> expected,
        int firstStageId,
        int firstEventStageId,
        int count)
    {
        for (var offset = 0; offset < count; offset++)
        {
            expected.Add(firstStageId + offset, firstEventStageId + offset);
        }
    }

    private static string FindContentDirectory()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "src", "LostFlag.Server", "Content");
                if (File.Exists(Path.Combine(candidate, "recovered-followup-events-740.json")))
                    return candidate;
            }
        }

        throw new DirectoryNotFoundException("The follow-up event content directory was not found.");
    }

    private static string FindServerRoot()
    {
        var content = FindContentDirectory();
        return Directory.GetParent(content)!.FullName;
    }
}
