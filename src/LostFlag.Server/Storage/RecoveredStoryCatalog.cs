namespace LostFlag.Server.Storage;

public static class RecoveredStoryCatalog
{
    public const int PrologueChapterId = 100000;

    public static IReadOnlyList<int> PrologueEpisodeIds { get; } =
        Array.AsReadOnly(CatalogInput.Read<int[]>("story-introduction"));

    public const int ChapterOneId = 100100;

    public const int ChapterOneEpisodeOneId = 10010001;

    public const int FirstStoryEventChapterId = 300100;

    public const int FirstStoryEventEpisodeOneId = 30010001;

    public const int FirstStoryEventEpisodeCount = 18;

    public const int ThirdStoryEventChapterId = 300300;

    public const int ThirdStoryEventEpisodeOneId = 30030001;

    public const int ThirdStoryEventEpisodeCount = 22;

    public const int FifthStoryEventChapterId = 300500;

    public const int FifthStoryEventEpisodeOneId = 30050001;

    public const int FifthStoryEventEpisodeCount = 25;

    private static readonly IReadOnlyList<int> FirstStoryEventEpisodeIds =
        BuildSequentialEpisodeIds(
            FirstStoryEventEpisodeOneId,
            FirstStoryEventEpisodeCount);

    private static readonly IReadOnlyList<int> ThirdStoryEventEpisodeIds =
        BuildSequentialEpisodeIds(
            ThirdStoryEventEpisodeOneId,
            ThirdStoryEventEpisodeCount);

    private static readonly IReadOnlyList<int> FifthStoryEventEpisodeIds =
        BuildSequentialEpisodeIds(
            FifthStoryEventEpisodeOneId,
            FifthStoryEventEpisodeCount);

    private static readonly IReadOnlySet<int> StoryEventRootEpisodeIds =
        new HashSet<int>
        {
            FirstStoryEventEpisodeOneId,
            ThirdStoryEventEpisodeOneId,
            FifthStoryEventEpisodeOneId
        };

    private static readonly IReadOnlySet<int> StoryEventEpisodeIds =
        FirstStoryEventEpisodeIds
            .Concat(ThirdStoryEventEpisodeIds)
            .Concat(FifthStoryEventEpisodeIds)
            .ToHashSet();

    public static IReadOnlySet<int> BaseChapterIds { get; } =
        RecoveredMainlineCatalog.ChapterIds
            .Append(PrologueChapterId)
            .ToHashSet();

    // Master/episodes marks these two Koi-Koi introductions is_default_read=1.
    // They replay through StoryChapterSelectController rather than ordinary
    // story completion, and have no reward or server-owned story progress.
    public static IReadOnlyList<int> KoikoiTutorialReplayEpisodeIds { get; } =
        [40010001, 40010002];

    public const int KoikoiChapterId = 400100;
    public const int KoikoiFirstStoryEpisodeId = 40010003;

    // Native Master/episodes: episode 3 has no prerequisite; episodes 4-13
    // require the preceding episode (condition type 4203). Each grants 50 jewels.
    public static IReadOnlyList<int> KoikoiStoryEpisodeIds { get; } =
        BuildSequentialEpisodeIds(KoikoiFirstStoryEpisodeId, 11);

    public static IReadOnlySet<int> StoryEventChapterIds { get; } =
        new HashSet<int>
        {
            FirstStoryEventChapterId,
            ThirdStoryEventChapterId,
            FifthStoryEventChapterId
        };

    public static IReadOnlySet<int> CharacterStoryChapterIds { get; } =
        RecoveredCharacterStoryCatalog.CompleteEntries
            .Select(story => story.ChapterId)
            .ToHashSet();

    private static readonly IReadOnlyList<StoryChapter> BaseTemplates =
    [
        CreateChapter(
            PrologueChapterId,
            "序章",
            PrologueEpisodeIds),
        .. RecoveredMainlineCatalog.Chapters
            .Select(chapter => CreateChapter(chapter.ChapterId, chapter.Title, chapter.EpisodeIds))
    ];

    private static readonly IReadOnlyList<StoryChapter> StoryEventTemplates =
    [
        CreateChapter(
            FirstStoryEventChapterId,
            FormattableString.Invariant($"活动章节 {FirstStoryEventChapterId}"),
            FirstStoryEventEpisodeIds),
        CreateChapter(
            ThirdStoryEventChapterId,
            FormattableString.Invariant($"活动章节 {ThirdStoryEventChapterId}"),
            ThirdStoryEventEpisodeIds),
        CreateChapter(
            FifthStoryEventChapterId,
            FormattableString.Invariant($"活动章节 {FifthStoryEventChapterId}"),
            FifthStoryEventEpisodeIds)
    ];

    private static readonly IReadOnlyList<StoryChapter> Templates =
        BaseTemplates
            .Concat(StoryEventTemplates)
            .Append(new StoryChapter(KoikoiChapterId, "花札 第1章", false,
                KoikoiStoryEpisodeIds.Select((id, index) => new StoryEpisode(
                    id, KoikoiChapterId, $"StoryData/{id}", 130 + index * 10,
                    $"第{index + 3}话", false)).ToArray()))
            .Concat(
                RecoveredCharacterStoryCatalog.CompleteEntries
                    .GroupBy(story => story.ChapterId)
                    .Select(
                        stories => new StoryChapter(
                            stories.Key,
                            stories.First().ChapterTitle,
                            false,
                            stories.Select(story => new StoryEpisode(
                                    story.EpisodeId,
                                    story.ChapterId,
                                    $"StoryData/{story.EpisodeId}",
                                    story.EpisodeSortOrder,
                                    story.EpisodeTitle,
                                    false)).ToArray())))
            .ToArray();

    private static readonly IReadOnlySet<int> ChapterIds = Templates
        .Select(chapter => chapter.ChapterId)
        .ToHashSet();

    private static readonly IReadOnlySet<int> EpisodeIds = Templates
        .SelectMany(chapter => chapter.Episodes)
        .Select(episode => episode.EpisodeId)
        .ToHashSet();

    public static IReadOnlyList<StoryChapter> Build(
        IReadOnlySet<int>? releasedEpisodeIds = null,
        RecoveredEventStoryArchive? eventStoryArchive = null)
    {
        releasedEpisodeIds ??= new HashSet<int>();
        var chapters = Templates
            .Select(
                chapter =>
                {
                    var episodes = chapter.Episodes
                        .Select(
                            episode => episode with
                            {
                                IsReleased = releasedEpisodeIds.Contains(episode.EpisodeId)
                            })
                        .ToArray();
                    return chapter with
                    {
                        IsReleased = episodes.Any(episode => episode.IsReleased),
                        Episodes = episodes
                    };
                })
            .ToList();
        if (eventStoryArchive is not null)
        {
            var archiveChapterIds = eventStoryArchive.Chapters
                .Where(chapter => chapter.Episodes.Count > 0)
                .Select(chapter => chapter.ChapterId)
                .ToHashSet();
            chapters.RemoveAll(chapter => archiveChapterIds.Contains(chapter.ChapterId));
            chapters.AddRange(eventStoryArchive.BuildStoryChapters(releasedEpisodeIds));
        }

        return chapters
            .OrderBy(chapter => chapter.ChapterId)
            .ToArray();
    }

    public static bool ContainsChapter(
        int chapterId,
        RecoveredEventStoryArchive? eventStoryArchive = null) =>
        ChapterIds.Contains(chapterId) ||
        (eventStoryArchive?.TryGetChapter(chapterId, out _) ?? false);

    public static bool ContainsEpisode(
        int episodeId,
        RecoveredEventStoryArchive? eventStoryArchive = null) =>
        EpisodeIds.Contains(episodeId) ||
        (eventStoryArchive?.TryGetEpisode(episodeId, out _) ?? false);

    public static bool IsStoryEventRootEpisode(int episodeId) =>
        StoryEventRootEpisodeIds.Contains(episodeId);

    public static bool IsStoryEventEpisode(int episodeId) =>
        StoryEventEpisodeIds.Contains(episodeId);

    public static int[] GetStoryEventRootEpisodeIds() =>
        StoryEventRootEpisodeIds.Order().ToArray();

    public static int[] GetStoryEventEpisodeIds() =>
        StoryEventEpisodeIds.Order().ToArray();

    public static int[] GetEpisodeIds(
        RecoveredEventStoryArchive? eventStoryArchive = null) =>
        EpisodeIds
            .Concat(
                eventStoryArchive?.Chapters
                    .SelectMany(chapter => chapter.Episodes)
                    .Select(episode => episode.EpisodeId) ?? [])
            .Distinct()
            .Order()
            .ToArray();

    private static IReadOnlyList<int> BuildSequentialEpisodeIds(
        int firstEpisodeId,
        int count) =>
        Enumerable.Range(0, count)
            .Select(offset => firstEpisodeId + offset)
            .ToArray();

    private static StoryChapter CreateChapter(
        int chapterId,
        string title,
        IReadOnlyList<int> episodeIds)
    {
        var episodes = episodeIds
            .Select(
                (episodeId, index) => new StoryEpisode(
                    episodeId,
                    chapterId,
                    $"StoryData/{episodeId}",
                    100 + (index * 10),
                    $"第{index + 1}話",
                    false))
            .ToArray();
        return new StoryChapter(chapterId, title, false, episodes);
    }
}
