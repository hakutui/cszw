using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable standard random-drop slices for recovered event groups 1, 3, 4, and 5.
/// Group 2 requires an unsupported event-expedition lifecycle and is excluded.
/// This catalog intentionally follows only each stage's master_stage.drop_box_group_id;
/// event_stage_add_rewards uses separate conditional semantics and is not projected here.
/// </summary>
public sealed class EventBattleDropCatalog
{
    public const string FileName = "event-drop-master-57601.json";
    public const string SchemaVersion = "lostflag-event-battle-drop-master/v1";
    public const string RevisionId = "event-drop-master-57601/v1";

    private const string EmbeddedResourceName = "LostFlag.EventBattleDrops";
    private const string CatalogState = "immutable_static_content_only";
    private const string DropScope = "master_stage.drop_box_group_id_only";
    private const string ExpectedCatalogFileSha256 =
        "a9f56ca953369757ad04d3ddccdaba95d7000e0477b09164d68ef20661d22315";
    private const string ExpectedEventStageCatalog =
        "recovered-events-740-master-candidate-v2";
    private const string ExpectedEventStageCatalogSha256 =
        "5f09fb0a6ae9778e60fd274d99c13263c91e7f9d1e2ae6dce7fbf63aef58d1bb";
    private const string ExpectedDropBoxesCsvSha256 =
        "3030e1d95796ebea3d738653fcadc1c92ec409828b6bdfcb509ad9e8b39a243c";
    private const string ExpectedDropElementsCsvSha256 =
        "8cc3b9a2344d75347af69d8d69e207e6a607965342c42fd2809a968894f6282e";
    private const int ExpectedStageCount = 45;
    private const int ExpectedDropBoxCount = 75;
    private const int ExpectedDropElementGroupCount = 42;
    private const int ExpectedDropElementCount = 170;
    private const int ExpectedZeroWeightElementCount = 1;

    private static readonly IReadOnlyDictionary<int, int> ExpectedStageGroups =
        new ReadOnlyDictionary<int, int>(new Dictionary<int, int>
        {
            [5_001_101] = 5_001_111,
            [5_001_102] = 5_001_112,
            [5_001_103] = 5_001_113,
            [5_001_104] = 5_001_114,
            [5_001_105] = 5_001_115,
            [5_001_106] = 5_001_116,
            [5_001_107] = 5_001_117,
            [5_001_108] = 5_001_121,
            [5_001_109] = 5_001_122,
            [5_001_110] = 5_001_123,
            [5_001_111] = 5_001_124,
            [5_001_112] = 5_001_125,
            [5_001_113] = 5_001_131,
            [5_001_114] = 5_001_132,
            [5_001_115] = 5_001_133,
            [5_003_101] = 5_003_101,
            [5_003_102] = 5_003_101,
            [5_003_103] = 5_003_101,
            [5_003_104] = 5_003_101,
            [5_003_105] = 5_003_101,
            [5_003_106] = 5_003_101,
            [5_003_107] = 5_003_101,
            [5_003_108] = 5_003_102,
            [5_003_109] = 5_003_102,
            [5_003_110] = 5_003_102,
            [5_003_111] = 5_003_102,
            [5_003_112] = 5_003_102,
            [5_003_113] = 5_003_103,
            [5_003_114] = 5_003_104,
            [5_003_115] = 5_003_109,
            [5_005_101] = 5_005_101,
            [5_005_102] = 5_005_101,
            [5_005_103] = 5_005_101,
            [5_005_104] = 5_005_101,
            [5_005_105] = 5_005_101,
            [5_005_106] = 5_005_101,
            [5_005_107] = 5_005_101,
            [5_005_108] = 5_005_102,
            [5_005_109] = 5_005_102,
            [5_005_110] = 5_005_102,
            [5_005_111] = 5_005_102,
            [5_005_112] = 5_005_102,
            [5_005_113] = 5_005_104,
            [5_005_114] = 5_005_108,
            [5_005_115] = 5_005_110
        });

    private static readonly IReadOnlyDictionary<int, int> ExpectedElementTypeCounts =
        new ReadOnlyDictionary<int, int>(new Dictionary<int, int>
        {
            [1101] = 14,
            [2201] = 94,
            [2202] = 37,
            [2501] = 25
        });

    private static readonly HashSet<long> ExpectedExpeditionItemIds =
        [13_000_001, 13_000_002, 13_000_003];

    private static readonly HashSet<long> ExpectedGrowthEquipmentIds =
        [12_001, 22_001, 32_001];

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, OrdinaryMainlineDropStage> stagesById;
    private readonly IReadOnlyDictionary<int, IReadOnlyList<OrdinaryMainlineDropBox>>
        boxesByGroupId;
    private readonly IReadOnlyDictionary<int, OrdinaryMainlineDropElementGroup>
        elementGroupsById;

    private EventBattleDropCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        ElementTypeCounts = new ReadOnlyDictionary<int, int>(
            document.ElementTypeCounts!.ToDictionary(
                pair => int.Parse(
                    pair.Key,
                    System.Globalization.CultureInfo.InvariantCulture),
                pair => pair.Value));
        Stages = ReadOnly(document.Stages!);
        DropBoxes = ReadOnly(document.DropBoxes!);
        DropElementGroups = ReadOnly(document.DropElementGroups!.Select(group =>
            group with { Elements = ReadOnly(group.Elements) }));
        stagesById = new ReadOnlyDictionary<int, OrdinaryMainlineDropStage>(
            Stages.ToDictionary(stage => stage.StageId));
        boxesByGroupId = new ReadOnlyDictionary<int, IReadOnlyList<OrdinaryMainlineDropBox>>(
            DropBoxes
                .GroupBy(box => box.DropBoxGroupId)
                .ToDictionary(group => group.Key, group => ReadOnly(group)));
        elementGroupsById = new ReadOnlyDictionary<int, OrdinaryMainlineDropElementGroup>(
            DropElementGroups.ToDictionary(group => group.DropElementGroupId));
    }

    public EventBattleDropSourceRevision SourceRevision { get; }

    public EventBattleDropCounts Counts { get; }

    public IReadOnlyDictionary<int, int> ElementTypeCounts { get; }

    public IReadOnlyList<OrdinaryMainlineDropStage> Stages { get; }

    public IReadOnlyList<OrdinaryMainlineDropBox> DropBoxes { get; }

    public IReadOnlyList<OrdinaryMainlineDropElementGroup> DropElementGroups { get; }

    public static EventBattleDropCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        var path = Path.Combine(contentRoot, "Content", FileName);
        var bytes = LoadArtifactBytes(path);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, ExpectedCatalogFileSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The event battle drop catalog does not match the approved immutable artifact.");
        }

        var utf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(bytes),
            JsonOptions) ?? throw new InvalidOperationException(
            "The event battle drop catalog is empty.");
        Validate(document);
        return new EventBattleDropCatalog(WithFollowupDrops(WithRedWhiteDrops(document)));
    }

    private static CatalogDocument WithFollowupDrops(CatalogDocument document)
    {
        using var stream = typeof(EventBattleDropCatalog).Assembly
            .GetManifestResourceStream("LostFlag.FollowupEventDrops")
            ?? throw new InvalidDataException("The follow-up battle drop Master was not embedded.");
        var extra = JsonSerializer.Deserialize<FollowupDropDocument>(stream, JsonOptions)
            ?? throw new InvalidDataException("The follow-up battle drop Master is empty.");
        if (extra.SchemaVersion != "lostflag-followup-event-drops/v1" || extra.Stages.Count == 0)
            throw new InvalidDataException("Unsupported follow-up battle drop Master schema.");
        var boxesByGroup = extra.DropBoxes.GroupBy(box => box.DropBoxGroupId)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var elementsByGroup = extra.DropElementGroups.ToDictionary(group => group.DropElementGroupId);
        if (extra.Stages.Select(stage => stage.StageId).Distinct().Count() != extra.Stages.Count ||
            extra.DropBoxes.Select(box => box.BoxId).Distinct().Count() != extra.DropBoxes.Count ||
            extra.Stages.Any(stage => !boxesByGroup.ContainsKey(stage.DropBoxGroupId) &&
                (stage.StageId != 5093101 || stage.DropBoxGroupId != 0)) ||
            extra.DropBoxes.Any(box => box.ConditionType != 0 || box.DropElementPickNum != 1 ||
                box.Probability is < 0 or > 10_000 || !elementsByGroup.ContainsKey(box.DropElementGroupId)) ||
            extra.DropElementGroups.Any(group => !group.Elements.Any(element => element.Weight > 0) ||
                group.Elements.Any(element => element.DropElementGroupId != group.DropElementGroupId ||
                    element.Amount <= 0 || element.Weight < 0 || element.ElementType is not (1101 or 2201 or 2202 or 2501))))
            throw new InvalidDataException("The follow-up battle drop Master does not close its references.");
        var stages = document.Stages!.Concat(extra.Stages).OrderBy(row => row.StageId).ToArray();
        // Some historical groups share their drop boxes. Keep one original identity.
        var boxes = document.DropBoxes!.Concat(extra.DropBoxes).DistinctBy(row => row.BoxId).ToArray();
        var groups = document.DropElementGroups!.Concat(extra.DropElementGroups)
            .DistinctBy(row => row.DropElementGroupId).ToArray();
        var elements = groups.SelectMany(group => group.Elements).ToArray();
        return document with
        {
            Stages = stages,
            DropBoxes = boxes,
            DropElementGroups = groups,
            ElementTypeCounts = elements.GroupBy(row => row.ElementType)
                .ToDictionary(group => group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    group => group.Count()),
            Counts = document.Counts! with
            {
                EventStages = stages.Length, SelectedDropBoxes = boxes.Length,
                SelectedDropElementGroups = groups.Length, SelectedDropElements = elements.Length,
                ZeroWeightElements = elements.Count(row => row.Weight == 0)
            }
        };
    }

    private static CatalogDocument WithRedWhiteDrops(CatalogDocument document)
    {
        // Keep the deployed base artifact byte-for-byte intact. The additional
        // slice uses the same Master 57601 source and independent stage IDs.
        using var stream = typeof(EventBattleDropCatalog).Assembly
            .GetManifestResourceStream("LostFlag.RedWhiteBattleDrops")
            ?? throw new InvalidDataException("Red-white battle drops are missing.");
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant() !=
            "ae47aefc0e4e762eee427c4bcd5fd905fc11f69b9e2f7e6f207e5229cbdaef76")
            throw new InvalidDataException("Red-white battle drops differ from the approved Master slice.");
        var extra = JsonSerializer.Deserialize<CatalogDocument>(bytes, JsonOptions)
            ?? throw new InvalidDataException("Red-white battle drops are empty.");
        var stages = document.Stages!.Concat(extra.Stages!).OrderBy(row => row.StageId).ToArray();
        var boxes = document.DropBoxes!.Concat(extra.DropBoxes!).OrderBy(row => row.BoxId).ToArray();
        var groups = document.DropElementGroups!.Concat(extra.DropElementGroups!)
            .OrderBy(row => row.DropElementGroupId).ToArray();
        var elements = groups.SelectMany(group => group.Elements).ToArray();
        return document with
        {
            Stages = stages,
            DropBoxes = boxes,
            DropElementGroups = groups,
            ElementTypeCounts = elements.GroupBy(row => row.ElementType)
                .ToDictionary(group => group.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    group => group.Count()),
            Counts = document.Counts! with
            {
                EventStages = stages.Length,
                SelectedDropBoxes = boxes.Length,
                SelectedDropElementGroups = groups.Length,
                SelectedDropElements = elements.Length,
                ZeroWeightElements = elements.Count(row => row.Weight == 0)
            }
        };
    }

    public bool TryGetStage(int stageId, out OrdinaryMainlineDropStage? stage) =>
        stagesById.TryGetValue(stageId, out stage);

    public IReadOnlyList<OrdinaryMainlineDropBox> GetBoxesForStage(int stageId) =>
        stagesById.TryGetValue(stageId, out var stage) &&
        boxesByGroupId.TryGetValue(stage.DropBoxGroupId, out var boxes) ? boxes : [];

    public bool TryGetElementGroup(int dropElementGroupId, out OrdinaryMainlineDropElementGroup? group) =>
        elementGroupsById.TryGetValue(dropElementGroupId, out group);

    private static byte[] LoadArtifactBytes(string path)
    {
        if (File.Exists(path))
        {
            return File.ReadAllBytes(path);
        }

        using var stream = typeof(EventBattleDropCatalog).Assembly
            .GetManifestResourceStream(EmbeddedResourceName) ??
            throw new FileNotFoundException(
                "The event battle drop catalog is absent from both Content and embedded resources.",
                path);
        using var buffer = new MemoryStream();
        stream.CopyTo(buffer);
        return buffer.ToArray();
    }

    private static void Validate(CatalogDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            !string.Equals(document.DropScope, DropScope, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The event battle drop catalog schema or scope is not approved.");
        }

        ValidateSourceRevision(document.SourceRevision);
        ValidateCounts(document.Counts);
        ValidateStages(document.Stages);
        ValidateBoxes(document.DropBoxes, document.Stages!);
        ValidateElementGroups(document.DropElementGroups, document.DropBoxes!);
        ValidateElementTypeCounts(document.ElementTypeCounts, document.DropElementGroups!);
    }

    private static void ValidateSourceRevision(EventBattleDropSourceRevision? sourceRevision)
    {
        if (sourceRevision is null ||
            !string.Equals(
                sourceRevision.EventStageCatalog,
                ExpectedEventStageCatalog,
                StringComparison.Ordinal) ||
            !string.Equals(
                sourceRevision.EventStageCatalogSha256,
                ExpectedEventStageCatalogSha256,
                StringComparison.Ordinal) ||
            !string.Equals(sourceRevision.DropBoxesMasterVersion, "57601", StringComparison.Ordinal) ||
            !string.Equals(sourceRevision.DropElementsMasterVersion, "57601", StringComparison.Ordinal) ||
            !string.Equals(
                sourceRevision.DropBoxesCsvSha256,
                ExpectedDropBoxesCsvSha256,
                StringComparison.Ordinal) ||
            !string.Equals(
                sourceRevision.DropElementsCsvSha256,
                ExpectedDropElementsCsvSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The event battle drop catalog source revision is not approved.");
        }
    }

    private static void ValidateCounts(EventBattleDropCounts? counts)
    {
        if (counts is null ||
            counts.SourceDropBoxes != 3312 ||
            counts.SourceDropElements != 16031 ||
            counts.EventStages != ExpectedStageCount ||
            counts.SelectedDropBoxes != ExpectedDropBoxCount ||
            counts.SelectedDropElementGroups != ExpectedDropElementGroupCount ||
            counts.SelectedDropElements != ExpectedDropElementCount ||
            counts.ZeroWeightElements != ExpectedZeroWeightElementCount)
        {
            throw new InvalidOperationException(
                "The event battle drop catalog counts are not approved.");
        }
    }

    private static void ValidateStages(IReadOnlyList<OrdinaryMainlineDropStage>? stages)
    {
        if (stages is null ||
            stages.Count != ExpectedStageCount ||
            !stages.Select(stage => stage.StageId).SequenceEqual(
                stages.Select(stage => stage.StageId).Order()) ||
            stages.Select(stage => stage.StageId).Distinct().Count() != stages.Count ||
            stages.Any(stage =>
                !ExpectedStageGroups.TryGetValue(stage.StageId, out var expectedGroupId) ||
                stage.DropBoxGroupId != expectedGroupId) ||
            stages.Any(stage => stage.DropBoxGroupId <= 0))
        {
            throw new InvalidOperationException(
                "The event battle drop stages do not match the recovered Master associations.");
        }
    }

    private static void ValidateBoxes(
        IReadOnlyList<OrdinaryMainlineDropBox>? boxes,
        IReadOnlyList<OrdinaryMainlineDropStage> stages)
    {
        if (boxes is null ||
            boxes.Count != ExpectedDropBoxCount ||
            !boxes.Select(box => box.BoxId).SequenceEqual(
                boxes.Select(box => box.BoxId).Order()) ||
            boxes.Select(box => box.BoxId).Distinct().Count() != boxes.Count ||
            boxes.Any(box =>
                box.Probability is < 100 or > 10_000 ||
                box.ConditionType != 0 ||
                box.ConditionId != 0 ||
                box.ConditionValue != 0 ||
                box.DropElementGroupId <= 0 ||
                box.DropElementPickNum != 1 ||
                string.IsNullOrWhiteSpace(box.PeriodStartTime) ||
                string.IsNullOrWhiteSpace(box.PeriodEndTime)))
        {
            throw new InvalidOperationException(
                "The event battle drop boxes are incomplete or unsupported.");
        }

        var stageGroupIds = stages.Select(stage => stage.DropBoxGroupId).ToHashSet();
        var boxGroupIds = boxes.Select(box => box.DropBoxGroupId).ToHashSet();
        if (!stageGroupIds.SetEquals(boxGroupIds))
        {
            throw new InvalidOperationException(
                "The event battle drop box groups do not match the stage scope.");
        }
    }

    private static void ValidateElementGroups(
        IReadOnlyList<OrdinaryMainlineDropElementGroup>? groups,
        IReadOnlyList<OrdinaryMainlineDropBox> boxes)
    {
        if (groups is null ||
            groups.Count != ExpectedDropElementGroupCount ||
            !groups.Select(group => group.DropElementGroupId).SequenceEqual(
                groups.Select(group => group.DropElementGroupId).Order()) ||
            groups.Select(group => group.DropElementGroupId).Distinct().Count() != groups.Count)
        {
            throw new InvalidOperationException(
                "The event battle drop element groups are incomplete or unsorted.");
        }

        var referencedGroupIds = boxes.Select(box => box.DropElementGroupId).ToHashSet();
        if (!referencedGroupIds.SetEquals(groups.Select(group => group.DropElementGroupId)))
        {
            throw new InvalidOperationException(
                "The event battle drop boxes reference an incomplete element-group set.");
        }

        var elements = groups.SelectMany(group => group.Elements).ToArray();
        if (elements.Length != ExpectedDropElementCount ||
            elements.Select(element => element.ElementId).Distinct().Count() != elements.Length ||
            elements.Count(element => element.Weight == 0) != ExpectedZeroWeightElementCount)
        {
            throw new InvalidOperationException(
                "The event battle drop element rows are incomplete.");
        }

        foreach (var group in groups)
        {
            if (group.Elements.Count == 0 ||
                !group.Elements.Select(element => element.ElementId).SequenceEqual(
                    group.Elements.Select(element => element.ElementId).Order()) ||
                !group.Elements.Any(element => element.Weight > 0) ||
                group.Elements.Any(element =>
                    element.DropElementGroupId != group.DropElementGroupId ||
                    element.Weight < 0 ||
                    element.Amount <= 0 ||
                    !IsApprovedAsset(element)))
            {
                throw new InvalidOperationException(
                    $"Event battle drop element group {group.DropElementGroupId} is invalid.");
            }
        }
    }

    private static void ValidateElementTypeCounts(
        IReadOnlyDictionary<string, int>? declaredCounts,
        IReadOnlyList<OrdinaryMainlineDropElementGroup> groups)
    {
        var actualCounts = groups
            .SelectMany(group => group.Elements)
            .GroupBy(element => element.ElementType)
            .ToDictionary(group => group.Key, group => group.Count());
        if (declaredCounts is null ||
            declaredCounts.Count != ExpectedElementTypeCounts.Count ||
            declaredCounts.Any(pair =>
                !int.TryParse(pair.Key, out var type) ||
                !ExpectedElementTypeCounts.TryGetValue(type, out var expected) ||
                pair.Value != expected) ||
            !ExpectedElementTypeCounts.All(pair =>
                actualCounts.GetValueOrDefault(pair.Key) == pair.Value))
        {
            throw new InvalidOperationException(
                "The event battle drop element type counts are not approved.");
        }
    }

    private static bool IsApprovedAsset(OrdinaryMainlineDropElement element) =>
        element.ElementType switch
        {
            1101 => element.AssetId == 0,
            2201 => element.AssetId > 0,
            2202 => element.Amount == 1 && ExpectedExpeditionItemIds.Contains(element.AssetId),
            2501 => ExpectedGrowthEquipmentIds.Contains(element.AssetId),
            _ => false
        };

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string RevisionId,
        string CatalogState,
        string DropScope,
        EventBattleDropSourceRevision? SourceRevision,
        EventBattleDropCounts? Counts,
        IReadOnlyDictionary<string, int>? ElementTypeCounts,
        IReadOnlyList<OrdinaryMainlineDropStage>? Stages,
        IReadOnlyList<OrdinaryMainlineDropBox>? DropBoxes,
        IReadOnlyList<OrdinaryMainlineDropElementGroup>? DropElementGroups);

    private sealed record FollowupDropDocument(
        string SchemaVersion,
        string Source,
        IReadOnlyList<OrdinaryMainlineDropStage> Stages,
        IReadOnlyList<OrdinaryMainlineDropBox> DropBoxes,
        IReadOnlyList<OrdinaryMainlineDropElementGroup> DropElementGroups);
}

public sealed record EventBattleDropSourceRevision(
    string EventStageCatalog,
    string EventStageCatalogSha256,
    string DropBoxesMasterVersion,
    string DropElementsMasterVersion,
    string DropBoxesCsvSha256,
    string DropElementsCsvSha256);

public sealed record EventBattleDropCounts(
    int SourceDropBoxes,
    int SourceDropElements,
    int EventStages,
    int SelectedDropBoxes,
    int SelectedDropElementGroups,
    int SelectedDropElements,
    int ZeroWeightElements);
