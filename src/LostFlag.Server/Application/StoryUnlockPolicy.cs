using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed record UserEpisodeState(int EpisodeId, bool IsRead);

public sealed record StoryUnlockRule(
    int EpisodeId,
    int? RequiredStageId,
    int? RequiredPreviousEpisodeId,
    int? RequiredCharacterVariationId = null);

internal sealed record StoryUnlockCatalogIndex(
    IReadOnlyList<StoryUnlockRule> Rules,
    IReadOnlySet<int> EpisodeIds,
    IReadOnlySet<int> ReleasedEpisodeIds);

public static class StoryUnlockPolicy
{
    public const int FirstTutorialCompletedCheckpoint = 20;

    // Native mainline chapters 1-12. The shipped unlock chain is strictly linear
    // across the whole mainline, so the previous-episode requirement follows the
    // ordered episode list and only the stage gates carry explicit data.
    private static readonly IReadOnlyList<StoryUnlockRule> MainlineRules =
        RecoveredMainlineCatalog.EpisodeIds
            .Select(
                (episodeId, index) => new StoryUnlockRule(
                    episodeId,
                    RecoveredMainlineCatalog.StageGates.TryGetValue(episodeId, out var stageId)
                        ? stageId
                        : null,
                    index == 0
                        ? null
                        : RecoveredMainlineCatalog.EpisodeIds[index - 1]))
            .ToArray();

    private static readonly IReadOnlyList<StoryUnlockRule> StoryEventRules =
        CreateSequentialEventRules(
                RecoveredStoryCatalog.FirstStoryEventEpisodeOneId,
                RecoveredStoryCatalog.FirstStoryEventEpisodeCount)
            .Concat(
                CreateSequentialEventRules(
                    RecoveredStoryCatalog.ThirdStoryEventEpisodeOneId,
                    RecoveredStoryCatalog.ThirdStoryEventEpisodeCount))
            .Concat(
                CreateSequentialEventRules(
                    RecoveredStoryCatalog.FifthStoryEventEpisodeOneId,
                    RecoveredStoryCatalog.FifthStoryEventEpisodeCount))
            .ToArray();

    public static IReadOnlyList<StoryUnlockRule> GetMainlineRules() => MainlineRules;

    public static IReadOnlyList<StoryUnlockRule> GetStoryEventRules() => StoryEventRules;

    /// <summary>
    /// Compiles the immutable rule plan and released-episode index for a story
    /// catalog. The catalog and archive are owned by the application and must
    /// not be mutated after the index is compiled. Keeping this separate lets
    /// the request path reuse catalog data without changing player-dependent
    /// unlock decisions.
    /// </summary>
    internal static StoryUnlockCatalogIndex CompileCatalogIndex(
        IReadOnlyList<StoryChapter> catalog,
        RecoveredEventStoryArchive? eventStoryArchive)
    {
        var episodeIndexes = BuildEpisodeIndexes(catalog);
        return new(
            BuildRules(catalog, eventStoryArchive),
            episodeIndexes.EpisodeIds,
            episodeIndexes.ReleasedEpisodeIds);
    }

    public static IReadOnlyList<UserEpisodeState> Resolve(
        PlayerRecord player,
        IReadOnlyList<StoryChapter> catalog,
        IReadOnlyList<StoryProgress> progress,
        IReadOnlySet<int> clearedStageIds,
        IReadOnlySet<int>? activeStoryEventEpisodeIds = null,
        IReadOnlySet<int>? archivedStoryEventEpisodeIds = null,
        RecoveredEventStoryArchive? eventStoryArchive = null,
        bool directArchiveView = false,
        bool directActiveEventView = false,
        IReadOnlySet<int>? ownedCharacterVariationIds = null,
        IReadOnlyList<StoryUnlockRule>? compiledRules = null,
        IReadOnlySet<int>? compiledReleasedEpisodeIds = null,
        IReadOnlySet<int>? compiledEpisodeIds = null,
        bool directCharacterView = false)
    {
        IReadOnlySet<int> releasedEpisodeIds;
        IReadOnlySet<int> episodeIds;
        if (compiledReleasedEpisodeIds is not null && compiledEpisodeIds is not null)
        {
            releasedEpisodeIds = compiledReleasedEpisodeIds;
            episodeIds = compiledEpisodeIds;
        }
        else
        {
            var episodeIndexes = BuildEpisodeIndexes(catalog);
            releasedEpisodeIds = compiledReleasedEpisodeIds ?? episodeIndexes.ReleasedEpisodeIds;
            episodeIds = compiledEpisodeIds ?? episodeIndexes.EpisodeIds;
        }
        var progressByEpisode = new Dictionary<int, StoryProgress>(progress.Count);
        var completedEpisodeIds = new HashSet<int>();
        foreach (var entry in progress)
        {
            progressByEpisode.Add(entry.EpisodeId, entry);
            if (entry.IsCompleted)
            {
                completedEpisodeIds.Add(entry.EpisodeId);
            }
        }

        var rules = compiledRules ?? BuildRules(catalog, eventStoryArchive);
        var result = new List<UserEpisodeState>(rules.Count);

        foreach (var rule in rules)
        {
            var isPublishedArchiveEpisode =
                directArchiveView &&
                archivedStoryEventEpisodeIds?.Contains(rule.EpisodeId) == true;
            var isDirectActiveEventEpisode =
                directActiveEventView &&
                activeStoryEventEpisodeIds?.Contains(rule.EpisodeId) == true;

            var isOwnedCharacterStory =
                rule.RequiredCharacterVariationId.HasValue &&
                ownedCharacterVariationIds?.Contains(rule.RequiredCharacterVariationId.Value) == true;
            var isDirectCharacterStory = directCharacterView && rule.RequiredCharacterVariationId.HasValue;
            if ((!episodeIds.Contains(rule.EpisodeId) ||
                 (!IsReleasedEpisode(
                      rule.EpisodeId,
                      releasedEpisodeIds,
                      activeStoryEventEpisodeIds) &&
                  !isOwnedCharacterStory && !isDirectCharacterStory)) ||
                (IsStoryEventEpisode(rule.EpisodeId, eventStoryArchive) &&
                 (activeStoryEventEpisodeIds?.Contains(rule.EpisodeId) != true &&
                  archivedStoryEventEpisodeIds?.Contains(rule.EpisodeId) != true)) ||
                (!isPublishedArchiveEpisode &&
                 !isDirectActiveEventEpisode &&
                 !isDirectCharacterStory &&
                 !IsUnlocked(
                     player.IntroductionCheckpoint,
                     rule,
                     episodeIds,
                     releasedEpisodeIds,
                     activeStoryEventEpisodeIds,
                     completedEpisodeIds,
                     clearedStageIds,
                     eventStoryArchive,
                     ownedCharacterVariationIds)))
            {
                continue;
            }

            result.Add(
                new UserEpisodeState(
                    rule.EpisodeId,
                    progressByEpisode.TryGetValue(rule.EpisodeId, out var entry) &&
                    entry.IsCompleted));
        }

        return result;
    }

    private static bool IsUnlocked(
        int introductionCheckpoint,
        StoryUnlockRule rule,
        IReadOnlySet<int> episodeIds,
        IReadOnlySet<int> releasedEpisodeIds,
        IReadOnlySet<int>? activeStoryEventEpisodeIds,
        IReadOnlySet<int> completedEpisodeIds,
        IReadOnlySet<int> clearedStageIds,
        RecoveredEventStoryArchive? eventStoryArchive,
        IReadOnlySet<int>? ownedCharacterVariationIds)
    {
        if (rule.RequiredCharacterVariationId.HasValue)
        {
            if (ownedCharacterVariationIds?.Contains(rule.RequiredCharacterVariationId.Value) != true)
            {
                return false;
            }

            return IsPreviousEpisodeCompleted(
                rule,
                episodeIds,
                releasedEpisodeIds,
                activeStoryEventEpisodeIds,
                completedEpisodeIds);
        }

        if (introductionCheckpoint < FirstTutorialCompletedCheckpoint)
        {
            return false;
        }

        if (rule.RequiredPreviousEpisodeId is null && rule.RequiredStageId is null)
        {
            return rule.EpisodeId == RecoveredStoryCatalog.ChapterOneEpisodeOneId ||
                   rule.EpisodeId == RecoveredStoryCatalog.KoikoiFirstStoryEpisodeId ||
                   IsStoryEventRootEpisode(rule.EpisodeId, eventStoryArchive);
        }

        var previousEpisodeSatisfied = IsPreviousEpisodeCompleted(
            rule,
            episodeIds,
            releasedEpisodeIds,
            activeStoryEventEpisodeIds,
            completedEpisodeIds);
        var stageSatisfied = rule.RequiredStageId is null ||
            clearedStageIds.Contains(rule.RequiredStageId.Value);
        return previousEpisodeSatisfied && stageSatisfied;
    }

    private static bool IsPreviousEpisodeCompleted(
        StoryUnlockRule rule,
        IReadOnlySet<int> episodeIds,
        IReadOnlySet<int> releasedEpisodeIds,
        IReadOnlySet<int>? activeStoryEventEpisodeIds,
        IReadOnlySet<int> completedEpisodeIds) =>
        rule.RequiredPreviousEpisodeId is null ||
        (episodeIds.Contains(rule.RequiredPreviousEpisodeId.Value) &&
         IsReleasedEpisode(
             rule.RequiredPreviousEpisodeId.Value,
             releasedEpisodeIds,
             activeStoryEventEpisodeIds) &&
         completedEpisodeIds.Contains(rule.RequiredPreviousEpisodeId.Value));

    private static (IReadOnlySet<int> EpisodeIds, IReadOnlySet<int> ReleasedEpisodeIds) BuildEpisodeIndexes(
        IReadOnlyList<StoryChapter> catalog)
    {
        var episodeIds = new HashSet<int>();
        var releasedEpisodeIds = new HashSet<int>();
        foreach (var chapter in catalog)
        {
            foreach (var episode in chapter.Episodes)
            {
                episodeIds.Add(episode.EpisodeId);
                if (episode.IsReleased)
                {
                    releasedEpisodeIds.Add(episode.EpisodeId);
                }
            }
        }

        return (episodeIds, releasedEpisodeIds);
    }

    private static bool IsReleasedEpisode(
        int episodeId,
        IReadOnlySet<int> releasedEpisodeIds,
        IReadOnlySet<int>? activeStoryEventEpisodeIds) =>
        releasedEpisodeIds.Contains(episodeId) ||
        activeStoryEventEpisodeIds?.Contains(episodeId) == true;

    private static IReadOnlyList<StoryUnlockRule> CreateSequentialEventRules(
        int firstEpisodeId,
        int count) =>
        Enumerable.Range(0, count)
            .Select(
                offset => new StoryUnlockRule(
                    firstEpisodeId + offset,
                    RequiredStageId: null,
                    RequiredPreviousEpisodeId: offset == 0
                        ? null
                        : firstEpisodeId + offset - 1))
            .ToArray();

    private static IReadOnlyList<StoryUnlockRule> BuildRules(
        IReadOnlyList<StoryChapter> catalog,
        RecoveredEventStoryArchive? eventStoryArchive) =>
        MainlineRules
            .Concat(CreateSequentialEventRules(
                RecoveredStoryCatalog.KoikoiFirstStoryEpisodeId,
                RecoveredStoryCatalog.KoikoiStoryEpisodeIds.Count))
            .Concat(
                eventStoryArchive is null
                    ? StoryEventRules
                    : eventStoryArchive.Chapters
                        .Where(chapter => chapter.Episodes.Count > 0)
                        .SelectMany(CreateArchiveChapterRules))
            .Concat(catalog.SelectMany(CreateCharacterStoryRules))
            .ToArray();

    private static IEnumerable<StoryUnlockRule> CreateArchiveChapterRules(
        RecoveredEventStoryChapter chapter) =>
        CreateSequentialRules(
            chapter.Episodes
                .Select(episode => new StoryEpisode(
                    episode.EpisodeId,
                    episode.ChapterId,
                    episode.ScriptPath,
                    episode.SortNo,
                    episode.Name,
                    true))
                .ToArray());

    private static IEnumerable<StoryUnlockRule> CreateCharacterStoryRules(
        StoryChapter chapter)
    {
        var story = RecoveredCharacterStoryCatalog.CompleteEntries
            .FirstOrDefault(entry => entry.ChapterId == chapter.ChapterId);
        if (story is null)
        {
            yield break;
        }

        foreach (var rule in CreateSequentialRules(chapter.Episodes))
        {
            yield return rule with
            {
                RequiredCharacterVariationId = story.CharacterVariationId
            };
        }
    }

    private static IEnumerable<StoryUnlockRule> CreateSequentialRules(
        IReadOnlyList<StoryEpisode> episodes)
    {
        var orderedEpisodes = episodes
            .OrderBy(episode => episode.SortOrder)
            .ThenBy(episode => episode.EpisodeId)
            .ToArray();
        return orderedEpisodes.Select(
            (episode, index) => new StoryUnlockRule(
                episode.EpisodeId,
                RequiredStageId: null,
                RequiredPreviousEpisodeId: index == 0
                    ? null
                    : orderedEpisodes[index - 1].EpisodeId));
    }

    private static bool IsStoryEventEpisode(
        int episodeId,
        RecoveredEventStoryArchive? eventStoryArchive) =>
        eventStoryArchive?.TryGetEpisode(episodeId, out _) == true ||
        RecoveredStoryCatalog.IsStoryEventEpisode(episodeId);

    private static bool IsStoryEventRootEpisode(
        int episodeId,
        RecoveredEventStoryArchive? eventStoryArchive)
    {
        if (eventStoryArchive?.TryGetEpisode(episodeId, out var episode) == true &&
            episode is not null &&
            eventStoryArchive.TryGetChapter(episode.ChapterId, out var chapter) &&
            chapter is not null)
        {
            return chapter.Episodes
                .OrderBy(candidate => candidate.SortNo)
                .ThenBy(candidate => candidate.EpisodeId)
                .First()
                .EpisodeId == episodeId;
        }

        return RecoveredStoryCatalog.IsStoryEventRootEpisode(episodeId);
    }
}
