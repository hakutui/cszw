using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryOptionsTests
{
    [Fact]
    public async Task PublicationRequiresTheExplicitEnableSwitch()
    {
        var options = new StoryOptions
        {
            PublishedEpisodeIds = [RecoveredStoryCatalog.ChapterOneEpisodeOneId]
        };
        var store = new InMemoryStoryStore(options.GetPublishedEpisodeIds());

        var chapters = await store.ListChaptersAsync(CancellationToken.None);
        var chapter = chapters.Single(
            value => value.ChapterId == RecoveredStoryCatalog.ChapterOneId);

        Assert.False(options.IsEpisodePublished(RecoveredStoryCatalog.ChapterOneEpisodeOneId));
        Assert.False(chapter.IsReleased);
        Assert.All(chapter.Episodes, episode => Assert.False(episode.IsReleased));
    }

    [Fact]
    public async Task EnabledAllowListPublishesOnlyTheConfiguredEpisode()
    {
        var options = new StoryOptions
        {
            EnablePublishedEpisodes = true,
            PublishedEpisodeIds = [RecoveredStoryCatalog.ChapterOneEpisodeOneId]
        };
        var store = new InMemoryStoryStore(options.GetPublishedEpisodeIds());

        var chapters = await store.ListChaptersAsync(CancellationToken.None);
        var chapter = chapters.Single(
            value => value.ChapterId == RecoveredStoryCatalog.ChapterOneId);
        var published = Assert.Single(chapter.Episodes, episode => episode.IsReleased);

        Assert.True(chapter.IsReleased);
        Assert.Equal(RecoveredStoryCatalog.ChapterOneEpisodeOneId, published.EpisodeId);
        Assert.All(
            chapter.Episodes.Where(
                episode => episode.EpisodeId != RecoveredStoryCatalog.ChapterOneEpisodeOneId),
            episode => Assert.False(episode.IsReleased));
    }

    [Fact]
    public void EventArchiveRequiresAnExplicitChapterAllowList()
    {
        var archive = RecoveredEventStoryArchive.Load(FindEventStoryArchivePath());
        var options = new StoryOptions
        {
            EnableEventStoryArchive = true
        };

        Assert.Empty(options.GetPublishedEventArchiveChapterIds(archive));
        Assert.Empty(options.GetPublishedEventArchiveEpisodeIds(archive));
    }

    [Fact]
    public void EventArchivePublishesOnlyExplicitNonEmptyChapters()
    {
        var archive = RecoveredEventStoryArchive.Load(FindEventStoryArchivePath());
        var options = new StoryOptions
        {
            EnableEventStoryArchive = true,
            PublishedEventArchiveChapterIds = [300900]
        };

        Assert.Equal([300900], options.GetPublishedEventArchiveChapterIds(archive));
        Assert.Equal(
            archive.Chapters.Single(chapter => chapter.ChapterId == 300900)
                .Episodes.Select(episode => episode.EpisodeId).Order(),
            options.GetPublishedEventArchiveEpisodeIds(archive).Order());
    }

    [Fact]
    public void AllEventArchiveViewingPublishesEveryNonEmptyChapterWithoutAllowList()
    {
        var archive = RecoveredEventStoryArchive.Load(FindEventStoryArchivePath());
        var options = new StoryOptions
        {
            EnableEventStoryArchive = true,
            EnableAllEventStoryArchiveViewing = true
        };

        var publishedChapterIds = options.GetPublishedEventArchiveChapterIds(archive);
        var publishedEpisodeIds = options.GetPublishedEventArchiveEpisodeIds(archive);

        Assert.Equal(
            archive.Chapters
                .Where(chapter => chapter.Episodes.Count > 0)
                .Select(chapter => chapter.ChapterId)
                .Order(),
            publishedChapterIds.Order());
        Assert.Equal(639, publishedEpisodeIds.Count);
    }

    [Fact]
    public void PublicBetaDirectArchiveViewingPublishesEveryPlayableArchiveEpisode()
    {
        var archive = RecoveredEventStoryArchive.Load(FindEventStoryArchivePath());
        var playableChapters = archive.Chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .ToArray();
        var playableChapterIds = playableChapters
            .Select(chapter => chapter.ChapterId)
            .ToArray();
        var playableEpisodeIds = playableChapters
            .SelectMany(chapter => chapter.Episodes)
            .Select(episode => episode.EpisodeId)
            .ToHashSet();
        var settings = JsonNode.Parse(File.ReadAllText(FindServerFile("appsettings.PublicBeta.json")))!;
        var configuredChapterIds = settings["Story"]!["PublishedEventArchiveChapterIds"]!
            .AsArray()
            .Select(node => node!.GetValue<int>())
            .ToList();
        var options = new StoryOptions
        {
            EnableEventStoryArchive = true,
            EnableDirectEventStoryArchiveViewing = true,
            EnableAllEventStoryArchiveViewing = true,
            PublishedEventArchiveChapterIds = configuredChapterIds
        };

        var publishedChapterIds = options.GetPublishedEventArchiveChapterIds(archive);
        var publishedEpisodeIds = options.GetPublishedEventArchiveEpisodeIds(archive);

        Assert.Equal(44, playableChapterIds.Length);
        Assert.Equal(639, playableEpisodeIds.Count);
        Assert.Equal(playableChapterIds.Order(), publishedChapterIds.Order());
        Assert.Equal(playableEpisodeIds.Order(), publishedEpisodeIds.Order());
        Assert.DoesNotContain(308000, publishedChapterIds);
        Assert.DoesNotContain(303200, publishedChapterIds);
        Assert.DoesNotContain(304000, publishedChapterIds);
    }

    private static string FindEventStoryArchivePath()
        => FindServerFile(Path.Combine("Content", RecoveredEventStoryArchive.FileName));

    private static string FindServerFile(string relativePath)
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var path = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    relativePath);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        throw new FileNotFoundException($"Could not find server file {relativePath}.");
    }
}
