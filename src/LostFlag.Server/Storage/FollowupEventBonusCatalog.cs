using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

/// <summary>Original ordinary-event bonus joins with explicit same-story rerun sharing.</summary>
internal sealed class FollowupEventBonusCatalog
{
    internal const string Revision = "native-followup-event-bonuses-740/v1";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };
    internal static FollowupEventBonusCatalog Default { get; } = Load();
    private readonly IReadOnlyDictionary<int, FollowupEventBonusGroup> groups;
    private readonly IReadOnlyDictionary<int, FollowupEventBonusGroup> sharedGroups;
    private readonly IReadOnlyDictionary<int, FollowupEventBonusStage> stages;
    private readonly IReadOnlyDictionary<int, OrdinaryMainlineDropBox> boxes;
    private readonly IReadOnlyDictionary<int, OrdinaryMainlineDropElementGroup> elementGroups;

    private FollowupEventBonusCatalog(Document document)
    {
        if (document.SchemaVersion != "lostflag-followup-event-bonuses/v1" || document.Revision != Revision ||
            document.Groups.Count != 48 || document.Groups.Sum(group => group.Effects.Count) != 1411 ||
            document.Stages.Count != 586 || document.DropBoxes.Count != 299 || document.DropElementGroups.Count != 299 ||
            document.Groups.Any(group => group.EventGroupId <= 5 || string.CompareOrdinal(group.SourceEndsAt, group.SourceStartsAt) <= 0 ||
                group.Effects.Any(effect => effect.Id <= 0 || effect.AnyType is not (10 or 20) || effect.AnyId <= 0 ||
                    effect.EffectType is not (20 or 30 or 40 or 50) || effect.Value is not (10000 or 12000 or 15000) ||
                    string.CompareOrdinal(effect.EndsAt, effect.StartsAt) < 0)) ||
            document.DropBoxes.Any(box => box.Probability != 0 || box.ConditionType != 0 || box.DropElementPickNum != 1) ||
            document.DropElementGroups.Any(group => !group.Elements.Any(element => element.Weight > 0) ||
                group.Elements.Any(element => element.DropElementGroupId != group.DropElementGroupId ||
                    element.Amount <= 0 || element.Weight < 0 || element.ElementType is not (1101 or 2201 or 2202 or 2501 or 10201))))
            throw new InvalidDataException("The follow-up event bonus Master is invalid.");

        groups = document.Groups.ToDictionary(group => group.EventGroupId);
        stages = document.Stages.ToDictionary(stage => stage.StageId);
        boxes = document.DropBoxes.ToDictionary(box => box.BoxId);
        elementGroups = document.DropElementGroups.ToDictionary(group => group.DropElementGroupId);
        if (stages.Values.Any(stage => !groups.ContainsKey(stage.EventGroupId) || stage.StageCategory != 3 ||
                (stage.DropBoxId == 0
                    ? stage.SourceRuleId != 0 || stage.SourceTable != "none"
                    : stage.SourceRuleId <= 0 || !boxes.ContainsKey(stage.DropBoxId) ||
                      stage.SourceTable is not ("event_stage_add_rewards" or "event_stage_unique_add_rewards"))) ||
            boxes.Values.Any(box => !elementGroups.ContainsKey(box.DropElementGroupId)))
            throw new InvalidDataException("The follow-up event bonus Master does not close its references.");

        using var sharedStream = typeof(FollowupEventBonusCatalog).Assembly
            .GetManifestResourceStream("LostFlag.SharedRerunEventBonuses")
            ?? throw new InvalidDataException("The shared rerun event bonuses are missing.");
        var shared = JsonSerializer.Deserialize<SharedDocument>(sharedStream, JsonOptions)
            ?? throw new InvalidDataException("The shared rerun event bonuses are empty.");
        int[] sharedIds = [1, 3, 5, 7, 8, 9, 11, 19, 21, 23, 25, 27, 29, 35, 39, 43, 57, 71, 75, 78, 85, 92];
        if (shared.SchemaVersion != "lostflag-shared-rerun-event-bonuses/v1" ||
            !shared.Groups.Select(group => group.EventGroupId).Order().SequenceEqual(sharedIds) ||
            shared.Groups.Any(group => string.CompareOrdinal(group.SourceEndsAt, group.SourceStartsAt) <= 0 ||
                group.Effects.Count == 0 ||
                group.Effects.Select(effect => (effect.AnyType, effect.AnyId, effect.EffectType)).Distinct().Count() != group.Effects.Count ||
                group.Effects.Any(effect => effect.Id <= 0 || effect.AnyType is not (10 or 20) || effect.AnyId <= 0 ||
                    effect.EffectType is not (20 or 30 or 40 or 50) || effect.Value is not (10000 or 12000 or 15000) ||
                    effect.StartsAt != group.SourceStartsAt || effect.EndsAt != group.SourceEndsAt)))
            throw new InvalidDataException("The shared rerun event bonuses are invalid.");
        sharedGroups = shared.Groups.ToDictionary(group => group.EventGroupId);
        if (shared.Stages.Count != 45 ||
            shared.Stages.Any(stage => stage.EventGroupId is not (1 or 3 or 5) || stage.StageCategory != 3 ||
                !sharedGroups.ContainsKey(stage.EventGroupId) || stages.ContainsKey(stage.StageId)) ||
            shared.DropBoxes.Any(box => boxes.ContainsKey(box.BoxId) || box.Probability != 0 ||
                box.ConditionType != 0 || box.DropElementPickNum != 1) ||
            shared.DropElementGroups.Any(group => elementGroups.ContainsKey(group.DropElementGroupId) ||
                !group.Elements.Any(element => element.Weight > 0) ||
                group.Elements.Any(element => element.DropElementGroupId != group.DropElementGroupId ||
                    element.Amount <= 0 || element.Weight < 0 || element.ElementType is not (1101 or 2201 or 2202 or 2501 or 10201))))
            throw new InvalidDataException("The original event bonus slots are invalid.");
        stages = stages.Values.Concat(shared.Stages).ToDictionary(stage => stage.StageId);
        boxes = boxes.Values.Concat(shared.DropBoxes).ToDictionary(box => box.BoxId);
        elementGroups = elementGroups.Values.Concat(shared.DropElementGroups).ToDictionary(group => group.DropElementGroupId);
        if (shared.Stages.Any(stage => stage.DropBoxId == 0
                ? stage.SourceRuleId != 0 || stage.SourceTable != "none"
                : stage.SourceRuleId <= 0 || !boxes.ContainsKey(stage.DropBoxId) ||
                  stage.SourceTable is not ("event_stage_add_rewards" or "event_stage_unique_add_rewards")) ||
            boxes.Values.Any(box => !elementGroups.ContainsKey(box.DropElementGroupId)))
            throw new InvalidDataException("The original event bonus slots do not close their references.");
    }

    internal IReadOnlyCollection<FollowupEventBonusGroup> Groups => groups.Values.ToArray();
    internal IReadOnlyCollection<FollowupEventBonusGroup> SharedGroups => sharedGroups.Values.ToArray();
    internal IReadOnlyCollection<FollowupEventBonusStage> Stages => stages.Values.ToArray();
    internal bool TryGetGroup(int id, out FollowupEventBonusGroup? group) =>
        sharedGroups.TryGetValue(id, out group) || groups.TryGetValue(id, out group);
    internal bool TryGetStage(int id, out FollowupEventBonusStage? stage) => stages.TryGetValue(id, out stage);
    internal OrdinaryMainlineDropBox GetBox(int id) => boxes[id];
    internal OrdinaryMainlineDropElementGroup GetElementGroup(int id) => elementGroups[id];

    private static FollowupEventBonusCatalog Load()
    {
        using var stream = typeof(FollowupEventBonusCatalog).Assembly.GetManifestResourceStream("LostFlag.FollowupEventBonuses")
            ?? throw new InvalidDataException("The follow-up event bonus Master is missing.");
        return new FollowupEventBonusCatalog(JsonSerializer.Deserialize<Document>(stream, JsonOptions)
            ?? throw new InvalidDataException("The follow-up event bonus Master is empty."));
    }

    private sealed record Document(string SchemaVersion, string Revision,
        IReadOnlyList<FollowupEventBonusGroup> Groups, IReadOnlyList<FollowupEventBonusStage> Stages,
        IReadOnlyList<OrdinaryMainlineDropBox> DropBoxes,
        IReadOnlyList<OrdinaryMainlineDropElementGroup> DropElementGroups);
    private sealed record SharedDocument(string SchemaVersion, IReadOnlyList<FollowupEventBonusGroup> Groups,
        IReadOnlyList<FollowupEventBonusStage> Stages, IReadOnlyList<OrdinaryMainlineDropBox> DropBoxes,
        IReadOnlyList<OrdinaryMainlineDropElementGroup> DropElementGroups);
}

internal sealed record FollowupEventBonusGroup(
    int EventGroupId, string SourceStartsAt, string SourceEndsAt, IReadOnlyList<FollowupEventBonusEffect> Effects)
{
    internal IReadOnlyDictionary<int, int> PointBonuses(int anyType) => new ReadOnlyDictionary<int, int>(
        Effects.Where(effect => effect.AnyType == anyType && effect.EffectType == 20)
            .ToDictionary(effect => effect.AnyId, effect => (effect.Value - 10000) / 100));

    internal int MaximumExtraDraws => Effects.Where(effect => effect.EffectType == 30).Sum(effect => effect.Value / 10000);
    internal long SourceDurationSeconds => (long)(Parse(SourceEndsAt) - Parse(SourceStartsAt)).TotalSeconds;

    internal int Calculate(IReadOnlyList<BattleDeckPositionSnapshot> deck, int effectType,
        DateTimeOffset? deploymentStartsAt, DateTimeOffset? deploymentEndsAt, DateTimeOffset? atUtc)
    {
        var total = 0;
        foreach (var position in deck)
        {
            total = checked(total + ForAsset(10, position.UnitId));
            foreach (var equipment in position.Equipments)
                total = checked(total + ForAsset(20, equipment.EquipmentId));
        }
        return total;

        int ForAsset(int anyType, int anyId) => Effects.Where(effect => effect.AnyType == anyType &&
                effect.AnyId == anyId && effect.EffectType == effectType &&
                IsActive(effect, deploymentStartsAt, deploymentEndsAt, atUtc))
            .Sum(effect => effectType == 30 ? effect.Value / 10000 : (effect.Value - 10000) / 100);
    }

    private bool IsActive(FollowupEventBonusEffect effect, DateTimeOffset? start, DateTimeOffset? end, DateTimeOffset? at)
    {
        // Old callers/fixtures use the complete profile. Live starts and skips
        // always provide the deployment window and freeze the time here.
        if (start is null || end is null || at is null) return true;
        var sourceStart = Parse(SourceStartsAt);
        var sourceEnd = Parse(SourceEndsAt);
        if (Parse(effect.StartsAt) > sourceEnd || Parse(effect.EndsAt) < sourceStart) return false;
        // All ordinary-event assets are effective from the activity opening.
        // Keep source overlap and the real activity boundary, without carrying
        // over historical character or mirror release-day restrictions.
        return at.Value >= start.Value && at.Value <= end.Value;
    }

    private static DateTimeOffset Parse(string value) => DateTimeOffset.ParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
}

internal sealed record FollowupEventBonusEffect(
    int Id, int AnyType, int AnyId, int EffectId, int EffectType, int Value, int Grade, string StartsAt, string EndsAt);
internal sealed record FollowupEventBonusStage(
    int StageId, int EventGroupId, int EventId, int StageCategory, int StageType, int Difficulty, int Stamina,
    string SourceTable, int SourceRuleId, int DropBoxId);
