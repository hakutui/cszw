using System.Collections.ObjectModel;
using System.Text.Json;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable opt-in launch closure for the 63 Master-reconstructed event stages.
/// It supplements rather than replaces the Event 1 v1/v2 native-combat ledgers.
/// </summary>
public sealed class LaunchEventStageCatalog
{
    public const string FileName = "launch-event-stage-closure-v1.json";
    public const string SchemaVersion = "lostflag-launch-event-stage-closure/v1";
    public const string RevisionId = "lostflag-launch-event-stage-closure-v1";
    public const string CandidateCatalogFileName = "recovered-events-740-master-candidate-v2.json";
    public const string CandidateRevision = "recovered-events-740-master-candidate-v2";
    public const string FollowupSchemaVersion = "lostflag-followup-stage-closure/v1";

    private static readonly IReadOnlyDictionary<int, LaunchEventIdentity> ExpectedGroups =
        new ReadOnlyDictionary<int, LaunchEventIdentity>(new Dictionary<int, LaunchEventIdentity>
        {
            [1] = new(11, 101, 15), [2] = new(21, 201, 9),
            [3] = new(31, 303, 15), [4] = new(41, 401, 9), [5] = new(51, 501, 15)
        });

    private readonly IReadOnlyDictionary<int, LaunchEventStageGroup> groupsById;

    private LaunchEventStageCatalog(IReadOnlyList<LaunchEventStageGroup> groups)
    {
        Groups = Array.AsReadOnly(groups.ToArray());
        groupsById = new ReadOnlyDictionary<int, LaunchEventStageGroup>(
            Groups.ToDictionary(group => group.EventGroupId));
    }

    public IReadOnlyList<LaunchEventStageGroup> Groups { get; }

    public static LaunchEventStageCatalog LoadFromContentRoot(string contentRoot, string? fileName = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, fileName ?? FileName));
    }

    public static LaunchEventStageCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var document = JsonSerializer.Deserialize<ClosureDocument>(
            File.ReadAllText(path),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            })
            ?? throw new InvalidOperationException("The launch event stage closure is empty.");
        ValidateDocument(document);
        var groups = document.Groups!
            .Select(group => new LaunchEventStageGroup(
                group.EventGroupId,
                group.EventTopGroupId,
                group.RootEventId,
                Array.AsReadOnly(group.Stages!.Select(ToStage).ToArray())))
            .ToArray();
        if (document.SchemaVersion == FollowupSchemaVersion)
        {
            // Follow-up content extends the deployed five-event closure. An
            // import must continue to accept already-issued launch tickets.
            groups = Load(Path.Combine(Path.GetDirectoryName(path)!, FileName)).Groups
                .Concat(groups).ToArray();
        }
        return new LaunchEventStageCatalog(groups);
    }

    public bool IsPublishedStageSetClosed(int eventGroupId, IEnumerable<int> stageIds)
    {
        ArgumentNullException.ThrowIfNull(stageIds);
        if (!groupsById.TryGetValue(eventGroupId, out var group))
        {
            return false;
        }

        var selected = stageIds.ToArray();
        return selected.Length == group.Stages.Count &&
            selected.Distinct().Count() == selected.Length &&
            selected.All(group.StageIds.Contains);
    }

    public void ValidatePublishedStages(int eventGroupId, IEnumerable<int> stageIds)
    {
        ArgumentNullException.ThrowIfNull(stageIds);
        if (!groupsById.ContainsKey(eventGroupId))
        {
            throw new LaunchEventStagePublicationException(
                LaunchEventStagePublicationFailureReason.OutsideLaunchScope);
        }

        var selected = stageIds.ToArray();
        if (selected.Distinct().Count() != selected.Length)
        {
            throw new LaunchEventStagePublicationException(
                LaunchEventStagePublicationFailureReason.DuplicateStage);
        }

        if (!IsPublishedStageSetClosed(eventGroupId, selected))
        {
            throw new LaunchEventStagePublicationException(
                LaunchEventStagePublicationFailureReason.IncompleteStageSet);
        }
    }

    public bool TryGetGroup(int eventGroupId, out LaunchEventStageGroup? group) =>
        groupsById.TryGetValue(eventGroupId, out group);

    /// <summary>Checks this generated closure against the configured reconstructed Master catalog.</summary>
    public void ValidateAgainst(RecoveredEventCatalog eventCatalog)
    {
        ArgumentNullException.ThrowIfNull(eventCatalog);
        foreach (var group in Groups)
        {
            if (!eventCatalog.TryGetGroup(group.EventGroupId, out var recovered) ||
                recovered is null ||
                recovered.EventTopGroupId != group.EventTopGroupId ||
                recovered.RootEvent.EventId != group.RootEventId ||
                !recovered.Stages.Select(stage => stage.StageId)
                    .SequenceEqual(group.Stages.Select(stage => stage.StageId)))
            {
                throw new InvalidOperationException("The launch closure does not match the selected recovered event catalog.");
            }

            foreach (var stage in group.Stages)
            {
                var source = recovered.Stages.Single(candidate => candidate.StageId == stage.StageId);
                if (source.EventStageId != stage.EventStageId || source.StageNo != stage.StageNo ||
                    source.StageType != stage.StageType || source.Cost != stage.Cost ||
                    source.RawUnlockConditionTuples.Count != stage.RawUnlockConditionTuples.Count ||
                    !source.RawUnlockConditionTuples.SequenceEqual(stage.RawUnlockConditionTuples) ||
                    source.EnemyDeck.EnemyDeckId != stage.EnemyDeck.EnemyDeckId ||
                    !source.EnemyDeck.Slots.SequenceEqual(stage.EnemyDeck.Slots))
                {
                    throw new InvalidOperationException("The launch closure native binding differs from Master-reconstructed event data.");
                }
            }
        }
    }

    private static LaunchEventStage ToStage(StageDocument stage) => new(
        stage.EventStageId,
        stage.StageId,
        stage.StageNo,
        stage.StageType,
        stage.Cost,
        Array.AsReadOnly(stage.RawUnlockConditionTuples!
            .Select(condition => new RecoveredUnlockCondition(condition.Type, condition.Id, condition.Value))
            .ToArray()),
        new RecoveredEnemyDeck(stage.EnemyDeckId, Array.AsReadOnly(stage.EnemySlots!
            .Select(slot => new RecoveredEnemySlot(slot.Slot, slot.EnemyId)).ToArray())));

    private static void ValidateDocument(ClosureDocument document)
    {
        if (document.SchemaVersion == FollowupSchemaVersion)
        {
            ValidateFollowupDocument(document);
            return;
        }

        if (document.SchemaVersion != SchemaVersion || document.RevisionId != RevisionId ||
            document.Catalog is null || document.Counts is null || document.Groups is null ||
            document.DirectPackages is null || document.Publication is null ||
            document.Catalog.FileName != CandidateCatalogFileName ||
            document.Catalog.CandidateRevision != CandidateRevision ||
            document.Catalog.SchemaVersion != "recovered-events-740/v1" ||
            document.Catalog.MasterPackages?.Count != 6 ||
            document.Publication.AuthorizesPublication ||
            !document.Publication.RequiresExplicitLaunchProfile ||
            document.Counts.StageCount != 63 || document.Counts.DirectPackageCount != 284 ||
            document.DirectPackages.Count != 284 ||
            document.DirectPackages.Any(package => package.PhysicalState != "verified" || string.IsNullOrWhiteSpace(package.FileName)) ||
            document.DirectPackages.Select(package => package.FileName).Distinct(StringComparer.Ordinal).Count() != 284)
        {
            throw new InvalidOperationException("The launch event stage closure identity is invalid.");
        }

        if (document.Groups.Count != ExpectedGroups.Count ||
            document.Groups.Select(group => group.EventGroupId).Distinct().Count() != document.Groups.Count ||
            !document.Groups.Select(group => group.EventGroupId).Order().SequenceEqual(ExpectedGroups.Keys.Order()))
        {
            throw new InvalidOperationException("The launch closure must cover exactly event groups 1 through 5.");
        }

        var allStageIds = new HashSet<int>();
        var verifiedPackageNames = document.DirectPackages
            .Select(package => package.FileName)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var group in document.Groups)
        {
            if (!ExpectedGroups.TryGetValue(group.EventGroupId, out var expected) ||
                group.RootEventId != expected.RootEventId ||
                group.EventTopGroupId != expected.EventTopGroupId ||
                group.Stages is null || group.StageDirectPackages is null ||
                group.Stages.Count != expected.StageCount ||
                group.StageDirectPackages.Count != expected.StageCount)
            {
                throw new InvalidOperationException("The launch closure group identity is invalid.");
            }

            var directByStage = group.StageDirectPackages.ToDictionary(item => item.StageId);
            var stageIds = group.Stages.Select(stage => stage.StageId).ToArray();
            if (!stageIds.SequenceEqual(stageIds.Order()) || stageIds.Distinct().Count() != stageIds.Length ||
                stageIds.Any(stageId => !allStageIds.Add(stageId)))
            {
                throw new InvalidOperationException("The launch closure stage IDs are not unique and ordered.");
            }

            foreach (var stage in group.Stages)
            {
                if (stage.StageId <= 0 || stage.EventStageId <= 0 || stage.StageNo <= 0 ||
                    stage.Cost < 0 || stage.EnemyDeckId <= 0 ||
                    stage.RawUnlockConditionTuples?.Count != 3 || stage.EnemySlots?.Count != 9 ||
                    !stage.EnemySlots.Select(slot => slot.Slot).Order().SequenceEqual(Enumerable.Range(1, 9)) ||
                    !directByStage.TryGetValue(stage.StageId, out var direct) ||
                    direct.PackageNames is null || direct.PackageNames.Count == 0 ||
                    direct.PackageNames.Distinct(StringComparer.Ordinal).Count() != direct.PackageNames.Count ||
                    direct.PackageNames.Any(package => !verifiedPackageNames.Contains(package)))
                {
                    throw new InvalidOperationException("The launch closure has an incomplete native stage binding.");
                }
            }
        }

        if (allStageIds.Count != 63)
        {
            throw new InvalidOperationException("The launch closure does not cover all 54 stages.");
        }
    }

    private static void ValidateFollowupDocument(ClosureDocument document)
    {
        if (document.RevisionId != "lostflag-followup-stage-closure-v1" ||
            document.Catalog is null || document.Counts is null || document.Groups is null ||
            document.DirectPackages is null || document.Publication is null ||
            document.Catalog.FileName != "recovered-followup-events-740.json" ||
            document.Catalog.CandidateRevision is not ("followup-events-740-designed-v1" or "followup-events-740-designed-v2") ||
            document.Counts.StageCount <= 90 || document.Counts.DirectPackageCount != 3 ||
            document.Groups.Count < 6 || document.DirectPackages.Count != 3 ||
            document.Publication.AuthorizesPublication ||
            !document.Publication.RequiresExplicitLaunchProfile)
        {
            throw new InvalidOperationException("The follow-up launch closure identity is invalid.");
        }

        var stageIds = new HashSet<int>();
        var packageNames = document.DirectPackages.Select(package => package.FileName).ToHashSet(StringComparer.Ordinal);
        foreach (var group in document.Groups)
        {
            if (group.EventGroupId < 7 || group.EventTopGroupId <= 0 || group.RootEventId <= 0 ||
                group.Stages is null || group.StageDirectPackages is null ||
                group.Stages.Count == 0 || group.StageDirectPackages.Count != group.Stages.Count)
            {
                throw new InvalidOperationException("The follow-up launch closure group identity is invalid.");
            }

            var directByStage = group.StageDirectPackages.ToDictionary(item => item.StageId);
            foreach (var stage in group.Stages)
            {
                if (stage.StageId <= 0 || stage.EnemyDeckId <= 0 || stage.EnemySlots?.Count != 9 ||
                    !stage.EnemySlots.Select(slot => slot.Slot).Order().SequenceEqual(Enumerable.Range(1, 9)) ||
                    !stageIds.Add(stage.StageId) || !directByStage.TryGetValue(stage.StageId, out var direct) ||
                    direct.PackageNames is null || direct.PackageNames.Count == 0 ||
                    direct.PackageNames.Any(name => !packageNames.Contains(name)))
                {
                    throw new InvalidOperationException("The follow-up launch closure has an incomplete stage binding.");
                }
            }
        }

        if (stageIds.Count != document.Counts.StageCount)
        {
            throw new InvalidOperationException("The follow-up launch closure stage count is inconsistent.");
        }
    }

    private sealed class ClosureDocument
    {
        public string SchemaVersion { get; init; } = string.Empty;
        public string RevisionId { get; init; } = string.Empty;
        public CatalogDocument? Catalog { get; init; }
        public CountDocument? Counts { get; init; }
        public List<GroupDocument>? Groups { get; init; }
        public List<PackageDocument>? DirectPackages { get; init; }
        public PublicationDocument? Publication { get; init; }
    }

    private sealed class CatalogDocument
    {
        public string FileName { get; init; } = string.Empty;
        public string CandidateRevision { get; init; } = string.Empty;
        public string SchemaVersion { get; init; } = string.Empty;
        public List<PackageDocument>? MasterPackages { get; init; }
    }

    private sealed class CountDocument { public int StageCount { get; init; } public int DirectPackageCount { get; init; } }
    private sealed class PublicationDocument { public bool AuthorizesPublication { get; init; } public bool RequiresExplicitLaunchProfile { get; init; } }
    private sealed class PackageDocument
    {
        public string FileName { get; init; } = string.Empty;
        public string PhysicalState { get; init; } = string.Empty;
    }
    private sealed class GroupDocument
    {
        public int EventGroupId { get; init; }
        public int EventTopGroupId { get; init; }
        public int RootEventId { get; init; }
        public List<StageDocument>? Stages { get; init; }
        public List<StageDirectPackageDocument>? StageDirectPackages { get; init; }
    }
    private sealed class StageDocument
    {
        public int EventStageId { get; init; }
        public int StageId { get; init; }
        public int StageNo { get; init; }
        public int StageType { get; init; }
        public int Cost { get; init; }
        public int EnemyDeckId { get; init; }
        public List<UnlockConditionDocument>? RawUnlockConditionTuples { get; init; }
        public List<EnemySlotDocument>? EnemySlots { get; init; }
    }
    private sealed class UnlockConditionDocument { public int Type { get; init; } public int Id { get; init; } public int Value { get; init; } }
    private sealed class EnemySlotDocument { public int Slot { get; init; } public int EnemyId { get; init; } }
    private sealed class StageDirectPackageDocument { public int StageId { get; init; } public List<string>? PackageNames { get; init; } }
}

public sealed record LaunchEventStageGroup(
    int EventGroupId,
    int EventTopGroupId,
    int RootEventId,
    IReadOnlyList<LaunchEventStage> Stages)
{
    public IReadOnlySet<int> StageIds { get; } = Stages.Select(stage => stage.StageId).ToHashSet();
}

public sealed record LaunchEventStage(
    int EventStageId,
    int StageId,
    int StageNo,
    int StageType,
    int Cost,
    IReadOnlyList<RecoveredUnlockCondition> RawUnlockConditionTuples,
    RecoveredEnemyDeck EnemyDeck);

public enum LaunchEventStagePublicationFailureReason { OutsideLaunchScope, DuplicateStage, IncompleteStageSet }
public sealed class LaunchEventStagePublicationException(LaunchEventStagePublicationFailureReason reason) : InvalidOperationException($"Launch event stage publication validation failed: {reason}.")
{ public LaunchEventStagePublicationFailureReason Reason { get; } = reason; }
internal sealed record LaunchEventIdentity(int RootEventId, int EventTopGroupId, int StageCount);
