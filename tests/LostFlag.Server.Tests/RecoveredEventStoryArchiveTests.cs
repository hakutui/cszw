using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RecoveredEventStoryArchiveTests
{
    [Fact]
    public void LoadsExactStory3CountsAndKnownDiagnostics()
    {
        var archive = RecoveredEventStoryArchive.Load(FindArchivePath());
        Assert.Equal(45, archive.Chapters.Count);
        Assert.Equal(639, archive.TotalEpisodeCount);
        Assert.Equal(63, archive.TotalValidEventChapterLinkCount);
        Assert.Equal(51, archive.TotalExhibitionCount);
        Assert.Equal(new[] { 321, 401 }, archive.InvalidEventChapterReferences.Select(x => x.EventId).ToArray());
        Assert.Equal(new[] { 303200, 304000 }, archive.InvalidEventChapterReferences.Select(x => x.ChapterId).ToArray());
        Assert.False(archive.TryGetEventChapterLink(321, out _));
        Assert.False(archive.TryGetEventChapterLink(401, out _));
    }

    [Fact]
    public void ResolvesEpisodeExhibitionLinksAndStaticFields()
    {
        var archive = RecoveredEventStoryArchive.Load(FindArchivePath());
        var linked = archive.Chapters.SelectMany(x => x.Episodes).Where(x => x.ExhibitionStageId.HasValue).ToArray();
        Assert.Equal(51, linked.Length);
        Assert.Equal(51, linked.Select(x => x.ExhibitionStageId!.Value).Distinct().Count());
        foreach (var episode in linked)
        {
            Assert.True(archive.TryGetExhibition(episode.ExhibitionStageId!.Value, out var exhibition));
            Assert.NotNull(exhibition);
            Assert.Equal(episode.EpisodeId, exhibition!.EpisodeId);
            Assert.NotEmpty(exhibition.FixedRoster);
            Assert.NotEmpty(exhibition.EnemyPositions);
            Assert.Equal(9, exhibition.EnemySlots.Count);
            Assert.True(exhibition.TimeLimitSeconds > 0);
        }
    }

    [Fact]
    public void SnapshotStoryDataBoundaryContainsOnlyExhibitionGaps()
    {
        var archive = RecoveredEventStoryArchive.Load(FindArchivePath());
        var coverage = archive.StoryDataCoverage;

        Assert.Equal(1278, coverage.ExpectedKeys);
        Assert.Equal(1184, coverage.PresentKeys);
        Assert.Equal(94, coverage.MissingKeys);
        Assert.Equal(47, coverage.MissingCompletePairs);
        Assert.Equal(0, coverage.MissingNonExhibitionEpisodes);
        Assert.Equal(4, coverage.PresentExhibitionPairs);
        Assert.Equal(47, coverage.MissingExhibitionEpisodeIds.Distinct().Count());
        Assert.All(
            coverage.MissingExhibitionEpisodeIds,
            episodeId =>
            {
                Assert.True(archive.TryGetEpisode(episodeId, out var episode));
                Assert.NotNull(episode?.ExhibitionStageId);
            });
    }

    [Fact]
    public void DirectResourceCoverageUsesOfficialManifestCompanionBundlesAndRetainsPublicationGate()
    {
        var archive = RecoveredEventStoryArchive.Load(FindArchivePath());
        var coverage = archive.DirectResourceCoverage;

        Assert.Equal(588, coverage.AuditedNonExhibitionEpisodeCount);
        Assert.Equal(0, coverage.EpisodesWithMissingKeys);
        Assert.Equal(0, coverage.ChaptersWithMissingKeys);
        Assert.Equal(0, coverage.AmbiguousKeyCount);
        Assert.Empty(coverage.MissingResourceKeys);
        Assert.Equal(
            archive.Chapters
                .Where(chapter => chapter.Episodes.Count > 0)
                .Select(chapter => chapter.ChapterId)
                .Order(),
            coverage.DirectResourceCandidateChapterIds);
        Assert.Contains("intentionally has no material bundle", coverage.Classification, StringComparison.Ordinal);
        Assert.Contains("not sufficient", coverage.Classification, StringComparison.Ordinal);
    }

    private static string FindArchivePath()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var dir = new DirectoryInfo(start); dir is not null; dir = dir.Parent)
            {
                var output = Path.Combine(dir.FullName, "Content", RecoveredEventStoryArchive.FileName);
                if (File.Exists(output)) return output;
                var source = Path.Combine(dir.FullName, "src", "LostFlag.Server", "Content", RecoveredEventStoryArchive.FileName);
                if (File.Exists(source)) return source;
            }
        }
        throw new FileNotFoundException(RecoveredEventStoryArchive.FileName);
    }

}
