using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Storage;

/// <summary>
/// Immutable story_id=3 Master archive. Rewards, probabilities, economy, and
/// player-state/playback semantics are deliberately absent.
/// </summary>
public sealed class RecoveredEventStoryArchive
{
    public const string FileName = "recovered-event-story-archive-740.json";

    private readonly IReadOnlyDictionary<int, RecoveredEventStoryChapter> chaptersById;
    private readonly IReadOnlyDictionary<int, RecoveredEventStoryEpisode> episodesById;
    private readonly IReadOnlyDictionary<int, RecoveredEventStoryExhibition> exhibitionsById;
    private readonly IReadOnlyDictionary<int, RecoveredEventStoryEventLink> linksByEventId;

    private RecoveredEventStoryArchive(
        IReadOnlyList<RecoveredEventStoryChapter> chapters,
        IReadOnlyList<RecoveredEventStoryEventLink> links,
        IReadOnlyList<RecoveredInvalidEventChapterReference> invalidReferences,
        IReadOnlyList<RecoveredEventStoryExhibition> exhibitions,
        RecoveredEventStoryDataCoverage storyDataCoverage,
        RecoveredEventStoryDirectResourceCoverage directResourceCoverage)
    {
        Chapters = chapters;
        EventChapterLinks = links;
        InvalidEventChapterReferences = invalidReferences;
        Exhibitions = exhibitions;
        StoryDataCoverage = storyDataCoverage;
        DirectResourceCoverage = directResourceCoverage;
        chaptersById = ReadOnlyDictionary(chapters.ToDictionary(x => x.ChapterId));
        episodesById = ReadOnlyDictionary(chapters.SelectMany(x => x.Episodes).ToDictionary(x => x.EpisodeId));
        exhibitionsById = ReadOnlyDictionary(exhibitions.ToDictionary(x => x.ExhibitionStageId));
        linksByEventId = ReadOnlyDictionary(links.ToDictionary(x => x.EventId));
    }

    public IReadOnlyList<RecoveredEventStoryChapter> Chapters { get; }
    public IReadOnlyList<RecoveredEventStoryEventLink> EventChapterLinks { get; }
    public IReadOnlyList<RecoveredInvalidEventChapterReference> InvalidEventChapterReferences { get; }
    public IReadOnlyList<RecoveredEventStoryExhibition> Exhibitions { get; }
    public RecoveredEventStoryDataCoverage StoryDataCoverage { get; }
    public RecoveredEventStoryDirectResourceCoverage DirectResourceCoverage { get; }
    public int TotalEpisodeCount => episodesById.Count;
    public int TotalValidEventChapterLinkCount => linksByEventId.Count;
    public int TotalExhibitionCount => exhibitionsById.Count;

    public static RecoveredEventStoryArchive LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, FileName));
    }

    public static RecoveredEventStoryArchive Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var utf8 = new UTF8Encoding(false, true);
        using var document = JsonDocument.Parse(utf8.GetString(File.ReadAllBytes(path)));
        var root = document.RootElement;
        if (RequireString(root, "schema_version", "archive") != "recovered-event-story-archive-740/v1")
            throw new InvalidOperationException("Unsupported recovered event-story archive schema.");
        if (RequireString(root, "archive_state", "archive") != "immutable_static_evidence_only")
            throw new InvalidOperationException("Recovered event-story archive must remain immutable static evidence.");
        if (RequireInt(root, "story_id", "archive") != 3)
            throw new InvalidOperationException("Recovered event-story archive must contain story_id=3.");

        var publication = RequireObject(root, "publication", "archive");
        if (RequireBoolean(publication, "published", "archive.publication") ||
            RequireBoolean(publication, "playback_enabled", "archive.publication"))
            throw new InvalidOperationException("Recovered event-story archive cannot publish or enable playback.");

        var unsupported = RequireObject(root, "unsupported_or_unknown", "archive");
        RequireEmptyArray(unsupported, "rewards", "archive.unsupported_or_unknown");
        RequireEmptyArray(unsupported, "probabilities", "archive.unsupported_or_unknown");
        RequireEmptyArray(unsupported, "economy", "archive.unsupported_or_unknown");

        var source = RequireObject(root, "source", "archive");
        var storyDataCoverage = ParseStoryDataCoverage(
            RequireObject(source, "story_data_coverage", "archive.source"));
        var directResourceCoverage = ParseDirectResourceCoverage(
            RequireObject(source, "non_exhibition_direct_resource_coverage", "archive.source"));

        var chapters = RequireArray(root, "chapters", "archive").EnumerateArray().Select(ParseChapter).ToArray();
        var links = RequireArray(root, "event_chapter_links", "archive").EnumerateArray().Select(ParseLink).ToArray();
        var invalid = RequireArray(root, "invalid_event_chapter_refs", "archive").EnumerateArray().Select(ParseInvalid).ToArray();
        var exhibitions = RequireArray(root, "exhibitions", "archive").EnumerateArray().Select(ParseExhibition).ToArray();
        Validate(
            chapters,
            links,
            invalid,
            exhibitions,
            storyDataCoverage,
            directResourceCoverage);
        return new RecoveredEventStoryArchive(
            ReadOnlyList(chapters),
            ReadOnlyList(links),
            ReadOnlyList(invalid),
            ReadOnlyList(exhibitions),
            storyDataCoverage,
            directResourceCoverage);
    }

    public bool TryGetChapter(int id, out RecoveredEventStoryChapter? value) => chaptersById.TryGetValue(id, out value);
    public bool TryGetEpisode(int id, out RecoveredEventStoryEpisode? value) => episodesById.TryGetValue(id, out value);
    public bool TryGetExhibition(int id, out RecoveredEventStoryExhibition? value) => exhibitionsById.TryGetValue(id, out value);
    public bool TryGetEventChapterLink(int id, out RecoveredEventStoryEventLink? value) => linksByEventId.TryGetValue(id, out value);

    public IReadOnlyList<StoryChapter> BuildStoryChapters(
        IReadOnlySet<int>? releasedEpisodeIds = null)
    {
        releasedEpisodeIds ??= new HashSet<int>();
        return Chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .OrderBy(chapter => chapter.SortNo)
            .ThenBy(chapter => chapter.ChapterId)
            .Select(chapter =>
            {
                var episodes = chapter.Episodes
                    .OrderBy(episode => episode.SortNo)
                    .ThenBy(episode => episode.EpisodeId)
                    .Select(episode => new StoryEpisode(
                        episode.EpisodeId,
                        episode.ChapterId,
                        $"StoryData/{episode.EpisodeId}",
                        episode.SortNo,
                        episode.Name,
                        releasedEpisodeIds.Contains(episode.EpisodeId)))
                    .ToArray();
                return new StoryChapter(
                    chapter.ChapterId,
                    chapter.Name,
                    episodes.Any(episode => episode.IsReleased),
                    episodes);
            })
            .ToArray();
    }

    private static RecoveredEventStoryChapter ParseChapter(JsonElement e) => new(
        RequireInt(e, "id", "chapter"), RequireInt(e, "story_id", "chapter"),
        RequireInt(e, "sort_no", "chapter"), RequireInt(e, "unit_id", "chapter"),
        RequireString(e, "name", "chapter"), RequireString(e, "description", "chapter"),
        RequireString(e, "period_start_time", "chapter"), RequireString(e, "period_end_time", "chapter"),
        ReadOnlyList(RequireArray(e, "episodes", "chapter").EnumerateArray().Select(ParseEpisode)));

    private static RecoveredEventStoryEpisode ParseEpisode(JsonElement e)
    {
        var conditions = RequireArray(e, "unlock_conditions", "episode").EnumerateArray()
            .Select(x => new RecoveredEventStoryUnlockCondition(
                RequireInt(x, "type", "episode.unlock_condition"),
                RequireInt(x, "id", "episode.unlock_condition"),
                RequireInt(x, "value", "episode.unlock_condition"))).ToArray();
        if (conditions.Length > 2) throw new InvalidOperationException("An episode may retain at most two unlock conditions.");
        return new(
            RequireInt(e, "id", "episode"), RequireInt(e, "chapter_id", "episode"),
            RequireInt(e, "sort_no", "episode"), RequireString(e, "name", "episode"),
            RequireString(e, "description", "episode"), RequireString(e, "script_path", "episode"),
            RequireInt(e, "voice_type", "episode"), ReadOnlyList(conditions),
            RequireBoolean(e, "is_default_read", "episode"), RequireBoolean(e, "is_review_request", "episode"),
            RequireString(e, "period_start_time", "episode"), RequireString(e, "period_end_time", "episode"),
            OptionalString(e, "period_thumbnail_start_time", "episode"),
            OptionalInt(e, "exhibition_stage_id", "episode"));
    }

    private static RecoveredEventStoryEventLink ParseLink(JsonElement e)
    {
        var t = RequireObject(e, "top_resources", "event_chapter_link");
        if (!RequireBoolean(e, "valid", "event_chapter_link")) throw new InvalidOperationException("Invalid event link entered playable directory.");
        return new(
            RequireInt(e, "event_id", "event_chapter_link"), RequireInt(e, "chapter_id", "event_chapter_link"),
            RequireInt(e, "event_group_id", "event_chapter_link"), RequireInt(e, "event_top_group_id", "event_chapter_link"),
            RequireInt(e, "event_type", "event_chapter_link"), RequireString(e, "name", "event_chapter_link"),
            RequireString(e, "description", "event_chapter_link"), OptionalString(e, "list_image_path", "event_chapter_link"),
            OptionalInt(e, "auto_episode_id", "event_chapter_link"), RequireInt(e, "episode_read_check_flag", "event_chapter_link"),
            OptionalInt(e, "world_map_id", "event_chapter_link"), OptionalInt(e, "epilogue_episode_id", "event_chapter_link"),
            RequireString(e, "event_start_time", "event_chapter_link"), RequireString(e, "event_end_time", "event_chapter_link"),
            RequireString(e, "exchange_end_time", "event_chapter_link"),
            new(
                OptionalString(t, "rule_image_path", "top_resources"), OptionalString(t, "background_image_path", "top_resources"),
                OptionalString(t, "logo_image_path", "top_resources"), OptionalString(t, "exchange_logo_image_path", "top_resources"),
                OptionalString(t, "bgm_path", "top_resources"), RequireInt(t, "layout_type", "top_resources")));
    }

    private static RecoveredInvalidEventChapterReference ParseInvalid(JsonElement e) => new(
        RequireInt(e, "event_id", "invalid_event_chapter_ref"),
        RequireInt(e, "chapter_id", "invalid_event_chapter_ref"),
        RequireString(e, "reason", "invalid_event_chapter_ref"));

    private static RecoveredEventStoryDataCoverage ParseStoryDataCoverage(JsonElement e) => new(
        RequireInt(e, "expected_keys", "story_data_coverage"),
        RequireInt(e, "present_keys", "story_data_coverage"),
        RequireInt(e, "missing_keys", "story_data_coverage"),
        RequireInt(e, "missing_complete_pairs", "story_data_coverage"),
        RequireInt(e, "missing_non_exhibition_episodes", "story_data_coverage"),
        RequireInt(e, "present_exhibition_pairs", "story_data_coverage"),
        ReadOnlyList(
            RequireArray(e, "missing_exhibition_episode_ids", "story_data_coverage")
                .EnumerateArray()
                .Select(value => value.GetInt32())),
        RequireString(e, "classification", "story_data_coverage"));

    private static RecoveredEventStoryDirectResourceCoverage ParseDirectResourceCoverage(
        JsonElement e) => new(
        RequireInt(e, "audited_non_exhibition_episode_count", "non_exhibition_direct_resource_coverage"),
        RequireInt(e, "episodes_with_missing_keys", "non_exhibition_direct_resource_coverage"),
        RequireInt(e, "chapters_with_missing_keys", "non_exhibition_direct_resource_coverage"),
        RequireInt(e, "ambiguous_key_count", "non_exhibition_direct_resource_coverage"),
        ReadOnlyList(
            RequireArray(e, "missing_resource_keys", "non_exhibition_direct_resource_coverage")
                .EnumerateArray()
                .Select(value => value.GetString() ?? throw new InvalidOperationException(
                    "non_exhibition_direct_resource_coverage.missing_resource_keys must contain strings."))),
        ReadOnlyList(
            RequireArray(e, "direct_resource_candidate_chapter_ids", "non_exhibition_direct_resource_coverage")
                .EnumerateArray()
                .Select(value => value.GetInt32())),
        RequireString(e, "classification", "non_exhibition_direct_resource_coverage"));

    private static RecoveredEventStoryExhibition ParseExhibition(JsonElement e)
    {
        var roster = RequireArray(e, "fixed_roster", "exhibition").EnumerateArray().Select(x => new RecoveredEventStoryExhibitionUnit(
            RequireInt(x, "position", "exhibition.fixed_roster"), RequireInt(x, "source_id", "exhibition.fixed_roster"),
            RequireInt(x, "unit_id", "exhibition.fixed_roster"), RequireInt(x, "level", "exhibition.fixed_roster"),
            RequireInt(x, "promotion_level", "exhibition.fixed_roster"), RequireInt(x, "unit_rank", "exhibition.fixed_roster"))).ToArray();
        var slots = RequireArray(e, "enemy_slots", "exhibition").EnumerateArray().Select(x => new RecoveredEventStoryEnemySlot(
            RequireInt(x, "position", "exhibition.enemy_slot"), RequireInt(x, "enemy_id", "exhibition.enemy_slot"))).ToArray();
        var positions = RequireArray(e, "enemy_positions", "exhibition").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        if (!RequireBoolean(e, "playback_eligible", "exhibition") || roster.Length == 0 || slots.Length != 9 || positions.Length == 0)
            throw new InvalidOperationException("Exhibition metadata is incomplete or not playback-eligible.");
        return new(
            RequireInt(e, "exhibition_stage_id", "exhibition"), RequireInt(e, "episode_id", "exhibition"),
            RequireInt(e, "chapter_id", "exhibition"), RequireString(e, "name", "exhibition"),
            RequireString(e, "description", "exhibition"), RequireInt(e, "field_background_id", "exhibition"),
            RequireInt(e, "bgm_path", "exhibition"), RequireInt(e, "time_limit_seconds", "exhibition"),
            RequireInt(e, "field_width", "exhibition"), RequireInt(e, "enemy_deck_id", "exhibition"),
            ReadOnlyList(roster), ReadOnlyList(positions), ReadOnlyList(slots),
            RequireInt(e, "prologue_position", "exhibition"), RequireInt(e, "prologue_performance_id", "exhibition"),
            RequireString(e, "source_status", "exhibition"));
    }

    private static void Validate(
        IReadOnlyList<RecoveredEventStoryChapter> chapters,
        IReadOnlyList<RecoveredEventStoryEventLink> links,
        IReadOnlyList<RecoveredInvalidEventChapterReference> invalid,
        IReadOnlyList<RecoveredEventStoryExhibition> exhibitions,
        RecoveredEventStoryDataCoverage storyDataCoverage,
        RecoveredEventStoryDirectResourceCoverage directResourceCoverage)
    {
        if (chapters.Count != 45 || chapters.Any(x => x.StoryId != 3)) throw new InvalidOperationException("Archive must contain exactly 45 story_id=3 chapters.");
        var episodes = chapters.SelectMany(x => x.Episodes).ToArray();
        if (episodes.Length != 639) throw new InvalidOperationException("Archive must contain exactly 639 episodes.");
        if (links.Count != 63 || invalid.Count != 2 || exhibitions.Count != 51) throw new InvalidOperationException("Archive counts must be 63 links, 2 diagnostics, and 51 exhibitions.");
        Unique(chapters.Select(x => x.ChapterId), "chapter IDs"); Unique(episodes.Select(x => x.EpisodeId), "episode IDs");
        Unique(links.Select(x => x.EventId), "event IDs"); Unique(invalid.Select(x => x.EventId), "invalid event IDs"); Unique(exhibitions.Select(x => x.ExhibitionStageId), "exhibition IDs");
        if (links.Select(x => x.EventId).Intersect(invalid.Select(x => x.EventId)).Any()) throw new InvalidOperationException("Bad event references must not enter playback directory.");
        var expected = new[] { new RecoveredInvalidEventChapterReference(321, 303200, "chapter_id_not_in_story_3"), new RecoveredInvalidEventChapterReference(401, 304000, "chapter_id_not_in_story_3") };
        if (!invalid.OrderBy(x => x.EventId).SequenceEqual(expected)) throw new InvalidOperationException("Known bad event references changed.");
        var chaptersById = chapters.ToDictionary(x => x.ChapterId); var episodesById = episodes.ToDictionary(x => x.EpisodeId);
        foreach (var c in chapters) if (c.Episodes.Any(x => x.ChapterId != c.ChapterId)) throw new InvalidOperationException("Episode chapter relation is inconsistent.");
        foreach (var l in links) if (!chaptersById.ContainsKey(l.ChapterId) || (l.AutoEpisodeId is not null && !episodesById.ContainsKey(l.AutoEpisodeId.Value))) throw new InvalidOperationException("Playable event link points outside story archive.");
        foreach (var x in exhibitions)
        {
            if (!episodesById.TryGetValue(x.EpisodeId, out var ep) || ep.ChapterId != x.ChapterId || ep.ExhibitionStageId != x.ExhibitionStageId || x.TimeLimitSeconds <= 0 || x.EnemySlots.Count != 9 || !x.EnemyPositions.SequenceEqual(x.EnemySlots.Where(s => s.EnemyId != 0).Select(s => s.Position)))
                throw new InvalidOperationException("Exhibition relation or combat metadata is inconsistent.");
        }
        if (episodes.Count(x => x.ExhibitionStageId is not null) != 51) throw new InvalidOperationException("Exactly 51 episodes must link exhibitions.");
        var missingEpisodeIds = storyDataCoverage.MissingExhibitionEpisodeIds.ToHashSet();
        if (storyDataCoverage.ExpectedKeys != episodes.Length * 2 ||
            storyDataCoverage.PresentKeys != 1184 ||
            storyDataCoverage.MissingKeys != 94 ||
            storyDataCoverage.PresentKeys + storyDataCoverage.MissingKeys != storyDataCoverage.ExpectedKeys ||
            storyDataCoverage.MissingCompletePairs != 47 ||
            storyDataCoverage.MissingKeys != storyDataCoverage.MissingCompletePairs * 2 ||
            storyDataCoverage.MissingNonExhibitionEpisodes != 0 ||
            storyDataCoverage.PresentExhibitionPairs != 4 ||
            missingEpisodeIds.Count != 47 ||
            missingEpisodeIds.Any(episodeId =>
                !episodesById.TryGetValue(episodeId, out var episode) ||
                episode.ExhibitionStageId is null) ||
            exhibitions.Count - missingEpisodeIds.Count != storyDataCoverage.PresentExhibitionPairs)
        {
            throw new InvalidOperationException("Recovered event-story StoryData coverage changed.");
        }

        var expectedCandidateChapterIds = chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .Select(chapter => chapter.ChapterId)
            .Order()
            .ToArray();
        if (directResourceCoverage.AuditedNonExhibitionEpisodeCount !=
                episodes.Count(episode => episode.ExhibitionStageId is null) ||
            directResourceCoverage.AuditedNonExhibitionEpisodeCount != 588 ||
            directResourceCoverage.EpisodesWithMissingKeys != 0 ||
            directResourceCoverage.ChaptersWithMissingKeys != 0 ||
            directResourceCoverage.AmbiguousKeyCount != 0 ||
            directResourceCoverage.MissingResourceKeys.Count != 0 ||
            !directResourceCoverage.DirectResourceCandidateChapterIds.SequenceEqual(expectedCandidateChapterIds) ||
            directResourceCoverage.DirectResourceCandidateChapterIds.Any(chapterId =>
                !chaptersById.TryGetValue(chapterId, out var chapter) || chapter.Episodes.Count == 0))
        {
            throw new InvalidOperationException("Recovered event-story direct-resource coverage changed.");
        }
    }

    private static void Unique(IEnumerable<int> values, string description)
    {
        var a = values.ToArray(); if (a.Distinct().Count() != a.Length) throw new InvalidOperationException("Duplicate " + description + ".");
    }

    private static JsonElement RequireObject(JsonElement e, string n, string c) { var p = RequireProperty(e, n, c); if (p.ValueKind != JsonValueKind.Object) throw new InvalidOperationException(c + "." + n + " must be object."); return p; }
    private static JsonElement RequireArray(JsonElement e, string n, string c) { var p = RequireProperty(e, n, c); if (p.ValueKind != JsonValueKind.Array) throw new InvalidOperationException(c + "." + n + " must be array."); return p; }
    private static void RequireEmptyArray(JsonElement e, string n, string c) { if (RequireArray(e, n, c).GetArrayLength() != 0) throw new InvalidOperationException(c + "." + n + " must remain empty."); }
    private static JsonElement RequireProperty(JsonElement e, string n, string c) { if (!e.TryGetProperty(n, out var p)) throw new InvalidOperationException("Missing " + c + "." + n + "."); return p; }
    private static int RequireInt(JsonElement e, string n, string c) { var p = RequireProperty(e, n, c); if (!p.TryGetInt32(out var v)) throw new InvalidOperationException(c + "." + n + " must be Int32."); return v; }
    private static bool RequireBoolean(JsonElement e, string n, string c) { var p = RequireProperty(e, n, c); if (p.ValueKind is not JsonValueKind.True and not JsonValueKind.False) throw new InvalidOperationException(c + "." + n + " must be Boolean."); return p.GetBoolean(); }
    private static string RequireString(JsonElement e, string n, string c) => OptionalString(e, n, c) ?? throw new InvalidOperationException(c + "." + n + " must be string.");
    private static string? OptionalString(JsonElement e, string n, string c) { var p = RequireProperty(e, n, c); return p.ValueKind switch { JsonValueKind.String => p.GetString(), JsonValueKind.Null => null, _ => throw new InvalidOperationException(c + "." + n + " must be string/null.") }; }
    private static int? OptionalInt(JsonElement e, string n, string c) { var p = RequireProperty(e, n, c); if (p.ValueKind == JsonValueKind.Null) return null; if (p.TryGetInt32(out var v)) return v; throw new InvalidOperationException(c + "." + n + " must be Int32/null."); }
    private static IReadOnlyList<T> ReadOnlyList<T>(IEnumerable<T> v) => Array.AsReadOnly(v.ToArray());
    private static IReadOnlyDictionary<int, T> ReadOnlyDictionary<T>(Dictionary<int, T> v) => new ReadOnlyDictionary<int, T>(v);
}

public sealed record RecoveredEventStoryChapter(int ChapterId, int StoryId, int SortNo, int UnitId, string Name, string Description, string PeriodStartTime, string PeriodEndTime, IReadOnlyList<RecoveredEventStoryEpisode> Episodes);
public sealed record RecoveredEventStoryEpisode(int EpisodeId, int ChapterId, int SortNo, string Name, string Description, string ScriptPath, int VoiceType, IReadOnlyList<RecoveredEventStoryUnlockCondition> UnlockConditions, bool IsDefaultRead, bool IsReviewRequest, string PeriodStartTime, string PeriodEndTime, string? PeriodThumbnailStartTime, int? ExhibitionStageId);
public sealed record RecoveredEventStoryUnlockCondition(int Type, int Id, int Value);
public sealed record RecoveredEventStoryEventLink(int EventId, int ChapterId, int EventGroupId, int EventTopGroupId, int EventType, string Name, string Description, string? ListImagePath, int? AutoEpisodeId, int EpisodeReadCheckFlag, int? WorldMapId, int? EpilogueEpisodeId, string EventStartTime, string EventEndTime, string ExchangeEndTime, RecoveredEventStoryTopResources TopResources);
public sealed record RecoveredEventStoryTopResources(string? RuleImagePath, string? BackgroundImagePath, string? LogoImagePath, string? ExchangeLogoImagePath, string? BgmPath, int LayoutType);
public sealed record RecoveredInvalidEventChapterReference(int EventId, int ChapterId, string Reason);
public sealed record RecoveredEventStoryExhibition(int ExhibitionStageId, int EpisodeId, int ChapterId, string Name, string Description, int FieldBackgroundId, int BgmPath, int TimeLimitSeconds, int FieldWidth, int EnemyDeckId, IReadOnlyList<RecoveredEventStoryExhibitionUnit> FixedRoster, IReadOnlyList<int> EnemyPositions, IReadOnlyList<RecoveredEventStoryEnemySlot> EnemySlots, int ProloguePosition, int ProloguePerformanceId, string SourceStatus);
public sealed record RecoveredEventStoryExhibitionUnit(int Position, int SourceId, int UnitId, int Level, int PromotionLevel, int UnitRank);
public sealed record RecoveredEventStoryEnemySlot(int Position, int EnemyId);
public sealed record RecoveredEventStoryDataCoverage(
    int ExpectedKeys,
    int PresentKeys,
    int MissingKeys,
    int MissingCompletePairs,
    int MissingNonExhibitionEpisodes,
    int PresentExhibitionPairs,
    IReadOnlyList<int> MissingExhibitionEpisodeIds,
    string Classification);
public sealed record RecoveredEventStoryDirectResourceCoverage(
    int AuditedNonExhibitionEpisodeCount,
    int EpisodesWithMissingKeys,
    int ChaptersWithMissingKeys,
    int AmbiguousKeyCount,
    IReadOnlyList<string> MissingResourceKeys,
    IReadOnlyList<int> DirectResourceCandidateChapterIds,
    string Classification);
