using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Native event projection with persisted progress and specialized decks.
/// Reading this projection never writes player data or grants battle rewards.
/// </summary>
public sealed class EventTopFlowService(
    IPlayerStore playerStore,
    IStageProgressReader stageProgressReader,
    IStageMissionProgressReader stageMissionProgressReader,
    IPlayerEventProgressReader eventProgressReader,
    IStoryStore storyStore,
    IOptions<EventOptions> eventOptions,
    EventReleaseProjectionService eventReleaseProjection,
    RecoveredEventCatalog catalog,
    IServiceProvider? services = null)
{
    private static readonly IReadOnlySet<string> RequiredTopLevelKeys =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "user_id",
            "uuid",
            "event_top_group_id"
        };

    public async Task<FlowResponse> TopAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, cancellationToken);
        var requestedTopGroupId = ValidateNativeRequestBody(request.Body, player);
        if (services?.GetService<RuinKeyExchangeEntryCatalog>()?.FindByTopGroup(requestedTopGroupId) is { } ruinEntry)
        {
            if (!eventOptions.Value.EnableReadOnlyEventTop)
                throw new ProtocolException("event_top_disabled", "The read-only event top projection is not enabled.");
            return new FlowResponse(await BuildRuinKeyExchangeBodyAsync(player.UserId, ruinEntry, cancellationToken), player);
        }
        if (SpecializedGameplayEntryProjection.FindByTopGroup(requestedTopGroupId) is { } specialized)
        {
            if (!eventOptions.Value.EnableReadOnlyEventTop)
                throw new ProtocolException("event_top_disabled", "The read-only event top projection is not enabled.");
            return new FlowResponse(
                await BuildSpecializedBodyAsync(request, player, specialized, cancellationToken), player);
        }
        var options = eventOptions.Value;

        if (!options.EnableReadOnlyEventTop)
        {
            throw new ProtocolException(
                "event_top_disabled",
                "The read-only event top projection is not enabled.");
        }

        if (!options.EnablePublishedEvents)
        {
            throw new ProtocolException(
                "event_top_unpublished",
                "Published events are not enabled.");
        }

        var active = await eventReleaseProjection.GetActiveAsync(cancellationToken);
        var exchangeOnly = false;
        if (active?.EventTopGroupId != requestedTopGroupId &&
            await eventReleaseProjection.GetExchangeAsync(requestedTopGroupId, cancellationToken) is { } exchange)
        {
            active = exchange;
            exchangeOnly = true;
        }
        if (active is null)
        {
            throw new ProtocolException(
                "event_top_not_active",
                "No published event is active on the compatibility schedule.");
        }

        if (requestedTopGroupId != active.EventTopGroupId)
        {
            throw new ProtocolException(
                "event_top_group_not_active",
                "The requested event top group is not active.");
        }

        if (!catalog.TryGetGroup(active.EventGroupId, out var group) ||
            group is null ||
            group.EventTopGroupId != active.EventTopGroupId)
        {
            throw new ProtocolException(
                "event_top_catalog_mismatch",
                "The active event schedule does not match recovered static catalog data.");
        }

        return new FlowResponse(
            await BuildBodyAsync(group, active, player.UserId, cancellationToken, exchangeOnly),
            player);
    }

    private async Task<JsonObject> BuildRuinKeyExchangeBodyAsync(
        long userId, RuinKeyExchangeEntry entry, CancellationToken cancellationToken)
    {
        var publication = services?.GetService<IOptions<GameplayPublicationOptions>>()?.Value;
        var nowUtc = services?.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        if (publication?.IsPublished(GameplayMode.Ruin, nowUtc) != true)
            throw new ProtocolException("event_top_unpublished", "Ruin key exchange entries are not published.");
        if (services?.GetService<PostgresRuinInventoryStore>() is null)
            throw new ProtocolException("event_top_ruin_storage_unavailable", "Ruin key exchange entries require PostgreSQL storage.");

        var progress = await eventProgressReader.GetEventProgressAsync(userId, entry.EventGroupId, cancellationToken)
            ?? new PlayerEventProgressState(entry.EventGroupId, 0, 0);
        var deckStore = services.GetService<PostgresSpecializedDeckStore>();
        var decks = deckStore is null ? null : await deckStore.ReadAsync(userId, cancellationToken);
        return new JsonObject
        {
            ["is_first_time"] = "0",
            ["is_epilogue_read"] = "0",
            ["is_view_limit_skill"] = "0",
            ["join_event_ids"] = new JsonArray(entry.EventId.ToString(CultureInfo.InvariantCulture)),
            ["user_stages"] = new JsonArray(),
            ["raid_jackpot_info"] = null,
            ["raid_ranking_info"] = null,
            ["event_top_switching"] = new JsonObject
            {
                ["bg_image_path"] = entry.BackgroundImagePath,
                ["bgm_path"] = entry.BgmPath,
                ["chapter_id"] = entry.ChapterId.ToString(CultureInfo.InvariantCulture)
            },
            ["user_raid_decks"] = decks is null ? new JsonArray() : SpecializedDeckFlowService.BuildRaidGroups(decks),
            ["totalwar_info"] = null,
            ["user_totalwar_status"] = null,
            ["user_totalwar_kaleidoscope"] = null,
            ["user_totalwar_pieces"] = new JsonArray(),
            ["user_totalwar_stages"] = new JsonArray(),
            ["user_totalwar_decks"] = decks is null ? new JsonArray() : SpecializedDeckFlowService.BuildTotalWarDecks(decks),
            ["user_totalwar_deck_settings"] = decks is null ? new JsonArray() : SpecializedDeckFlowService.BuildTotalWarSettings(decks),
            ["user_totalwar_stage_deck_infos"] = new JsonArray(),
            ["user_events"] = EventProgressProtocolProjection.BuildUserEvents([progress])
        };
    }

    private async Task<JsonObject> BuildSpecializedBodyAsync(
        ProtocolRequest request, PlayerRecord player, SpecializedGameplayEventEntry entry,
        CancellationToken cancellationToken)
    {
        var publication = services?.GetService<IOptions<GameplayPublicationOptions>>()?.Value
            ?? new GameplayPublicationOptions();
        var nowUtc = services?.GetService<TimeProvider>()?.GetUtcNow() ?? DateTimeOffset.UtcNow;
        SpecializedGameplayEntryProjection.RequirePublished(publication, entry.Mode, nowUtc);
        var provider = services
            ?? throw new InvalidOperationException("Published specialized event top requires gameplay services.");
        var isRaid = entry.Mode == GameplayMode.Raid;
        var gameplayId = isRaid
            ? publication.EnableRaidMonthlyCalendar
            ? RaidCalendar.Visible(publication, nowUtc).FirstOrDefault(w => w.EventGroupId == entry.EventGroupId)?.Id ?? 0
            : SpecializedGameplayPublicationResolver.CurrentRaidId(publication, nowUtc,
                provider.GetRequiredService<RecoveredRaidCatalog>().RaidIds)
            : publication.EnableTotalWarMonthlyCalendar
            ? TotalWarCalendar.Visible(publication, nowUtc).Select(w => w.Id).FirstOrDefault(id =>
                provider.GetRequiredService<RecoveredTotalWarCatalog>().TotalWar(id).EventGroupId == entry.EventGroupId)
            : SpecializedGameplayPublicationResolver.CurrentTotalWarId(publication, nowUtc,
                provider.GetRequiredService<RecoveredTotalWarCatalog>().ChronologicalTotalWarIds);
        if (gameplayId == 0)
            throw new ProtocolException("event_top_group_not_active", "The requested gameplay event is not published.");
        var eventGroupId = isRaid
            ? provider.GetRequiredService<RecoveredRaidCatalog>().Raid(gameplayId).EventGroupId
            : provider.GetRequiredService<RecoveredTotalWarCatalog>().TotalWar(gameplayId).EventGroupId;
        if (eventGroupId != entry.EventGroupId)
            throw new ProtocolException("event_top_group_not_active", "The requested gameplay event is not published.");

        var body = new JsonObject
        {
            ["is_first_time"] = "0",
            ["is_epilogue_read"] = "0",
            ["is_view_limit_skill"] = "0",
            ["join_event_ids"] = new JsonArray(entry.EventId.ToString(CultureInfo.InvariantCulture)),
            ["user_stages"] = new JsonArray(),
            ["raid_jackpot_info"] = null,
            ["raid_ranking_info"] = null,
            ["event_top_switching"] = new JsonObject
            {
                ["bg_image_path"] = entry.BackgroundImagePath,
                ["bgm_path"] = entry.BgmPath,
                ["chapter_id"] = entry.ChapterId.ToString(CultureInfo.InvariantCulture)
            },
            ["totalwar_info"] = null,
            ["user_totalwar_status"] = null,
            ["user_totalwar_kaleidoscope"] = null,
            ["user_totalwar_pieces"] = new JsonArray(),
            ["user_totalwar_stages"] = new JsonArray(),
            ["user_totalwar_stage_deck_infos"] = new JsonArray()
        };
        var top = await provider.GetRequiredService<SpecializedGameplayFlowService>().ExecuteAsync(
            new FriendSession(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            isRaid ? "raid_top" : "totalwar_top",
            new JsonObject { [isRaid ? "raid_id" : "totalwar_id"] = gameplayId }, null,
            nowUtc, cancellationToken);
        foreach (var property in top)
            body[property.Key] = property.Value?.DeepClone();

        var decks = await provider.GetRequiredService<PostgresSpecializedDeckStore>()
            .ReadAsync(player.UserId, cancellationToken);
        body["user_raid_decks"] = SpecializedDeckFlowService.BuildRaidGroups(decks);
        body["user_totalwar_decks"] = SpecializedDeckFlowService.BuildTotalWarDecks(decks);
        body["user_totalwar_deck_settings"] = SpecializedDeckFlowService.BuildTotalWarSettings(decks);
        return body;
    }

    private async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var player = await playerStore.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (player is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The event top request session is not valid.");
        }

        return player;
    }

    private static int ValidateNativeRequestBody(JsonObject body, PlayerRecord player)
    {
        if (body.Count != RequiredTopLevelKeys.Count ||
            body.Any(property => !RequiredTopLevelKeys.Contains(property.Key)) ||
            body["user_id"] is not JsonValue userIdValue ||
            !userIdValue.TryGetValue<long>(out var userId) ||
            body["uuid"] is not JsonValue uuidValue ||
            !uuidValue.TryGetValue<string>(out var uuid) ||
            string.IsNullOrWhiteSpace(uuid) ||
            !body.TryGetPropertyValue("event_top_group_id", out var eventTopGroupIdNode) ||
            eventTopGroupIdNode is not JsonValue eventTopGroupIdValue ||
            !eventTopGroupIdValue.TryGetValue<int>(out var eventTopGroupId) ||
            eventTopGroupId <= 0)
        {
            throw new ProtocolException(
                "invalid_event_top_body",
                "The event top request body must contain only a positive integer event_top_group_id.");
        }

        if (userId != player.UserId ||
            !string.Equals(uuid, player.DeviceUuid, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_event_top_identity",
                "Event top body identity must match the authorized player.");
        }

        return eventTopGroupId;
    }

    private async Task<JsonObject> BuildBodyAsync(
        RecoveredEventGroup group,
        EventDefinition definition,
        long userId,
        CancellationToken cancellationToken,
        bool exchangeOnly = false)
    {
        var joinEventIds = new JsonArray
        {
            JsonValue.Create(group.RootEvent.EventId.ToString(CultureInfo.InvariantCulture))
        };
        foreach (var relatedEvent in group.RelatedEvents)
        {
            joinEventIds.Add(
                JsonValue.Create(
                    relatedEvent.EventId.ToString(CultureInfo.InvariantCulture)));
        }

        var clearedStageIdsTask = stageProgressReader.ListClearedStageIdsAsync(
            userId,
            cancellationToken);
        var storyProgressTask = storyStore.ListProgressAsync(
            userId,
            cancellationToken);
        var eventProgressTask = eventProgressReader.GetEventProgressAsync(
            userId,
            LaunchEventMissionCatalog.ResolveMissionFamily(definition.EventGroupId),
            cancellationToken);
        await Task.WhenAll(
            clearedStageIdsTask,
            storyProgressTask,
            eventProgressTask);
        var clearedStageIds = await clearedStageIdsTask;
        var completedStoryEpisodeIds = (await storyProgressTask)
            .Where(progress => progress.IsCompleted)
            .Select(progress => progress.EpisodeId)
            .ToHashSet();
        var publishedStageIds = definition.PublishedStageIds.ToHashSet();
        var compatibility = services?.GetService<EventCompatibilitySnapshotAccessor>()?.Current;
        if (!exchangeOnly && EventReleasePolicy.IsFollowupEventGroup(group.EventGroupId) && compatibility is null &&
            services?.GetService<EventCompatibilityTimeResolver>() is { } resolver)
            compatibility = await resolver.ResolveAsync(cancellationToken);
        var phaseTime = compatibility?.HistoricalPhaseTime;
        var phased = !exchangeOnly && EventReleasePolicy.IsFollowupEventGroup(group.EventGroupId);
        if (phased && (compatibility?.Deployment?.DeploymentId != definition.DeploymentId || phaseTime is null))
            throw new ProtocolException("event_top_catalog_mismatch", "活动阶段与当前排期不一致。");
        var topResources = phased ? FollowupEventStagePhaseCatalog.Default.ResolveTop(group, phaseTime!.Value)
            : group.TopResources;
        var stages = EventStageUnlockPolicy.Resolve(
                group,
                clearedStageIds,
                completedStoryEpisodeIds)
            .Where(stage => publishedStageIds.Contains(stage.StageId) && (!phased ||
                FollowupEventStagePhaseCatalog.Default.IsActive(group, stage.StageId, phaseTime!.Value)))
            .ToArray();
        var progressByStageId = await ReadStageProgressAsync(
            userId,
            stages.Select(stage => stage.StageId),
            cancellationToken);
        var userStages = new JsonArray();

        foreach (var stage in stages)
        {
            progressByStageId.TryGetValue(stage.StageId, out var progress);
            var missionStatuses = progress?.MissionStatuses ??
                FirstNormalStageSettlementPolicy.ToMissionStatuses(0);

            userStages.Add(new JsonObject
            {
                ["stage_id"] = stage.StageId.ToString(CultureInfo.InvariantCulture),
                ["is_opened"] = "1",
                ["is_cleared"] = progress?.IsCleared == true ||
                                  clearedStageIds.Contains(stage.StageId)
                    ? "1"
                    : "0",
                ["stage_mission_statuses"] = new JsonArray(
                    missionStatuses
                        .Select(status => (JsonNode?)JsonValue.Create(status))
                        .ToArray())
            });
        }

        var eventProgress = (await eventProgressTask)
            ?? new PlayerEventProgressState(LaunchEventMissionCatalog.ResolveMissionFamily(definition.EventGroupId), 0, 0);
        var specializedDeckStore = services?.GetService<PostgresSpecializedDeckStore>();
        var specializedDecks = specializedDeckStore is null ? null
            : await specializedDeckStore.ReadAsync(userId, cancellationToken);

        return new JsonObject
        {
            ["is_first_time"] = "0",
            ["is_epilogue_read"] = "0",
            ["is_view_limit_skill"] = "0",
            ["join_event_ids"] = joinEventIds,
            ["user_stages"] = userStages,
            ["raid_jackpot_info"] = null,
            ["raid_ranking_info"] = null,
            ["event_top_switching"] = new JsonObject
            {
                ["bg_image_path"] = topResources.BackgroundImagePath ?? string.Empty,
                ["bgm_path"] = topResources.BgmPath ?? string.Empty,
                ["chapter_id"] = group.RootEvent.ChapterEntry.ChapterId
                    .ToString(CultureInfo.InvariantCulture)
            },
            ["user_raid_decks"] = specializedDecks is null ? new JsonArray()
                : SpecializedDeckFlowService.BuildRaidGroups(specializedDecks),
            ["totalwar_info"] = null,
            ["user_totalwar_status"] = null,
            ["user_totalwar_kaleidoscope"] = null,
            ["user_totalwar_pieces"] = new JsonArray(),
            ["user_totalwar_stages"] = new JsonArray(),
            ["user_totalwar_decks"] = specializedDecks is null ? new JsonArray()
                : SpecializedDeckFlowService.BuildTotalWarDecks(specializedDecks),
            ["user_totalwar_deck_settings"] = specializedDecks is null ? new JsonArray()
                : SpecializedDeckFlowService.BuildTotalWarSettings(specializedDecks),
            ["user_totalwar_stage_deck_infos"] = new JsonArray(),
            ["user_events"] = EventProgressProtocolProjection.BuildUserEvents([eventProgress])
        };
    }

    private async Task<IReadOnlyDictionary<int, BattleStageProgressState>> ReadStageProgressAsync(
        long userId,
        IEnumerable<int> stageIds,
        CancellationToken cancellationToken)
    {
        var requestedStageIds = stageIds.Distinct().ToArray();
        if (requestedStageIds.Length == 0)
        {
            return new Dictionary<int, BattleStageProgressState>();
        }

        if (stageMissionProgressReader is IStageMissionProgressBatchReader batchReader)
        {
            return await batchReader.GetStageProgressAsync(
                userId,
                requestedStageIds,
                cancellationToken);
        }

        var result = new Dictionary<int, BattleStageProgressState>();
        foreach (var stageId in requestedStageIds)
        {
            var progress = await stageMissionProgressReader.GetStageProgressAsync(
                userId,
                stageId,
                cancellationToken);
            if (progress is not null)
            {
                result[stageId] = progress;
            }
        }

        return result;
    }
}
