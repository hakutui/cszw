using System.Globalization;
using System.Text.Json;

namespace LostFlag.Server.Storage;

/// <summary>Exact ordinary-stage periods recovered from stages_57607.pack.</summary>
public sealed class FollowupEventStagePhaseCatalog
{
    public const string ResourceName = "LostFlag.FollowupEventStagePhases";
    private const string TimeFormat = "yyyy-MM-dd HH:mm:ss";
    private static readonly Lazy<FollowupEventStagePhaseCatalog> embedded = new(LoadEmbedded);
    private readonly IReadOnlyDictionary<int, Group> groups;

    private FollowupEventStagePhaseCatalog(IReadOnlyDictionary<int, Group> groups) => this.groups = groups;

    public static FollowupEventStagePhaseCatalog Default => embedded.Value;
    public int GroupCount => groups.Count;
    public int StageCount => groups.Values.Sum(group => group.Stages.Count);

    public static FollowupEventStagePhaseCatalog Load(string path)
    {
        using var stream = File.OpenRead(path);
        return Load(stream);
    }

    private static FollowupEventStagePhaseCatalog LoadEmbedded()
    {
        using var stream = typeof(FollowupEventStagePhaseCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Missing embedded phase catalog: {ResourceName}.");
        return Load(stream);
    }

    private static FollowupEventStagePhaseCatalog Load(Stream stream)
    {
        using var document = JsonDocument.Parse(stream);
        var root = document.RootElement;
        if (root.GetProperty("schema_version").GetString() != "lostflag-followup-stage-phases/v1" ||
            root.GetProperty("source").GetProperty("file_name").GetString() != "stages_57607.pack")
            throw new InvalidOperationException("Invalid follow-up phase source.");
        var groups = new Dictionary<int, Group>();
        foreach (var row in root.GetProperty("groups").EnumerateArray())
        {
            var id = row.GetProperty("event_group_id").GetInt32();
            var nativeId = row.GetProperty("native_event_group_id").GetInt32();
            var eventId = row.GetProperty("root_event_id").GetInt32();
            var start = ParseTime(row.GetProperty("start").GetString()!);
            var end = ParseTime(row.GetProperty("end").GetString()!);
            if (!EventReleasePolicy.IsFollowupEventGroup(id) || start >= end ||
                nativeId != (id == 8 ? 7 : id) || id == 8 && eventId != 72)
                throw new InvalidOperationException($"Invalid follow-up phase group: {id}.");
            var stages = new Dictionary<int, Period>();
            foreach (var phase in row.GetProperty("phases").EnumerateArray())
            {
                var period = new Period(ParseTime(phase.GetProperty("start").GetString()!),
                    ParseTime(phase.GetProperty("end").GetString()!));
                if (period.Start < start || period.End > end || period.Start >= period.End)
                    throw new InvalidOperationException($"Invalid stage period in group {id}.");
                foreach (var stage in phase.GetProperty("stage_ids").EnumerateArray())
                {
                    var stageId = stage.GetInt32();
                    if (id == 8 && stageId / 100 != 50072)
                        throw new InvalidOperationException("Logical group 8 must retain root 72 stages.");
                    stages.Add(stageId, period);
                }
            }
            var tops = row.TryGetProperty("top_phases", out var topPhases)
                ? topPhases.EnumerateArray().Select(top => new TopPhase(
                    ParseTime(top.GetProperty("period_start_time").GetString()!),
                    top.GetProperty("background_image_path").GetString()!,
                    top.GetProperty("bgm_path").GetString()!)).ToArray()
                : Array.Empty<TopPhase>();
            if (tops.Any(top => top.Start < start || top.Start >= end ||
                    string.IsNullOrWhiteSpace(top.Background)) ||
                tops.Select(top => top.Start).Distinct().Count() != tops.Length ||
                id == 93 && tops.Length != 31 || id != 93 && tops.Length != 0)
                throw new InvalidOperationException($"Invalid historical TOP phases in group {id}.");
            groups.Add(id, new Group(eventId, start, end, stages, tops));
        }
        if (groups.Count != root.GetProperty("group_count").GetInt32() ||
            groups.Values.Sum(group => group.Stages.Count) != root.GetProperty("stage_count").GetInt32() ||
            groups.Values.SelectMany(group => group.Stages.Keys).Distinct().Count() !=
                root.GetProperty("stage_count").GetInt32())
            throw new InvalidOperationException("Follow-up phase inventory does not match its source counts.");
        return new FollowupEventStagePhaseCatalog(groups);
    }

    public bool Covers(RecoveredEventGroup group) =>
        groups.TryGetValue(group.EventGroupId, out var source) &&
        source.RootEventId == group.RootEvent.EventId &&
        source.Start == ParseTime(group.RootEvent.Window.Start) &&
        source.End == ParseTime(group.RootEvent.Window.End) &&
        group.Stages.All(stage => source.Stages.ContainsKey(stage.StageId));

    public bool IsActive(RecoveredEventGroup group, int stageId, DateTimeOffset serverTime)
    {
        if (!Covers(group) || !groups[group.EventGroupId].Stages.TryGetValue(stageId, out var period))
            return false;
        // All published very-hard battles open together; progression remains a separate gate.
        if (FollowupEventBonusCatalog.Default.TryGetStage(stageId, out var stage) && stage!.Difficulty == 3)
        {
            var source = groups[group.EventGroupId];
            return source.Start <= serverTime.DateTime && serverTime.DateTime < source.End;
        }
        return period.Start <= serverTime.DateTime && serverTime.DateTime < period.End;
    }

    public RecoveredEventTopResources ResolveTop(RecoveredEventGroup group, DateTimeOffset serverTime)
    {
        if (!Covers(group)) return group.TopResources;
        var top = groups[group.EventGroupId].Tops.Where(top => top.Start <= serverTime.DateTime)
            .OrderByDescending(top => top.Start).FirstOrDefault();
        return top is null ? group.TopResources : group.TopResources with
        {
            BackgroundImagePath = top.Background,
            BgmPath = top.Bgm
        };
    }

    private static DateTime ParseTime(string value) => DateTime.ParseExact(
        value, TimeFormat, CultureInfo.InvariantCulture, DateTimeStyles.None);

    private sealed record Group(int RootEventId, DateTime Start, DateTime End,
        IReadOnlyDictionary<int, Period> Stages, IReadOnlyList<TopPhase> Tops);
    private sealed record Period(DateTime Start, DateTime End);
    private sealed record TopPhase(DateTime Start, string Background, string Bgm);
}
