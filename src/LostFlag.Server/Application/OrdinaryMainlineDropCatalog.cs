using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable 7.4.0 drop Master slice for the currently published ordinary
/// mainline stages. Selection semantics remain a separate versioned policy.
/// </summary>
public sealed class OrdinaryMainlineDropCatalog
{
    public const string FileName = "ordinary-mainline-drop-master-57601.json";
    public const string SchemaVersion = "lostflag-ordinary-mainline-drop-master/v1";
    public const string RevisionId = "ordinary-mainline-drop-master-57601/v1";
    public const string CatalogState = "immutable_static_content_only";
    public const int ExpectedPublishedStageCount = 423;
    public const int ExpectedDropBoxCount = 1269;
    public const int ExpectedDropElementGroupCount = 297;
    public const int ExpectedDropElementCount = 1205;
    public const int ExpectedZeroWeightElementCount = 162;

    private const string ExpectedMainlineRelease = "lostflag-mainline-bundle/v37";
    private const string ExpectedRuntimeProjection = "disabled_pending_roll_policy";
    private const string ExpectedCatalogFileSha256 =
        "1e03b4a2a5fc23aab4a19b5e2d4f533562496bf6174614877351bd7b236f9677";
    private const string ExpectedDropBoxesCsvSha256 =
        "3030e1d95796ebea3d738653fcadc1c92ec409828b6bdfcb509ad9e8b39a243c";
    private const string ExpectedDropElementsCsvSha256 =
        "8cc3b9a2344d75347af69d8d69e207e6a607965342c42fd2809a968894f6282e";

    private static readonly IReadOnlyDictionary<int, int> ExpectedElementTypeCounts =
        new ReadOnlyDictionary<int, int>(new Dictionary<int, int>
        {
            [1101] = 99,
            [2201] = 635,
            [2202] = 276,
            [2501] = 195
        });

    private static readonly HashSet<long> ExpectedExpeditionItemIds =
        [13_000_001, 13_000_002, 13_000_003, 13_000_029];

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

    private OrdinaryMainlineDropCatalog(CatalogDocument document)
    {
        Publication = document.Publication!;
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        ElementTypeCounts = new ReadOnlyDictionary<int, int>(
            document.ElementTypeCounts!.ToDictionary(
                pair => int.Parse(pair.Key, System.Globalization.CultureInfo.InvariantCulture),
                pair => pair.Value));
        Stages = ReadOnly(document.Stages!);
        DropBoxes = ReadOnly(document.DropBoxes!);
        DropElementGroups = ReadOnly(document.DropElementGroups!.Select(group =>
            group with { Elements = ReadOnly(group.Elements) }).ToArray());
        stagesById = new ReadOnlyDictionary<int, OrdinaryMainlineDropStage>(
            Stages.ToDictionary(stage => stage.StageId));
        boxesByGroupId = new ReadOnlyDictionary<int, IReadOnlyList<OrdinaryMainlineDropBox>>(
            DropBoxes
                .GroupBy(box => box.DropBoxGroupId)
                .ToDictionary(group => group.Key, group => ReadOnly(group.ToArray())));
        elementGroupsById = new ReadOnlyDictionary<int, OrdinaryMainlineDropElementGroup>(
            DropElementGroups.ToDictionary(group => group.DropElementGroupId));
    }

    public OrdinaryMainlineDropPublication Publication { get; }

    public OrdinaryMainlineDropSourceRevision SourceRevision { get; }

    public OrdinaryMainlineDropCounts Counts { get; }

    public IReadOnlyDictionary<int, int> ElementTypeCounts { get; }

    public IReadOnlyList<OrdinaryMainlineDropStage> Stages { get; }

    public IReadOnlyList<OrdinaryMainlineDropBox> DropBoxes { get; }

    public IReadOnlyList<OrdinaryMainlineDropElementGroup> DropElementGroups { get; }

    public static OrdinaryMainlineDropCatalog LoadFromContentRoot(
        string contentRoot,
        MainlineStageLedgerCatalog mainlineStageLedger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), mainlineStageLedger);
    }

    public static OrdinaryMainlineDropCatalog Load(
        string path,
        MainlineStageLedgerCatalog mainlineStageLedger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(mainlineStageLedger);
        var bytes = File.ReadAllBytes(path);
        var actualHash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        if (!string.Equals(actualHash, ExpectedCatalogFileSha256, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop catalog does not match the approved immutable artifact.");
        }

        var utf8 = new UTF8Encoding(
            encoderShouldEmitUTF8Identifier: false,
            throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(bytes),
            JsonOptions) ?? throw new InvalidOperationException(
            "The ordinary mainline drop catalog is empty.");
        Validate(document, mainlineStageLedger);
        return new OrdinaryMainlineDropCatalog(document);
    }

    public bool TryGetStage(int stageId, out OrdinaryMainlineDropStage? stage) =>
        stagesById.TryGetValue(stageId, out stage);

    public IReadOnlyList<OrdinaryMainlineDropBox> GetBoxesForStage(int stageId)
    {
        if (!stagesById.TryGetValue(stageId, out var stage) ||
            !boxesByGroupId.TryGetValue(stage.DropBoxGroupId, out var boxes))
        {
            return [];
        }

        return boxes;
    }

    public bool TryGetElementGroup(
        int dropElementGroupId,
        out OrdinaryMainlineDropElementGroup? group) =>
        elementGroupsById.TryGetValue(dropElementGroupId, out group);

    private static void Validate(
        CatalogDocument document,
        MainlineStageLedgerCatalog mainlineStageLedger)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            document.Publication is null ||
            !string.Equals(
                document.Publication.MainlineRelease,
                ExpectedMainlineRelease,
                StringComparison.Ordinal) ||
            !string.Equals(
                document.Publication.RuntimeProjection,
                ExpectedRuntimeProjection,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop catalog schema or publication state is not approved.");
        }

        ValidateSourceRevision(document.SourceRevision);
        ValidateCounts(document.Counts);
        ValidateStages(document.Stages, mainlineStageLedger);
        ValidateBoxes(document.DropBoxes, document.Stages!);
        ValidateElementGroups(document.DropElementGroups, document.DropBoxes!);
        ValidateElementTypeCounts(document.ElementTypeCounts, document.DropElementGroups!);
    }

    private static void ValidateSourceRevision(
        OrdinaryMainlineDropSourceRevision? sourceRevision)
    {
        if (sourceRevision is null ||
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
                "The ordinary mainline drop catalog source revision is not approved.");
        }
    }

    private static void ValidateCounts(OrdinaryMainlineDropCounts? counts)
    {
        if (counts is null ||
            counts.SourceDropBoxes != 3312 ||
            counts.SourceDropElements != 16031 ||
            counts.PublishedStages != ExpectedPublishedStageCount ||
            counts.SelectedDropBoxes != ExpectedDropBoxCount ||
            counts.SelectedDropElementGroups != ExpectedDropElementGroupCount ||
            counts.SelectedDropElements != ExpectedDropElementCount ||
            counts.ZeroWeightElements != ExpectedZeroWeightElementCount)
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop catalog counts are not approved.");
        }
    }

    private static void ValidateStages(
        IReadOnlyList<OrdinaryMainlineDropStage>? stages,
        MainlineStageLedgerCatalog mainlineStageLedger)
    {
        // The ordinary-drop Master now mirrors the whole published mainline scope, so
        // every published stage has a drop row. The superset tolerance is kept anyway:
        // a published stage without a drop row must stay startable and simply grant no
        // items rather than failing the battle.
        var published = MainlineReleaseCatalog.PublishedStageIds.ToHashSet();
        if (stages is null || stages.Count != ExpectedPublishedStageCount ||
            !stages.Select(stage => stage.StageId).SequenceEqual(
                stages.Select(stage => stage.StageId).Order()) ||
            stages.Select(stage => stage.StageId).Distinct().Count() != stages.Count ||
            stages.Any(stage =>
                !published.Contains(stage.StageId) ||
                stage.DropBoxGroupId <= 0 ||
                !mainlineStageLedger.TryGetCompleteStage(stage.StageId, out var ledgerStage) ||
                ledgerStage is null ||
                ledgerStage.DropBoxGroupId != stage.DropBoxGroupId))
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop stage scope does not match the published ledger.");
        }
    }

    private static void ValidateBoxes(
        IReadOnlyList<OrdinaryMainlineDropBox>? boxes,
        IReadOnlyList<OrdinaryMainlineDropStage> stages)
    {
        if (boxes is null || boxes.Count != ExpectedDropBoxCount ||
            !boxes.Select(box => box.BoxId).SequenceEqual(
                boxes.Select(box => box.BoxId).Order()) ||
            boxes.Select(box => box.BoxId).Distinct().Count() != boxes.Count ||
            boxes.Any(box =>
                box.Probability is < 100 or > 10000 ||
                box.ConditionType != 0 ||
                box.ConditionId != 0 ||
                box.ConditionValue != 0 ||
                box.DropElementGroupId <= 0 ||
                box.DropElementPickNum != 1 ||
                string.IsNullOrWhiteSpace(box.PeriodStartTime) ||
                string.IsNullOrWhiteSpace(box.PeriodEndTime)))
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop boxes are incomplete or unsupported.");
        }

        var stageGroupIds = stages.Select(stage => stage.DropBoxGroupId).ToHashSet();
        var boxGroupIds = boxes.Select(box => box.DropBoxGroupId).ToHashSet();
        if (!stageGroupIds.SetEquals(boxGroupIds))
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop box groups do not match the stage scope.");
        }
    }

    private static void ValidateElementGroups(
        IReadOnlyList<OrdinaryMainlineDropElementGroup>? groups,
        IReadOnlyList<OrdinaryMainlineDropBox> boxes)
    {
        if (groups is null || groups.Count != ExpectedDropElementGroupCount ||
            !groups.Select(group => group.DropElementGroupId).SequenceEqual(
                groups.Select(group => group.DropElementGroupId).Order()) ||
            groups.Select(group => group.DropElementGroupId).Distinct().Count() != groups.Count)
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop element groups are incomplete or unsorted.");
        }

        var boxGroupIds = boxes.Select(box => box.DropElementGroupId).ToHashSet();
        if (!boxGroupIds.SetEquals(groups.Select(group => group.DropElementGroupId)))
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop boxes reference an incomplete element-group set.");
        }

        var elements = groups.SelectMany(group => group.Elements).ToArray();
        if (elements.Length != ExpectedDropElementCount ||
            elements.Select(element => element.ElementId).Distinct().Count() != elements.Length ||
            elements.Count(element => element.Weight == 0) != ExpectedZeroWeightElementCount)
        {
            throw new InvalidOperationException(
                "The ordinary mainline drop element rows are incomplete.");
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
                    $"Ordinary mainline drop element group {group.DropElementGroupId} is invalid.");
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
                "The ordinary mainline drop element type counts are not approved.");
        }
    }

    private static bool IsApprovedAsset(OrdinaryMainlineDropElement element) =>
        element.ElementType switch
        {
            1101 => element.AssetId == 0,
            2201 => element.AssetId > 0,
            2202 => ExpectedExpeditionItemIds.Contains(element.AssetId),
            2501 => ExpectedGrowthEquipmentIds.Contains(element.AssetId),
            _ => false
        };

    private static IReadOnlyList<T> ReadOnly<T>(IEnumerable<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string RevisionId,
        string CatalogState,
        OrdinaryMainlineDropPublication? Publication,
        OrdinaryMainlineDropSourceRevision? SourceRevision,
        OrdinaryMainlineDropCounts? Counts,
        IReadOnlyDictionary<string, int>? ElementTypeCounts,
        IReadOnlyList<OrdinaryMainlineDropStage>? Stages,
        IReadOnlyList<OrdinaryMainlineDropBox>? DropBoxes,
        IReadOnlyList<OrdinaryMainlineDropElementGroup>? DropElementGroups);
}

public sealed record OrdinaryMainlineDropPublication(
    string MainlineRelease,
    string RuntimeProjection);

public sealed record OrdinaryMainlineDropSourceRevision(
    string DropBoxesMasterVersion,
    string DropElementsMasterVersion,
    string DropBoxesCsvSha256,
    string DropElementsCsvSha256);

public sealed record OrdinaryMainlineDropCounts(
    int SourceDropBoxes,
    int SourceDropElements,
    int PublishedStages,
    int SelectedDropBoxes,
    int SelectedDropElementGroups,
    int SelectedDropElements,
    int ZeroWeightElements);

public sealed record OrdinaryMainlineDropStage(
    int StageId,
    int DropBoxGroupId);

public sealed record OrdinaryMainlineDropBox(
    int BoxId,
    int DropBoxGroupId,
    int Probability,
    int ConditionType,
    int ConditionId,
    int ConditionValue,
    int DropElementGroupId,
    int DropElementPickNum,
    int PreviewPriority,
    string PeriodStartTime,
    string PeriodEndTime);

public sealed record OrdinaryMainlineDropElementGroup(
    int DropElementGroupId,
    IReadOnlyList<OrdinaryMainlineDropElement> Elements);

public sealed record OrdinaryMainlineDropElement(
    int ElementId,
    int DropElementGroupId,
    int Weight,
    int ElementType,
    long AssetId,
    int Amount,
    int PreviewPriority);
