using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Resolves a recovered story-exhibition battle only while its event is
/// active and explicitly published. This policy owns static publication and
/// request-shape checks; it does not start, finish, or persist a battle.
/// </summary>
internal sealed class StoryExhibitionBattlePolicy(
    IStoryStore storyStore,
    IOptions<EventOptions> eventOptionsAccessor,
    IOptions<LostFlagOptions> lostFlagOptionsAccessor,
    RecoveredEventCatalog catalog,
    EventReleaseProjectionService? eventReleaseProjection = null,
    IOptions<StoryOptions>? storyOptionsAccessor = null,
    RecoveredEventStoryArchive? storyArchive = null)
{
    private readonly EventOptions eventOptions = eventOptionsAccessor.Value;
    private readonly LostFlagOptions lostFlagOptions = lostFlagOptionsAccessor.Value;

    public RecoveredExhibitionStage? ResolveStartedStage(int stageId, int episodeId)
    {
        if (!StoryExhibitionBattleStages.IsSupported(stageId)) return null;
        if (catalog.TryGetExhibitionStage(stageId, out var stage) && stage?.EpisodeId == episodeId)
            return stage;
        return ResolveArchiveStage(stageId) is { } archive && archive.Episode.EpisodeId == episodeId
            ? archive.ExhibitionStage : null;
    }

    public async Task<ActiveStoryExhibitionBattle?> ResolveActivePublishedStageAsync(
        int exhibitionStageId,
        CancellationToken cancellationToken)
    {
        var archiveStage = ResolveArchiveStage(exhibitionStageId);
        if (archiveStage is not null)
        {
            return archiveStage;
        }

        if (!eventOptions.EnablePublishedEvents ||
            !eventOptions.EnableEventStageBattles)
        {
            return null;
        }

        var definition = eventReleaseProjection is not null
            ? await eventReleaseProjection.GetActiveAsync(cancellationToken)
            : eventOptions.GetActiveEvent(
                eventOptions.ResolveScheduleTime(lostFlagOptions.CompatibilityServerTime));
        if (definition is null ||
            !definition.PublishedExhibitionStageIds.Contains(exhibitionStageId) ||
            !StoryExhibitionBattleStages.IsSupported(exhibitionStageId) ||
            !catalog.TryGetGroup(definition.EventGroupId, out var group) ||
            group is null ||
            group.EventTopGroupId != definition.EventTopGroupId)
        {
            return null;
        }

        var exhibitionStage = group.ExhibitionStages.SingleOrDefault(
            candidate => candidate.ExhibitionStageId == exhibitionStageId);
        if (exhibitionStage is null)
        {
            return null;
        }

        var episode = group.Episodes.SingleOrDefault(
            candidate =>
                candidate.EpisodeId == exhibitionStage.EpisodeId &&
                candidate.ExhibitionStageId == exhibitionStageId);
        if (episode is null ||
            !definition.PublishedEpisodeIds.Contains(episode.EpisodeId))
        {
            return null;
        }

        return new ActiveStoryExhibitionBattle(
            definition,
            group,
            episode,
            exhibitionStage);
    }

    private ActiveStoryExhibitionBattle? ResolveArchiveStage(int stageId)
    {
        var options = storyOptionsAccessor?.Value;
        if (options?.EnableEventStoryArchiveBattles != true ||
            !options.EnableDirectEventStoryArchiveViewing || storyArchive is null ||
            !StoryExhibitionBattleStages.IsSupported(stageId) ||
            !storyArchive.TryGetExhibition(stageId, out var exhibition) || exhibition is null ||
            !options.GetPublishedEventArchiveEpisodeIds(storyArchive).Contains(exhibition.EpisodeId) ||
            !storyArchive.TryGetEpisode(exhibition.EpisodeId, out var episode) || episode is null)
        {
            return null;
        }

        return new ActiveStoryExhibitionBattle(
            null, null,
            new RecoveredEventEpisode(episode.EpisodeId, episode.ChapterId, episode.SortNo,
                episode.Name, episode.ScriptPath, "native_archive_exhibition", false, stageId),
            new RecoveredExhibitionStage(stageId, exhibition.EpisodeId, exhibition.FieldBackgroundId,
                exhibition.BgmPath, exhibition.TimeLimitSeconds, exhibition.EnemyDeckId,
                exhibition.ProloguePosition,
                exhibition.FixedRoster.FirstOrDefault(unit => unit.Position == exhibition.ProloguePosition)?.UnitId ?? 0,
                exhibition.ProloguePerformanceId,
                exhibition.FixedRoster.Select(unit => new RecoveredExhibitionUnit(
                    unit.Position, unit.UnitId, unit.Level, unit.UnitRank)).ToArray(),
                exhibition.EnemyPositions),
            IsDirectArchive: true);
    }

    /// <summary>
    /// Each recovered exhibition battle is available only after the immediately
    /// preceding episode in the same event has been persisted as completed.
    /// </summary>
    public async Task<bool> IsUnlockedAsync(
        long userId,
        ActiveStoryExhibitionBattle activeStage,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(activeStage);

        if (activeStage.IsDirectArchive)
        {
            return true;
        }
        if (activeStage.Group is null || activeStage.Definition is null)
        {
            return false;
        }

        var orderedEpisodes = activeStage.Group.Episodes
            .OrderBy(episode => episode.SortNo)
            .ThenBy(episode => episode.EpisodeId)
            .ToArray();
        var currentIndex = Array.FindIndex(
            orderedEpisodes,
            episode => episode.EpisodeId == activeStage.Episode.EpisodeId);
        if (currentIndex <= 0)
        {
            return false;
        }

        var previousEpisodeId = orderedEpisodes[currentIndex - 1].EpisodeId;
        if (!activeStage.Definition.PublishedEpisodeIds.Contains(previousEpisodeId))
        {
            return false;
        }

        var previousProgress = await storyStore.GetProgressAsync(
            userId,
            previousEpisodeId,
            cancellationToken);
        return previousProgress?.IsCompleted == true;
    }

    /// <summary>
    /// Checks the submitted player roster by position and unit identity. JSON
    /// array ordering is irrelevant; missing, extra, or duplicate positions
    /// fail closed.
    /// </summary>
    public static bool HasFixedRoster(
        ActiveStoryExhibitionBattle activeStage,
        IReadOnlyList<StoryExhibitionDeckPosition> roster)
    {
        ArgumentNullException.ThrowIfNull(activeStage);
        ArgumentNullException.ThrowIfNull(roster);

        var expectedRoster = activeStage.ExhibitionStage.FixedRoster;
        if (expectedRoster.Count == 0 ||
            roster.Count != expectedRoster.Count ||
            expectedRoster.Any(unit => unit.Position is < 1 or > 9 || unit.UnitId <= 0) ||
            expectedRoster.Select(unit => unit.Position).Distinct().Count() != expectedRoster.Count)
        {
            return false;
        }

        var expectedByPosition = expectedRoster.ToDictionary(unit => unit.Position);
        var positions = new HashSet<int>();
        foreach (var submitted in roster)
        {
            if (submitted.Position is < 1 or > 9 ||
                submitted.UnitId <= 0 ||
                !positions.Add(submitted.Position) ||
                !expectedByPosition.TryGetValue(submitted.Position, out var expected) ||
                expected.UnitId != submitted.UnitId)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Checks the recovered enemy-position set. Payload order is irrelevant;
    /// the submitted positions must be exactly the static catalog positions.
    /// </summary>
    public static bool HasExpectedEnemyPositions(
        ActiveStoryExhibitionBattle activeStage,
        IReadOnlyList<int> positions)
    {
        ArgumentNullException.ThrowIfNull(activeStage);
        ArgumentNullException.ThrowIfNull(positions);

        var expectedPositions = activeStage.ExhibitionStage.EnemyPositions;
        if (expectedPositions.Count == 0 ||
            positions.Count != expectedPositions.Count ||
            expectedPositions.Any(position => position is < 1 or > 9) ||
            expectedPositions.Distinct().Count() != expectedPositions.Count)
        {
            return false;
        }

        var submittedPositions = new HashSet<int>();
        foreach (var position in positions)
        {
            if (position is < 1 or > 9 || !submittedPositions.Add(position))
            {
                return false;
            }
        }

        return submittedPositions.SetEquals(expectedPositions);
    }
}

internal sealed record ActiveStoryExhibitionBattle(
    EventDefinition? Definition,
    RecoveredEventGroup? Group,
    RecoveredEventEpisode Episode,
    RecoveredExhibitionStage ExhibitionStage,
    bool IsDirectArchive = false);
