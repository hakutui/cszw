using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Storage;

/// <summary>
/// Immutable, evidence-bounded view of the recovered 7.4.0 event Master data.
/// It is a static content index only: no event player state, rewards, shop
/// inventory, probability, or expedition settlement behavior is represented.
/// </summary>
public sealed class RecoveredEventCatalog
{
    public const string FileName = "recovered-events-740.json";

    private readonly IReadOnlyDictionary<int, RecoveredEventGroup> groupsById;
    private readonly IReadOnlyDictionary<int, RecoveredEventGroup> groupsByTopGroupId;
    private readonly IReadOnlyDictionary<int, RecoveredEventGroup> groupsByEpisodeId;
    private readonly IReadOnlyDictionary<int, RecoveredEventEpisode> episodesById;
    private readonly IReadOnlyDictionary<int, RecoveredEventStage> stagesById;
    private readonly IReadOnlyDictionary<int, RecoveredExhibitionStage> exhibitionStagesById;
    private readonly IReadOnlyDictionary<int, RecoveredRelatedEvent> relatedEventsById;
    private readonly IReadOnlyDictionary<int, RecoveredExpedition> expeditionsByGroupId;

    private RecoveredEventCatalog(IReadOnlyList<RecoveredEventGroup> groups)
    {
        Groups = groups;
        groupsById = ReadOnlyDictionary(
            groups.ToDictionary(group => group.EventGroupId));
        groupsByTopGroupId = ReadOnlyDictionary(
            groups.ToDictionary(group => group.EventTopGroupId));
        groupsByEpisodeId = ReadOnlyDictionary(
            groups.SelectMany(
                    group => group.Episodes.Select(
                        episode => KeyValuePair.Create(episode.EpisodeId, group)))
                .GroupBy(pair => pair.Key)
                .ToDictionary(group => group.Key, group => group.First().Value));
        episodesById = ReadOnlyDictionary(
            groups.SelectMany(group => group.Episodes)
                .GroupBy(episode => episode.EpisodeId)
                .ToDictionary(group => group.Key, group => group.First()));
        stagesById = ReadOnlyDictionary(
            groups.SelectMany(group => group.Stages)
                .ToDictionary(stage => stage.StageId));
        exhibitionStagesById = ReadOnlyDictionary(
            groups.SelectMany(group => group.ExhibitionStages)
                .GroupBy(stage => stage.ExhibitionStageId)
                .ToDictionary(group => group.Key, group => group.First()));
        relatedEventsById = ReadOnlyDictionary(
            groups.SelectMany(group => group.RelatedEvents)
                .ToDictionary(relatedEvent => relatedEvent.EventId));
        expeditionsByGroupId = ReadOnlyDictionary(
            groups.SelectMany(group => group.Expeditions)
                .ToDictionary(expedition => expedition.ExpeditionGroupId));
    }

    public IReadOnlyList<RecoveredEventGroup> Groups { get; }

    public int TotalEpisodeCount => episodesById.Count;

    public int TotalStageCount => stagesById.Count;

    public int TotalExhibitionStageCount => exhibitionStagesById.Count;

    public int TotalExpeditionGroupCount => expeditionsByGroupId.Count;

    public static RecoveredEventCatalog LoadFromContentRoot(
        string contentRoot,
        string? fileName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, fileName ?? FileName));
    }

    public static RecoveredEventCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var json = utf8.GetString(File.ReadAllBytes(path));
        using var document = JsonDocument.Parse(json);

        var root = document.RootElement;
        RequireString(root, "schema_version", "catalog")
            .Equals("recovered-events-740/v1", StringComparison.Ordinal)
            .ThrowIfFalse("The recovered event catalog has an unsupported schema version.");
        var catalogState = RequireString(root, "catalog_state", "catalog");
        var isLaunchCandidate = string.Equals(
            catalogState,
            "master_reconstructed_candidate_unpublished",
            StringComparison.Ordinal);
        var isFollowupCandidate = string.Equals(
            catalogState,
            "followup_designed_combat_candidate",
            StringComparison.Ordinal);
        if (!isLaunchCandidate && !string.Equals(
                catalogState,
                "immutable_static_evidence_only",
                StringComparison.Ordinal) && !isFollowupCandidate)
        {
            throw new InvalidOperationException("The recovered event catalog has an unsupported state.");
        }

        var publication = RequireObject(root, "publication", "catalog");
        if ((isLaunchCandidate &&
             (!root.TryGetProperty("candidate_revision", out var revision) ||
              revision.ValueKind != JsonValueKind.String ||
              !string.Equals(
                  revision.GetString(),
                  "recovered-events-740-master-candidate-v2",
                  StringComparison.Ordinal) ||
              RequireBoolean(publication, "publishing", "catalog.publication") ||
              RequireBoolean(publication, "runtime_published", "catalog.publication"))) ||
            (!isLaunchCandidate && !isFollowupCandidate && RequireBoolean(publication, "published", "catalog.publication")) ||
            (isFollowupCandidate &&
             (!root.TryGetProperty("candidate_revision", out var followupRevision) ||
              followupRevision.ValueKind != JsonValueKind.String ||
              followupRevision.GetString() is not ("followup-events-740-designed-v1" or "followup-events-740-designed-v2") ||
              RequireBoolean(publication, "publishing", "catalog.publication") ||
              RequireBoolean(publication, "runtime_published", "catalog.publication"))))
        {
            throw new InvalidOperationException("The recovered event catalog must not be published.");
        }

        var groups = RequireArray(root, "events", "catalog")
            .EnumerateArray()
            .Select(ParseGroup)
            .ToArray();

        Validate(groups, isLaunchCandidate || isFollowupCandidate);
        return new RecoveredEventCatalog(ReadOnlyList(groups));
    }

    public bool TryGetGroup(int eventGroupId, out RecoveredEventGroup? group) =>
        groupsById.TryGetValue(eventGroupId, out group);

    public bool TryGetTopGroup(int eventTopGroupId, out RecoveredEventGroup? group) =>
        groupsByTopGroupId.TryGetValue(eventTopGroupId, out group);

    public bool TryGetGroupByEpisode(int episodeId, out RecoveredEventGroup? group) =>
        groupsByEpisodeId.TryGetValue(episodeId, out group);

    public bool TryGetEpisode(int episodeId, out RecoveredEventEpisode? episode) =>
        episodesById.TryGetValue(episodeId, out episode);

    public bool TryGetStage(int stageId, out RecoveredEventStage? stage) =>
        stagesById.TryGetValue(stageId, out stage);

    public bool TryGetExhibitionStage(
        int exhibitionStageId,
        out RecoveredExhibitionStage? stage) =>
        exhibitionStagesById.TryGetValue(exhibitionStageId, out stage);

    public bool TryGetRelatedEvent(int eventId, out RecoveredRelatedEvent? relatedEvent) =>
        relatedEventsById.TryGetValue(eventId, out relatedEvent);

    public bool TryGetExpedition(int expeditionGroupId, out RecoveredExpedition? expedition) =>
        expeditionsByGroupId.TryGetValue(expeditionGroupId, out expedition);

    public bool MatchesGroupMapping(int eventGroupId, int eventTopGroupId) =>
        groupsById.TryGetValue(eventGroupId, out var group) &&
        group.EventTopGroupId == eventTopGroupId;

    private static RecoveredEventGroup ParseGroup(JsonElement element)
    {
        var context = "event group";
        var rootEvent = RequireObject(element, "root_event", context);
        var topResources = RequireObject(element, "top_resources", context);
        var expeditionIndex = RequireObject(element, "expedition_static_index", context);
        var unsupported = RequireObject(element, "unsupported_or_unknown", context);

        RequireEmptyArray(unsupported, "event_rewards", $"{context}.unsupported_or_unknown");
        RequireEmptyArray(unsupported, "reward_probabilities", $"{context}.unsupported_or_unknown");
        RequireEmptyArray(unsupported, "shop_items", $"{context}.unsupported_or_unknown");
        RequireEmptyArray(expeditionIndex, "rewards", $"{context}.expedition_static_index");

        var episodes = RequireArray(element, "episodes", context)
            .EnumerateArray()
            .Select(ParseEpisode)
            .ToArray();
        var exhibitionStages = element.TryGetProperty("exhibition_stages", out var exhibitionStagesElement)
            ? exhibitionStagesElement
                .EnumerateArray()
                .Select(ParseExhibitionStage)
                .ToArray()
            : [];
        var stages = RequireArray(element, "stages", context)
            .EnumerateArray()
            .Select(ParseStage)
            .ToArray();
        var relatedEvents = RequireArray(element, "related_events", context)
            .EnumerateArray()
            .Select(ParseRelatedEvent)
            .ToArray();
        var expeditions = RequireArray(expeditionIndex, "entries", $"{context}.expedition_static_index")
            .EnumerateArray()
            .Select(ParseExpedition)
            .ToArray();
        var difficultyIndex = RequireArray(element, "stage_type_difficulty_index", context)
            .EnumerateArray()
            .Select(ParseDifficultyRule)
            .ToArray();

        return new RecoveredEventGroup(
            RequireInt(element, "event_group_id", context),
            RequireInt(element, "event_top_group_id", context),
            ParseRootEvent(rootEvent),
            new RecoveredEventTopResources(
                OptionalString(topResources, "rule_image_path", $"{context}.top_resources"),
                OptionalString(topResources, "background_image_path", $"{context}.top_resources"),
                OptionalString(topResources, "logo_image_path", $"{context}.top_resources"),
                OptionalString(topResources, "exchange_logo_image_path", $"{context}.top_resources"),
                OptionalString(topResources, "bgm_path", $"{context}.top_resources"),
                RequireInt(topResources, "layout_type", $"{context}.top_resources")),
            ReadOnlyList(episodes),
            ReadOnlyList(exhibitionStages),
            ReadOnlyList(stages),
            ReadOnlyList(relatedEvents),
            ReadOnlyList(expeditions),
            ReadOnlyList(difficultyIndex),
            new RecoveredEventRestoration(
                RequireString(unsupported, "event_top_protocol", $"{context}.unsupported_or_unknown"),
                RequireString(expeditionIndex, "accept_protocol", $"{context}.expedition_static_index"),
                RequireString(expeditionIndex, "completion_protocol", $"{context}.expedition_static_index"),
                RequireString(expeditionIndex, "settlement", $"{context}.expedition_static_index"),
                RequireString(unsupported, "shop_transactions", $"{context}.unsupported_or_unknown"),
                RequireString(unsupported, "gacha_inventory_or_odds", $"{context}.unsupported_or_unknown")));
    }

    private static RecoveredEventEpisode ParseEpisode(JsonElement element) =>
        new(
            RequireInt(element, "episode_id", "episode"),
            RequireInt(element, "chapter_id", "episode"),
            RequireInt(element, "sort_no", "episode"),
            RequireString(element, "name", "episode"),
            RequireString(element, "script_path", "episode"),
            RequireString(element, "resource_state", "episode"),
            RequireBoolean(element, "is_first_episode", "episode"),
            OptionalInt(element, "exhibition_stage_id", "episode"));

    private static RecoveredExhibitionStage ParseExhibitionStage(JsonElement element)
    {
        const string context = "exhibition_stage";
        var fixedRoster = RequireArray(element, "fixed_roster", context)
            .EnumerateArray()
            .Select(ParseExhibitionUnit)
            .ToArray();
        var enemyPositions = RequireArray(element, "enemy_positions", context)
            .EnumerateArray()
            .Select(value => value.GetInt32())
            .ToArray();

        if (fixedRoster.Length == 0 || enemyPositions.Length == 0)
        {
            throw new InvalidOperationException(
                "Each recovered exhibition stage must retain a fixed roster and enemy positions.");
        }

        return new RecoveredExhibitionStage(
            RequireInt(element, "exhibition_stage_id", context),
            RequireInt(element, "episode_id", context),
            RequireInt(element, "field_background_id", context),
            RequireInt(element, "bgm_path", context),
            RequireInt(element, "time_limit", context),
            RequireInt(element, "enemy_deck_id", context),
            RequireInt(element, "prologue_position", context),
            RequireInt(element, "prologue_unit_id", context),
            RequireInt(element, "prologue_performance_id", context),
            ReadOnlyList(fixedRoster),
            ReadOnlyList(enemyPositions));
    }

    private static RecoveredExhibitionUnit ParseExhibitionUnit(JsonElement element) =>
        new(
            RequireInt(element, "position", "exhibition_unit"),
            RequireInt(element, "unit_id", "exhibition_unit"),
            RequireInt(element, "level", "exhibition_unit"),
            RequireInt(element, "unit_rank", "exhibition_unit"));

    private static RecoveredEventRootEvent ParseRootEvent(JsonElement element)
    {
        const string context = "root_event";
        var chapterEntry = RequireObject(element, "chapter_entry", context);
        return new RecoveredEventRootEvent(
            RequireInt(element, "event_id", context),
            RequireInt(element, "event_type", context),
            OptionalString(element, "name", context),
            OptionalString(element, "description", context),
            ParseWindow(RequireObject(element, "window", context), $"{context}.window"),
            new RecoveredEventChapterEntry(
                RequireInt(chapterEntry, "chapter_id", $"{context}.chapter_entry"),
                RequireInt(chapterEntry, "first_episode_id", $"{context}.chapter_entry"),
                RequireString(chapterEntry, "status", $"{context}.chapter_entry")));
    }

    private static RecoveredEventStage ParseStage(JsonElement element)
    {
        const string context = "stage";
        var deck = RequireObject(element, "enemy_deck", context);
        var conditions = RequireArray(element, "raw_unlock_condition_tuples", context)
            .EnumerateArray()
            .Select(
                condition => new RecoveredUnlockCondition(
                    RequireInt(condition, "type", $"{context}.condition"),
                    RequireInt(condition, "id", $"{context}.condition"),
                    RequireInt(condition, "value", $"{context}.condition")))
            .ToArray();
        var slots = RequireArray(deck, "slots", $"{context}.enemy_deck")
            .EnumerateArray()
            .Select(
                slot => new RecoveredEnemySlot(
                    RequireInt(slot, "slot", $"{context}.enemy_deck.slot"),
                    RequireInt(slot, "enemy_id", $"{context}.enemy_deck.slot")))
            .ToArray();

        if (conditions.Length != 3 || slots.Length != 9)
        {
            throw new InvalidOperationException("Each recovered event stage must retain three conditions and nine enemy slots.");
        }

        var hasMasterStage = element.TryGetProperty("master_stage", out var masterStage);
        // The original 1–5 catalog carries the legacy nested mission shape
        // ({ mission_id, slot, mission:{...} }); only the exact recovered
        // Master shape ({ id, condition_*, reward_* }) is executable here.
        // Treating the legacy shape as the new contract made every combined
        // candidate fail before any follow-up stage could be loaded.
        var hasMissionRewards = hasMasterStage &&
            masterStage.TryGetProperty("stage_missions", out var stageMissions) &&
            stageMissions.ValueKind == JsonValueKind.Array &&
            stageMissions.EnumerateArray().Any() &&
            stageMissions.EnumerateArray().All(mission =>
                mission.ValueKind == JsonValueKind.Object &&
                mission.TryGetProperty("id", out var id) &&
                id.ValueKind == JsonValueKind.Number);
        var missionRewards = hasMissionRewards
            ? RequireArray(masterStage, "stage_missions", $"{context}.master_stage")
                .EnumerateArray()
                .Select((mission, index) => new RecoveredEventStageMission(
                    index + 1,
                    RequireInt(mission, "id", context),
                    RequireInt(mission, "condition_type", context),
                    RequireInt(mission, "condition_id", context),
                    RequireInt(mission, "condition_value", context),
                    new RecoveredEventStageReward(
                        RequireInt(mission, "reward_type", context),
                        RequireInt(mission, "reward_id", context),
                        RequireInt(mission, "reward_num", context))))
                .ToArray()
            : null;
        if (missionRewards is not null && (missionRewards.Length != 3 ||
            missionRewards.Where((mission, index) => mission.MissionId !=
                RequireInt(masterStage, $"stage_mission_id_{index + 1}", context)).Any()))
            throw new InvalidOperationException("The recovered event stage missions do not match their Master slots.");

        return new RecoveredEventStage(
            RequireInt(element, "event_stage_id", context),
            RequireInt(element, "stage_id", context),
            RequireInt(element, "stage_no", context),
            RequireInt(element, "stage_type", context),
            RequireInt(element, "cost", context),
            ReadOnlyList(conditions),
            new RecoveredEnemyDeck(
                RequireInt(deck, "enemy_deck_id", $"{context}.enemy_deck"),
                ReadOnlyList(slots)))
        {
            // Older evidence indexes omit this flag; only explicit Master
            // permission enables the skip-ticket shortcut.
            IsSkip = hasMasterStage
                ? RequireInt(masterStage, "is_skip", $"{context}.master_stage")
                : 0,
            MissionRewards = missionRewards is null ? null : ReadOnlyList(missionRewards),
            CompleteMissionReward = hasMissionRewards
                ? new RecoveredEventStageReward(
                    RequireInt(masterStage, "stage_mission_complete_reward_type", context),
                    RequireInt(masterStage, "stage_mission_complete_reward_id", context),
                    RequireInt(masterStage, "stage_mission_complete_reward_num", context))
                : null
        };
    }

    private static RecoveredRelatedEvent ParseRelatedEvent(JsonElement element) =>
        new(
            RequireInt(element, "event_id", "related_event"),
            RequireInt(element, "event_type", "related_event"),
            OptionalString(element, "name", "related_event"),
            OptionalString(element, "description", "related_event"),
            ParseWindow(RequireObject(element, "window", "related_event"), "related_event.window"));

    private static RecoveredExpedition ParseExpedition(JsonElement element)
    {
        const string context = "expedition";
        var requestIds = RequireArray(element, "request_ids", context)
            .EnumerateArray()
            .Select(value => value.GetInt32())
            .ToArray();
        return new RecoveredExpedition(
            RequireInt(element, "expedition_id", context),
            RequireInt(element, "event_id", context),
            RequireInt(element, "expedition_group_id", context),
            ParseWindow(RequireObject(element, "window", context), $"{context}.window"),
            ReadOnlyList(requestIds));
    }

    private static RecoveredStageTypeDifficultyRule ParseDifficultyRule(JsonElement element) =>
        new(
            RequireInt(element, "source_rule_id", "stage_type_difficulty_rule"),
            RequireInt(element, "stage_category", "stage_type_difficulty_rule"),
            RequireInt(element, "stage_type", "stage_type_difficulty_rule"),
            RequireInt(element, "difficulty", "stage_type_difficulty_rule"),
            RequireInt(element, "use_stamina_min", "stage_type_difficulty_rule"),
            RequireInt(element, "use_stamina_max", "stage_type_difficulty_rule"));

    private static RecoveredEventWindow ParseWindow(JsonElement element, string context) =>
        new(
            RequireString(element, "start", context),
            RequireString(element, "end", context),
            OptionalStringWhenPresent(element, "exchange_end", context));

    private static void Validate(
        IReadOnlyList<RecoveredEventGroup> groups,
        bool isLaunchCandidate)
    {
        var followupScope = groups.Any(group => group.EventGroupId is 7 or 8 or 9 or 11 or 13 or 14);
        var groupIds = groups.Select(group => group.EventGroupId).Order().ToArray();
        var expectedGroupIds = followupScope
            ? new[] { 1, 2, 3, 4, 5 }.Concat(groupIds.Where(id => id >= 7)).ToArray()
            : new[] { 1, 2, 3, 4, 5 };
        if (groups.Count != expectedGroupIds.Length ||
            !groupIds.SequenceEqual(expectedGroupIds) ||
            !groupIds.Take(5).SequenceEqual(new[] { 1, 2, 3, 4, 5 }))
        {
            throw new InvalidOperationException("The recovered event catalog has an unexpected event-group scope.");
        }

        RequireUnique(groups.Select(group => group.EventGroupId), "event group IDs");
        RequireUnique(groups.Select(group => group.EventTopGroupId), "event top group IDs");
        RequireUnique(groups.Select(group => group.RootEvent.EventId), "root event IDs");
        var episodeIdsByGroup = groups
            .Where(group => group.Episodes.Count > 0)
            .ToDictionary(
                group => group.EventGroupId,
                group => group.Episodes.Select(episode => episode.EpisodeId).ToHashSet());
        var duplicateEpisodeIds = groups
            .SelectMany(group => group.Episodes.Select(episode => (group.EventGroupId, episode.EpisodeId)))
            .GroupBy(item => item.EpisodeId)
            .Where(group => group.Select(item => item.EventGroupId).Distinct().Count() > 1)
            .ToArray();
        var episodeChapterById = groups
            .SelectMany(group => group.Episodes.Select(episode =>
                (episode.EpisodeId, episode.ChapterId)))
            .GroupBy(item => item.EpisodeId)
            .ToArray();
        if ((!followupScope && duplicateEpisodeIds.Length > 0) ||
            episodeChapterById.Any(group => group.Select(item => item.ChapterId).Distinct().Count() > 1))
        {
            throw new InvalidOperationException("Recovered episode IDs are duplicated across incompatible chapters.");
        }
        var exhibitionIdsByGroup = groups
            .Where(group => group.ExhibitionStages.Count > 0)
            .ToDictionary(
                group => group.EventGroupId,
                group => group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToHashSet());
        var duplicateExhibitionIds = groups
            .SelectMany(group => group.ExhibitionStages.Select(stage => (group.EventGroupId, stage.ExhibitionStageId)))
            .GroupBy(item => item.ExhibitionStageId)
            .Where(group => group.Select(item => item.EventGroupId).Distinct().Count() > 1)
            .ToArray();
        var exhibitionEpisodeById = groups
            .SelectMany(group => group.ExhibitionStages.Select(stage =>
                (stage.ExhibitionStageId, stage.EpisodeId)))
            .GroupBy(item => item.ExhibitionStageId)
            .ToArray();
        if ((!followupScope && duplicateExhibitionIds.Length > 0) ||
            exhibitionEpisodeById.Any(group => group.Select(item => item.EpisodeId).Distinct().Count() > 1))
        {
            throw new InvalidOperationException("Recovered exhibition IDs are duplicated across incompatible episodes.");
        }
        RequireUnique(groups.SelectMany(group => group.Stages).Select(stage => stage.StageId), "stage IDs");
        if (!followupScope)
        {
            RequireUnique(
                groups.SelectMany(group => group.ExhibitionStages)
                    .Select(stage => stage.ExhibitionStageId),
                "exhibition stage IDs");
        }
        RequireUnique(groups.SelectMany(group => group.RelatedEvents).Select(relatedEvent => relatedEvent.EventId), "related event IDs");
        RequireUnique(groups.SelectMany(group => group.Expeditions).Select(expedition => expedition.ExpeditionId), "expedition IDs");
        RequireUnique(groups.SelectMany(group => group.Expeditions).Select(expedition => expedition.ExpeditionGroupId), "expedition group IDs");

        var stageCounts = groups.Select(group => group.Stages.Count).ToArray();
        if (!followupScope &&
            (!stageCounts.SequenceEqual(new[] { 15, 9, 15, 9, 15 }) || stageCounts.Sum() != 63))
        {
            throw new InvalidOperationException("The recovered event catalog has an unexpected stage count.");
        }

        var episodeCounts = groups.Select(group => group.Episodes.Count).ToArray();
        if (!followupScope &&
            (!episodeCounts.SequenceEqual(new[] { 18, 0, 22, 0, 25 }) || episodeCounts.Sum() != 65))
        {
            throw new InvalidOperationException("The recovered event catalog has an unexpected episode count.");
        }

        foreach (var group in groups)
        {
            if (group.Episodes.Count == 0)
            {
                continue;
            }

            if (group.EventGroupId <= 0)
            {
                throw new InvalidOperationException("Recovered episodes may appear only on story root event groups.");
            }

            if (group.Episodes.Any(episode => episode.ChapterId != group.RootEvent.ChapterEntry.ChapterId))
            {
                throw new InvalidOperationException("Each recovered episode must match its root event chapter.");
            }

            if (group.Episodes.Any(episode => !string.Equals(episode.ResourceState, "unknown", StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Recovered episode resource state must remain unknown until resource evidence is recovered.");
            }

            var firstEpisodes = group.Episodes.Where(episode => episode.IsFirstEpisode).ToArray();
            if (firstEpisodes.Length != 1 || firstEpisodes[0].EpisodeId != group.RootEvent.ChapterEntry.FirstEpisodeId)
            {
                throw new InvalidOperationException("Each recovered story event group must retain its one verified first episode.");
            }

            foreach (var exhibitionStage in group.ExhibitionStages)
            {
                if (!group.Episodes.Any(episode =>
                        episode.EpisodeId == exhibitionStage.EpisodeId &&
                        episode.ExhibitionStageId == exhibitionStage.ExhibitionStageId))
                {
                    throw new InvalidOperationException(
                        "Each recovered exhibition stage must be explicitly linked from its episode.");
                }
            }
        }

        foreach (var exhibitionStage in groups.SelectMany(group => group.ExhibitionStages))
        {
            if (exhibitionStage.TimeLimitSeconds <= 0 ||
                exhibitionStage.FixedRoster.Any(unit => unit.Level <= 0 || unit.UnitRank <= 0) ||
                exhibitionStage.EnemyPositions.Any(position => position is < 1 or > 9))
            {
                throw new InvalidOperationException(
                    "Recovered exhibition stage combat metadata is invalid.");
            }
        }

        var expectedExpeditionCount = followupScope ? 6 : 6;
        if (groups.SelectMany(group => group.Expeditions).Count() != expectedExpeditionCount)
        {
            throw new InvalidOperationException("The recovered event catalog has an unexpected expedition scope.");
        }
    }

    private static void RequireUnique(IEnumerable<int> values, string description)
    {
        var materialized = values.ToArray();
        if (materialized.Distinct().Count() != materialized.Length)
        {
            throw new InvalidOperationException($"The recovered event catalog has duplicate {description}.");
        }
    }

    private static JsonElement RequireObject(JsonElement element, string name, string context)
    {
        var property = RequireProperty(element, name, context);
        if (property.ValueKind != JsonValueKind.Object)
        {
            throw new InvalidOperationException($"{context}.{name} must be a JSON object.");
        }

        return property;
    }

    private static int? OptionalInt(JsonElement element, string name, string context)
    {
        if (!element.TryGetProperty(name, out var property) ||
            property.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var value))
        {
            return value;
        }

        throw new InvalidOperationException($"{context}.{name} must be an integer or null.");
    }

    private static JsonElement RequireArray(JsonElement element, string name, string context)
    {
        var property = RequireProperty(element, name, context);
        if (property.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException($"{context}.{name} must be a JSON array.");
        }

        return property;
    }

    private static void RequireEmptyArray(JsonElement element, string name, string context)
    {
        if (RequireArray(element, name, context).GetArrayLength() != 0)
        {
            throw new InvalidOperationException($"{context}.{name} must remain empty until economic behavior is recovered.");
        }
    }

    private static JsonElement RequireProperty(JsonElement element, string name, string context)
    {
        if (!element.TryGetProperty(name, out var property))
        {
            throw new InvalidOperationException($"The recovered event catalog is missing {context}.{name}.");
        }

        return property;
    }

    private static int RequireInt(JsonElement element, string name, string context)
    {
        var property = RequireProperty(element, name, context);
        if (!property.TryGetInt32(out var value))
        {
            throw new InvalidOperationException($"{context}.{name} must be an Int32.");
        }

        return value;
    }

    private static bool RequireBoolean(JsonElement element, string name, string context)
    {
        var property = RequireProperty(element, name, context);
        if (property.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            throw new InvalidOperationException($"{context}.{name} must be a Boolean.");
        }

        return property.GetBoolean();
    }

    private static string RequireString(JsonElement element, string name, string context)
    {
        var value = OptionalString(element, name, context);
        return value ?? throw new InvalidOperationException($"{context}.{name} must be a non-null string.");
    }

    private static string? OptionalString(JsonElement element, string name, string context)
    {
        var property = RequireProperty(element, name, context);
        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Null => null,
            _ => throw new InvalidOperationException($"{context}.{name} must be a string or null.")
        };
    }

    private static string? OptionalStringWhenPresent(
        JsonElement element,
        string name,
        string context)
    {
        if (!element.TryGetProperty(name, out var property))
        {
            return null;
        }

        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Null => null,
            _ => throw new InvalidOperationException($"{context}.{name} must be a string or null.")
        };
    }

    private static IReadOnlyList<T> ReadOnlyList<T>(IEnumerable<T> values) =>
        Array.AsReadOnly(values.ToArray());

    private static IReadOnlyDictionary<int, TValue> ReadOnlyDictionary<TValue>(Dictionary<int, TValue> values) =>
        new ReadOnlyDictionary<int, TValue>(values);
}

public sealed record RecoveredEventGroup(
    int EventGroupId,
    int EventTopGroupId,
    RecoveredEventRootEvent RootEvent,
    RecoveredEventTopResources TopResources,
    IReadOnlyList<RecoveredEventEpisode> Episodes,
    IReadOnlyList<RecoveredExhibitionStage> ExhibitionStages,
    IReadOnlyList<RecoveredEventStage> Stages,
    IReadOnlyList<RecoveredRelatedEvent> RelatedEvents,
    IReadOnlyList<RecoveredExpedition> Expeditions,
    IReadOnlyList<RecoveredStageTypeDifficultyRule> StageTypeDifficultyIndex,
    RecoveredEventRestoration Restoration);

public sealed record RecoveredEventRestoration(
    string EventTopProtocol,
    string ExpeditionAcceptProtocol,
    string ExpeditionCompletionProtocol,
    string ExpeditionSettlement,
    string ShopTransactions,
    string GachaInventoryOrOdds);

public sealed record RecoveredEventRootEvent(
    int EventId,
    int EventType,
    string? Name,
    string? Description,
    RecoveredEventWindow Window,
    RecoveredEventChapterEntry ChapterEntry);

public sealed record RecoveredEventChapterEntry(
    int ChapterId,
    int FirstEpisodeId,
    string Status);

public sealed record RecoveredEventTopResources(
    string? RuleImagePath,
    string? BackgroundImagePath,
    string? LogoImagePath,
    string? ExchangeLogoImagePath,
    string? BgmPath,
    int LayoutType);

public sealed record RecoveredEventWindow(
    string Start,
    string End,
    string? ExchangeEnd);

public sealed record RecoveredEventEpisode(
    int EpisodeId,
    int ChapterId,
    int SortNo,
    string Name,
    string ScriptPath,
    string ResourceState,
    bool IsFirstEpisode,
    int? ExhibitionStageId);

public sealed record RecoveredExhibitionStage(
    int ExhibitionStageId,
    int EpisodeId,
    int FieldBackgroundId,
    int BgmPath,
    int TimeLimitSeconds,
    int EnemyDeckId,
    int ProloguePosition,
    int PrologueUnitId,
    int ProloguePerformanceId,
    IReadOnlyList<RecoveredExhibitionUnit> FixedRoster,
    IReadOnlyList<int> EnemyPositions);

public sealed record RecoveredExhibitionUnit(
    int Position,
    int UnitId,
    int Level,
    int UnitRank);

public sealed record RecoveredEventStage(
    int EventStageId,
    int StageId,
    int StageNo,
    int StageType,
    int Cost,
    IReadOnlyList<RecoveredUnlockCondition> RawUnlockConditionTuples,
    RecoveredEnemyDeck EnemyDeck)
{
    public int IsSkip { get; init; }
    public IReadOnlyList<RecoveredEventStageMission>? MissionRewards { get; init; }
    public RecoveredEventStageReward? CompleteMissionReward { get; init; }
}

public sealed record RecoveredEventStageMission(
    int Slot,
    int MissionId,
    int ConditionType,
    int ConditionId,
    int ConditionValue,
    RecoveredEventStageReward Reward);

public sealed record RecoveredEventStageReward(int AssortmentType, long AssetId, int Amount);

public sealed record RecoveredUnlockCondition(int Type, int Id, int Value);

public sealed record RecoveredEnemyDeck(
    int EnemyDeckId,
    IReadOnlyList<RecoveredEnemySlot> Slots);

public sealed record RecoveredEnemySlot(int Slot, int EnemyId);

public sealed record RecoveredRelatedEvent(
    int EventId,
    int EventType,
    string? Name,
    string? Description,
    RecoveredEventWindow Window);

public sealed record RecoveredExpedition(
    int ExpeditionId,
    int EventId,
    int ExpeditionGroupId,
    RecoveredEventWindow Window,
    IReadOnlyList<int> RequestIds);

public sealed record RecoveredStageTypeDifficultyRule(
    int SourceRuleId,
    int StageCategory,
    int StageType,
    int Difficulty,
    int UseStaminaMin,
    int UseStaminaMax);

internal static class RecoveredEventCatalogBooleanExtensions
{
    public static void ThrowIfFalse(this bool value, string message)
    {
        if (!value)
        {
            throw new InvalidOperationException(message);
        }
    }
}
