using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class StoryFlowService(
    IStoryStore storyStore,
    StoryUnlockService storyUnlocks,
    RecoveredEventCatalog recoveredEventCatalog,
    IOptions<EventOptions> eventOptions,
    IOptions<LostFlagOptions> lostFlagOptions,
    IStoryExhibitionBattleStore storyExhibitionBattleStore,
    IOptions<StoryOptions> storyOptions,
    RecoveredEventStoryArchive eventStoryArchive,
    EventReleaseProjectionService? eventReleaseProjection = null,
    ContentReleaseRequestSnapshotAccessor? contentReleaseSnapshots = null,
    PostgresLaunchEventStoryRewardStore? launchRewards = null,
    IStageProgressReader? stageProgressReader = null,
    IServiceProvider? services = null)
{
    public async Task<FlowResponse> FinishEpisodeAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required for story completion.");
        }

        var episodeId = RequireEpisodeId(request.Body);
        var activeEvent = await GetActiveEventAsync(cancellationToken);
        var episode = await storyStore.GetEpisodeAsync(episodeId, cancellationToken);
        if (episode is null)
        {
            throw new ProtocolException(
                "unsupported_story_episode",
                $"Story episode {episodeId} is not released by the local compatibility service.");
        }

        // Use the same ownership/direct-view policy for projection and completion.
        // The full list is kept so the response can report what this completion
        // opened up, by diffing it against the list rebuilt afterwards.
        var unlockedBefore = await storyUnlocks.ListUnlockedEpisodesAsync(
            request.Player,
            cancellationToken);
        var episodeUnlocked = unlockedBefore.Any(entry => entry.EpisodeId == episodeId);
        var activeEpisodePublished =
            activeEvent?.PublishedEpisodeIds.Contains(episodeId) == true;
        if (!episode.IsReleased && !activeEpisodePublished && !episodeUnlocked)
        {
            throw new ProtocolException(
                "unsupported_story_episode",
                $"Story episode {episodeId} is not released by the local compatibility service.");
        }

        var chapter = await storyStore.GetChapterAsync(episode.ChapterId, cancellationToken);
        if (chapter is null ||
            (!chapter.IsReleased && !activeEpisodePublished && !episodeUnlocked))
        {
            throw new ProtocolException(
                "unsupported_story_episode",
                $"Story chapter {episode.ChapterId} is not released by the local compatibility service.");
        }

        if (!episodeUnlocked)
        {
            throw new ProtocolException(
                "story_episode_locked",
                $"Story episode {episodeId} is not unlocked for this player.");
        }

        var (requiredBattle, archivedExhibitionStageId) = ResolveExhibitionGate(
            episodeId,
            activeEvent);
        if (requiredBattle is int requiredExhibitionStageId)
        {
            if (!StoryExhibitionBattleStages.IsSupported(requiredExhibitionStageId))
            {
                throw new ProtocolException(
                    "story_exhibition_battle_required",
                    $"Story episode {episodeId} is linked to an exhibition battle that is not published yet.");
            }

            if (!await storyExhibitionBattleStore.HasVictoryAsync(
                    request.Player.UserId,
                    episodeId,
                    requiredExhibitionStageId,
                    cancellationToken))
            {
                throw new ProtocolException(
                    "story_exhibition_battle_required",
                    $"Story episode {episodeId} requires exhibition battle {requiredExhibitionStageId} to be completed first.");
            }
        }
        else if (archivedExhibitionStageId is int &&
                 !storyOptions.Value.EnableDirectEventStoryArchiveViewing)
        {
            throw new ProtocolException(
                "unsupported_story_episode",
                $"Historical exhibition episode {episodeId} is completed automatically from the preceding story episode.");
        }

        var stagesBefore = activeEpisodePublished
            ? await ListUnlockedEventStageIdsAsync(request.Player.UserId, activeEvent, cancellationToken)
            : new HashSet<int>();
        var launchRewardRows = launchRewards is null ? null : await launchRewards.TryCompleteAsync(
            request.Player.UserId, episodeId, episodeUnlocked,
            cancellationToken);
        var koikoiReward = KoikoiStoryRewardPolicy.Create(
            request.Player.UserId, episodeId, DateTimeOffset.UtcNow);
        var koikoiFirstRead = koikoiReward is not null &&
            !unlockedBefore.Any(entry => entry.EpisodeId == episodeId && entry.IsRead);
        if (launchRewardRows is null)
        {
            var rewardTransaction = ActivityStoryRewardPolicy.CreateFirstEpisodeReward(
                request.Player.UserId,
                episodeId,
                activeEvent?.EventGroupId,
                activeEpisodePublished,
                DateTimeOffset.UtcNow);
            if (rewardTransaction is not null)
            {
                RequirePublishedRewardRevision(contentReleaseSnapshots);
            }

            await storyStore.CompleteEpisodeAsync(
                request.Player.UserId,
                episodeId,
                checkpoint: 1,
                koikoiReward ?? rewardTransaction,
                cancellationToken);
        }
        if (koikoiReward is not null && launchRewardRows is null)
        {
            var reward = LaunchEventMissionProjection.Reward(KoikoiStoryRewardPolicy.Reward, episodeId);
            if (!koikoiFirstRead)
            {
                reward["is_first_time"] = "0";
                reward["is_skipped"] = "1";
            }
            launchRewardRows = new JsonArray(reward);
        }
        var releasedEpisodeIds = await AutoCompleteFollowingHistoricalExhibitionsAsync(
            request.Player,
            episode,
            activeEvent,
            cancellationToken);

        // Both episodes and event stages can require a completed story.
        // Notify the native client of newly opened entries in this response.
        var openedByCompletion = await ListEpisodesOpenedByCompletionAsync(
            request.Player,
            unlockedBefore,
            activeEvent,
            cancellationToken);
        var stagesAfter = activeEpisodePublished
            ? await ListUnlockedEventStageIdsAsync(request.Player.UserId, activeEvent, cancellationToken)
            : new HashSet<int>();

        var body = new JsonObject
            {
                ["episode_id"] = episodeId.ToString(),
                ["released_stage_ids"] = new JsonArray(stagesAfter.Except(stagesBefore)
                    .Order().Select(id => (JsonNode?)JsonValue.Create(id.ToString(CultureInfo.InvariantCulture))).ToArray()),
                ["released_episode_ids"] = BuildReleasedEpisodeIds(
                    releasedEpisodeIds.Concat(openedByCompletion).Distinct()),
                ["archived_chapter_ids"] = BuildArchivedChapterIds(
                    storyOptions.Value,
                    eventStoryArchive),
                ["rewards"] = launchRewardRows ?? new JsonArray()
            };
        var player = request.Player;
        if (launchRewardRows is not null && services is not null)
        {
            player = await services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(player.UserId, cancellationToken)
                ?? throw new InvalidOperationException("The story reward player is missing.");
            var assets = await services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(player.UserId, cancellationToken);
            var stamina = await services.GetRequiredService<IPlayerStaminaReader>().GetStaminaAsync(player.UserId, cancellationToken);
            var skills = await services.GetRequiredService<IPlayerUnitSkillReader>().GetUnitSkillsAsync(player.UserId, cancellationToken);
            body["user_status"] = PlayerProtocolProjection.BuildUserStatus(player,
                services.GetService<CompatibilityClock>()?.Now ?? lostFlagOptions.Value.CompatibilityServerTime,
                stamina, assets, lostFlagOptions.Value.CompatibilityPlayerRank);
            body["user_units"] = PlayerProtocolProjection.BuildUserUnits(player, skillOverrides: skills);
            body["user_items"] = PlayerProtocolProjection.BuildUserItems(player, assets);
            body["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(assets);
            if (launchRewardRows.Any(row => row?["any_type"]?.GetValue<string>() == "2501"))
                body["user_equipments"] = services.GetRequiredService<EquipmentProtocolProjection>().Build(
                    await services.GetRequiredService<IPlayerEquipmentReader>().GetEquipmentsAsync(player.UserId, cancellationToken));
        }
        return new FlowResponse(body, player);
    }

    private async Task<IReadOnlySet<int>> ListUnlockedEventStageIdsAsync(
        long userId,
        EventDefinition? activeEvent,
        CancellationToken cancellationToken)
    {
        if (stageProgressReader is null || activeEvent is null ||
            !recoveredEventCatalog.TryGetGroup(activeEvent.EventGroupId, out var group) || group is null)
        {
            return new HashSet<int>();
        }

        var clearedStages = await stageProgressReader.ListClearedStageIdsAsync(userId, cancellationToken);
        var completedEpisodes = (await storyStore.ListProgressAsync(userId, cancellationToken))
            .Where(progress => progress.IsCompleted).Select(progress => progress.EpisodeId).ToHashSet();
        var publishedStages = activeEvent.PublishedStageIds.ToHashSet();
        return EventStageUnlockPolicy.Resolve(group, clearedStages, completedEpisodes)
            .Where(stage => publishedStages.Contains(stage.StageId))
            .Select(stage => stage.StageId).ToHashSet();
    }

    private static void RequirePublishedRewardRevision(
        ContentReleaseRequestSnapshotAccessor? contentReleaseSnapshots)
    {
        var release = contentReleaseSnapshots?.Current?.Revision;
        if (release is not null && !RewardReleaseCatalog.IsCurrent(
                release.Snapshot.RewardRevision))
        {
            throw new ProtocolException(
                "content_release_reward_unavailable",
                "奖励内容版本暂不可用，请稍后重试。");
        }
    }

    private async Task<IReadOnlyList<int>> AutoCompleteFollowingHistoricalExhibitionsAsync(
        PlayerRecord player,
        StoryEpisode completedEpisode,
        EventDefinition? activeEvent,
        CancellationToken cancellationToken)
    {
        if (storyOptions.Value.EnableDirectEventStoryArchiveViewing)
        {
            return [];
        }

        if (!storyOptions.Value
                .GetPublishedEventArchiveEpisodeIds(eventStoryArchive)
                .Contains(completedEpisode.EpisodeId) ||
            !eventStoryArchive.TryGetEpisode(
                completedEpisode.EpisodeId,
                out var archivedCompletedEpisode) ||
            archivedCompletedEpisode is null ||
            archivedCompletedEpisode.ExhibitionStageId is not null ||
            !eventStoryArchive.TryGetChapter(
                archivedCompletedEpisode.ChapterId,
                out var archivedChapter) ||
            archivedChapter is null)
        {
            return [];
        }

        var chapterEpisodes = archivedChapter.Episodes
            .OrderBy(candidate => candidate.SortNo)
            .ThenBy(candidate => candidate.EpisodeId)
            .ToArray();
        var completedIndex = Array.FindIndex(
            chapterEpisodes,
            candidate => candidate.EpisodeId == completedEpisode.EpisodeId);
        if (completedIndex < 0)
        {
            return [];
        }

        var releasedEpisodeIds = new List<int>();
        var nextIndex = completedIndex + 1;
        while (nextIndex < chapterEpisodes.Length &&
               chapterEpisodes[nextIndex].ExhibitionStageId is int exhibitionStageId &&
               !IsActivePublishedExhibition(
                   chapterEpisodes[nextIndex].EpisodeId,
                   exhibitionStageId,
                   activeEvent,
                   recoveredEventCatalog))
        {
            var exhibitionEpisode = await storyStore.GetEpisodeAsync(
                chapterEpisodes[nextIndex].EpisodeId,
                cancellationToken);
            if (exhibitionEpisode is null || !exhibitionEpisode.IsReleased)
            {
                break;
            }

            await storyStore.SaveProgressAsync(
                player.UserId,
                exhibitionEpisode.EpisodeId,
                checkpoint: 1,
                completed: true,
                cancellationToken);
            releasedEpisodeIds.Add(exhibitionEpisode.EpisodeId);
            nextIndex++;
        }

        if (nextIndex >= chapterEpisodes.Length)
        {
            return releasedEpisodeIds;
        }

        var followingEpisode = chapterEpisodes[nextIndex];
        if (followingEpisode.ExhibitionStageId is not null)
        {
            return releasedEpisodeIds;
        }

        var releasedFollowingEpisode = await storyStore.GetEpisodeAsync(
            followingEpisode.EpisodeId,
            cancellationToken);
        if (releasedFollowingEpisode?.IsReleased == true &&
            await storyUnlocks.IsEpisodeUnlockedAsync(
                player,
                followingEpisode.EpisodeId,
                cancellationToken))
        {
            releasedEpisodeIds.Add(followingEpisode.EpisodeId);
        }

        return releasedEpisodeIds;
    }

    internal static JsonArray BuildArchivedChapterIds(
        StoryOptions options,
        RecoveredEventStoryArchive archive) =>
        new(options
            .GetPublishedEventArchiveChapterIds(archive)
            .Order()
            .Select(chapterId => JsonValue.Create(chapterId.ToString()))
            .ToArray());

    private static JsonArray BuildReleasedEpisodeIds(IEnumerable<int> episodeIds) =>
        new(episodeIds
            .Select(episodeId => JsonValue.Create(episodeId.ToString()))
            .ToArray());

    /// <summary>
    /// Reports which episodes this completion opened, by rebuilding the unlock
    /// list and diffing it against the snapshot taken before the completion.
    /// Episodes the player still cannot enter are withheld so the client is
    /// never told to offer an episode the server would reject.
    /// </summary>
    private async Task<IReadOnlyList<int>> ListEpisodesOpenedByCompletionAsync(
        PlayerRecord player,
        IReadOnlyList<UserEpisodeState> unlockedBefore,
        EventDefinition? activeEvent,
        CancellationToken cancellationToken)
    {
        var known = unlockedBefore.Select(entry => entry.EpisodeId).ToHashSet();
        var unlockedAfter = await storyUnlocks.ListUnlockedEpisodesAsync(
            player,
            cancellationToken);
        var opened = new List<int>();
        foreach (var entry in unlockedAfter)
        {
            if (!known.Add(entry.EpisodeId))
            {
                continue;
            }

            if (await IsPlayableNowAsync(player, entry.EpisodeId, activeEvent, cancellationToken))
            {
                opened.Add(entry.EpisodeId);
            }
        }

        return opened;
    }

    /// <summary>
    /// Mirrors the exhibition-battle rejections applied when completing an
    /// episode, answering them as a predicate instead of an exception.
    /// </summary>
    private async Task<bool> IsPlayableNowAsync(
        PlayerRecord player,
        int episodeId,
        EventDefinition? activeEvent,
        CancellationToken cancellationToken)
    {
        var (requiredBattle, archivedExhibitionStageId) = ResolveExhibitionGate(
            episodeId,
            activeEvent);
        if (requiredBattle is int requiredExhibitionStageId)
        {
            return StoryExhibitionBattleStages.IsSupported(requiredExhibitionStageId) &&
                await storyExhibitionBattleStore.HasVictoryAsync(
                    player.UserId,
                    episodeId,
                    requiredExhibitionStageId,
                    cancellationToken);
        }

        return archivedExhibitionStageId is null ||
            storyOptions.Value.EnableDirectEventStoryArchiveViewing;
    }

    /// <summary>
    /// Resolves the exhibition battle standing between the player and an
    /// episode, plus the archived stage id that also gates direct viewing of
    /// historical exhibitions.
    /// </summary>
    private (int? RequiredBattle, int? ArchivedExhibitionStageId) ResolveExhibitionGate(
        int episodeId,
        EventDefinition? activeEvent)
    {
        var recoveredExhibitionStageId = recoveredEventCatalog.TryGetEpisode(
            episodeId,
            out var recoveredEpisode) &&
            recoveredEpisode?.ExhibitionStageId is int activeEventExhibitionStageId
                ? activeEventExhibitionStageId
                : (int?)null;
        var archivedExhibitionStageId = eventStoryArchive.TryGetEpisode(
            episodeId,
            out var archivedEpisode) &&
            archivedEpisode?.ExhibitionStageId is int archiveExhibitionStageId
                ? archiveExhibitionStageId
                : (int?)null;
        var publishedArchiveEpisode = storyOptions.Value
            .GetPublishedEventArchiveEpisodeIds(eventStoryArchive).Contains(episodeId);
        // Direct archive playback has no persisted battle when archive battles
        // are disabled. The same episode becoming active must not add that gate.
        if (publishedArchiveEpisode && storyOptions.Value.EnableDirectEventStoryArchiveViewing &&
            !storyOptions.Value.EnableEventStoryArchiveBattles)
        {
            return (null, archivedExhibitionStageId);
        }

        var requiredBattle = storyOptions.Value.EnableEventStoryArchiveBattles && publishedArchiveEpisode
                ? archivedExhibitionStageId
                : recoveredExhibitionStageId is int activeBattle && IsActivePublishedExhibition(
                    episodeId, activeBattle, activeEvent, recoveredEventCatalog)
                    ? activeBattle : (int?)null;
        return (requiredBattle, archivedExhibitionStageId);
    }

    private static bool IsActivePublishedExhibition(
        int episodeId,
        int exhibitionStageId,
        EventDefinition? active,
        RecoveredEventCatalog catalog)
    {
        return active is not null &&
               active.PublishedEpisodeIds.Contains(episodeId) &&
               active.PublishedExhibitionStageIds.Contains(exhibitionStageId) &&
               catalog.TryGetGroup(active.EventGroupId, out var group) &&
               group is not null &&
               group.EventTopGroupId == active.EventTopGroupId;
    }

    private async Task<EventDefinition?> GetActiveEventAsync(
        CancellationToken cancellationToken)
    {
        if (eventReleaseProjection is not null)
        {
            return await eventReleaseProjection.GetActiveAsync(cancellationToken);
        }

        var options = eventOptions.Value;
        if (!options.EnablePublishedEvents)
        {
            return null;
        }

        var active = options.GetActiveEvent(
            options.ResolveScheduleTime(lostFlagOptions.Value.CompatibilityServerTime));
        return active is not null &&
               recoveredEventCatalog.TryGetGroup(active.EventGroupId, out var group) &&
               group is not null &&
               group.EventTopGroupId == active.EventTopGroupId
            ? active
            : null;
    }

    private static int RequireEpisodeId(JsonObject body)
    {
        if (body["episode_id"] is JsonValue value)
        {
            if (value.TryGetValue<int>(out var numericEpisodeId) &&
                numericEpisodeId > 0)
            {
                return numericEpisodeId;
            }

            // The native client serializes protocol IDs as strings in its
            // episode-finish request, while local tests commonly use numbers.
            if (value.TryGetValue<string>(out var textEpisodeId) &&
                int.TryParse(
                    textEpisodeId,
                    NumberStyles.None,
                    CultureInfo.InvariantCulture,
                    out var stringEpisodeId) &&
                stringEpisodeId > 0)
            {
                return stringEpisodeId;
            }
        }

        throw new ProtocolException(
            "invalid_episode_id",
            "The request body must include a positive integer 'episode_id'.");
    }
}
