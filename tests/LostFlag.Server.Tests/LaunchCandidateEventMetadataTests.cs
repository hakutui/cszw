using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchCandidateEventMetadataTests
{
    [Fact]
    public void LaunchCandidateDefinitionsMatchRecoveredGroupsAndClosure()
    {
        var configuration = new ConfigurationManager();
        configuration.SetBasePath(FindServerSourceDirectory());
        configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: false);
        configuration.AddJsonFile(
            "appsettings.LaunchCandidate.json",
            optional: false,
            reloadOnChange: false);
        configuration.AddRuntimeTierDefaults("LaunchCandidate");

        var options = configuration.GetRequiredSection(EventOptions.SectionName)
            .Get<EventOptions>()
            ?? throw new InvalidOperationException("Could not bind LaunchCandidate event configuration.");
        var serverDirectory = FindServerSourceDirectory();
        var catalog = RecoveredEventCatalog.LoadFromContentRoot(
            Path.Combine(serverDirectory, "Content"),
            options.RecoveredCatalogFileName);
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            Path.Combine(serverDirectory, "Content"),
            options.LaunchStageClosureFileName);

        closure.ValidateAgainst(catalog);
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, options.Definitions.Select(definition => definition.EventGroupId));
        Assert.All(options.Definitions, definition => Assert.Equal(TimeSpan.FromDays(7), definition.EndsAt - definition.StartsAt));
        Assert.True(options.HasNonOverlappingEnabledWindows());

        var expected = new Dictionary<int, (int TopGroupId, int StageCount, int ExhibitionCount, int EpisodeCount)>
        {
            [1] = (101, 15, 4, 18),
            [2] = (201, 9, 0, 0),
            [3] = (303, 15, 6, 22),
            [4] = (401, 9, 0, 0),
            [5] = (501, 15, 8, 25)
        };

        foreach (var definition in options.Definitions)
        {
            var counts = expected[definition.EventGroupId];
            Assert.Equal(counts.TopGroupId, definition.EventTopGroupId);
            Assert.True(catalog.TryGetGroup(definition.EventGroupId, out var group));
            Assert.NotNull(group);
            Assert.Equal(
                group!.Stages.Select(stage => stage.StageId),
                definition.PublishedStageIds);
            Assert.Equal(
                group.ExhibitionStages.Select(stage => stage.ExhibitionStageId),
                definition.PublishedExhibitionStageIds);
            Assert.Equal(
                group.Episodes.Select(episode => episode.EpisodeId),
                definition.PublishedEpisodeIds);
            Assert.Equal(counts.StageCount, definition.PublishedStageIds.Count);
            Assert.Equal(counts.ExhibitionCount, definition.PublishedExhibitionStageIds.Count);
            Assert.Equal(counts.EpisodeCount, definition.PublishedEpisodeIds.Count);

            Assert.True(closure.IsPublishedStageSetClosed(
                definition.EventGroupId,
                definition.PublishedStageIds));
        }
    }

    private static string FindServerSourceDirectory()
    {
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(candidate, "appsettings.json")))
                {
                    return candidate;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the LostFlag.Server source directory.");
    }
}
