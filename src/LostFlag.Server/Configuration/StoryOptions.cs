using LostFlag.Server.Storage;

namespace LostFlag.Server.Configuration;

public sealed class StoryOptions
{
    public const string SectionName = "Story";

    /// <summary>
    /// Requires an explicit opt-in before any configured episode can be served.
    /// The default is false so an ID alone cannot publish a story episode.
    /// </summary>
    public bool EnablePublishedEpisodes { get; init; }

    /// <summary>
    /// Episode IDs approved after resource and protocol evidence has been recorded.
    /// </summary>
    public List<int> PublishedEpisodeIds { get; init; } = [];

    /// <summary>
    /// Publishes the recovered story_id=3 archive as replayable historical
    /// story content. This does not publish event stages, shops, points,
    /// or gacha behavior. Completing a published story grants its approved
    /// native reward independently of the live-event window.
    /// </summary>
    public bool EnableEventStoryArchive { get; init; }

    /// <summary>
    /// When enabled, every published episode in the historical archive is
    /// immediately selectable. This applies only to the story archive;
    /// ordinary story and live-event prerequisites remain unchanged.
    /// </summary>
    public bool EnableDirectEventStoryArchiveViewing { get; init; }

    /// <summary>
    /// Publishes every non-empty chapter in the recovered historical archive.
    /// This is intentionally separate from live-event publication: it only
    /// affects story viewing and its completion rewards; it never opens
    /// event stages, shops, points, or gacha content.
    /// </summary>
    public bool EnableAllEventStoryArchiveViewing { get; init; }

    /// <summary>Publishes all recovered character episodes for direct viewing without unit ownership.</summary>
    public bool EnableAllCharacterStoryViewing { get; init; }

    /// <summary>Publishes native Koi-Koi episodes 3-13 with their sequential prerequisites.</summary>
    public bool EnableKoikoiStoryViewing { get; init; }

    /// <summary>Uses native fixed-roster battles for published archive exhibition nodes.</summary>
    public bool EnableEventStoryArchiveBattles { get; init; }

    /// <summary>
    /// Chapter allow-list used when EnableAllEventStoryArchiveViewing is off.
    /// Empty keeps the recovered archive closed in that mode. A chapter enters
    /// this list only after its StoryData, direct resources, client playback
    /// path, and persistence boundary have been accepted.
    /// </summary>
    public List<int> PublishedEventArchiveChapterIds { get; init; } = [];

    public bool IsEpisodePublished(int episodeId) =>
        EnablePublishedEpisodes && PublishedEpisodeIds.Contains(episodeId) ||
        EnableAllCharacterStoryViewing && RecoveredCharacterStoryCatalog.CompleteEntries.Any(e => e.EpisodeId == episodeId) ||
        EnableKoikoiStoryViewing && RecoveredStoryCatalog.KoikoiStoryEpisodeIds.Contains(episodeId);

    public IReadOnlySet<int> GetPublishedEpisodeIds() =>
        (EnablePublishedEpisodes
            ? PublishedEpisodeIds.Where(id => id > 0).ToHashSet()
            : new HashSet<int>())
        .Concat(EnableAllCharacterStoryViewing
            ? RecoveredCharacterStoryCatalog.CompleteEntries.Select(e => e.EpisodeId)
            : [])
        .Concat(EnableKoikoiStoryViewing ? RecoveredStoryCatalog.KoikoiStoryEpisodeIds : [])
        .ToHashSet();

    public IReadOnlySet<int> GetPublishedEventArchiveChapterIds(
        RecoveredEventStoryArchive? archive)
    {
        if (!EnableEventStoryArchive || archive is null)
        {
            return new HashSet<int>();
        }

        var nonEmptyChapters = archive.Chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .Select(chapter => chapter.ChapterId)
            .ToHashSet();
        return EnableAllEventStoryArchiveViewing
            ? nonEmptyChapters
            : PublishedEventArchiveChapterIds
                .Where(nonEmptyChapters.Contains)
                .ToHashSet();
    }

    public IReadOnlySet<int> GetPublishedEventArchiveEpisodeIds(
        RecoveredEventStoryArchive? archive)
    {
        if (archive is null)
        {
            return new HashSet<int>();
        }

        var chapterIds = GetPublishedEventArchiveChapterIds(archive);
        return archive.Chapters
            .Where(chapter => chapterIds.Contains(chapter.ChapterId))
            .SelectMany(chapter => chapter.Episodes)
            .Select(episode => episode.EpisodeId)
            .ToHashSet();
    }
}

public static class StoryPublicationPolicy
{
    /// <summary>
    /// Ordinary story publication remains gated by StoryOptions. Event story
    /// publication is a separate, explicit Events gate and is not schedule
    /// dependent; StoryUnlockService applies the active-event projection.
    /// </summary>
    public static IReadOnlySet<int> GetPublishedEpisodeIds(
        StoryOptions storyOptions,
        EventOptions eventOptions,
        RecoveredEventStoryArchive? eventStoryArchive = null) =>
        storyOptions.GetPublishedEpisodeIds()
            .Concat(storyOptions.GetPublishedEventArchiveEpisodeIds(eventStoryArchive))
            .Concat(eventOptions.GetPublishedEpisodeIds())
            .ToHashSet();
}
