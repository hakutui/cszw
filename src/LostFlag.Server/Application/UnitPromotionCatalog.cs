using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable 7.4.0 Promotion rows for every resource-complete playable unit.
/// The catalog describes client Master requirements; publication and ownership
/// remain separate runtime gates.
/// </summary>
public sealed class UnitPromotionCatalog
{
    public const string FileName = "unit-promotion-master-57201.json";
    public const string SchemaVersion = "lostflag-unit-promotion-catalog/v2";
    public const string RevisionId = "unit-promotion-master-57201/v2";
    public const string CatalogState = "immutable_static_content_only";
    public const int ExpectedPlayableUnitCount = 245;
    public const int ExpectedSourceRowCount = 3320;
    public const int ExpectedTransitionCount = 3075;
    public const int ExpectedMaterialItemCount = 16;
    public const int ItemAssortmentType = 2201;

    private const string ExpectedResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";
    private const string ExpectedPackageSha512 =
        "3ba8c9d0cf643027de01132ddcc64d1dd3c7b7a74484609d17b6f9ebe4af55c9cdae7cbcc889e2525f6af584a5acedb980766fe4bd5a04b4c65d70019dd28e83";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<(int UnitId, int BeforeLevel), UnitPromotionRule>
        rulesByState;
    private readonly IReadOnlyDictionary<int, UnitPromotionCatalogUnit> unitsById;

    private UnitPromotionCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        Units = ReadOnly(document.Units!);
        unitsById = new ReadOnlyDictionary<int, UnitPromotionCatalogUnit>(
            Units.ToDictionary(unit => unit.UnitId));
        rulesByState = new ReadOnlyDictionary<(int, int), UnitPromotionRule>(
            Units
                .SelectMany(unit => unit.Transitions)
                .ToDictionary(rule => (rule.UnitId, rule.BeforePromotionLevel)));
    }

    public UnitPromotionCatalogSourceRevision SourceRevision { get; }

    public UnitPromotionCatalogCounts Counts { get; }

    public IReadOnlyList<UnitPromotionCatalogUnit> Units { get; }

    public static UnitPromotionCatalog LoadFromContentRoot(
        string contentRoot,
        AlphaPlayableUnitCatalog playableUnitCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), playableUnitCatalog);
    }

    public static UnitPromotionCatalog Load(
        string path,
        AlphaPlayableUnitCatalog playableUnitCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(playableUnitCatalog);

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(File.ReadAllBytes(path)),
            JsonOptions) ?? throw new InvalidOperationException("The unit Promotion catalog is empty.");
        Validate(document, playableUnitCatalog);
        return new UnitPromotionCatalog(document);
    }

    public bool TryResolve(
        int unitId,
        int beforePromotionLevel,
        out UnitPromotionRule? rule) =>
        rulesByState.TryGetValue((unitId, beforePromotionLevel), out rule);

    // beforeLevel=0 names a transition TO level one, never the level-zero row.
    public bool TryGetCurrentState(int unitId, int promotionLevel, out UnitPromotionState? state)
    {
        state = null;
        if (!unitsById.TryGetValue(unitId, out var unit)) return false;
        if (promotionLevel == 0)
        {
            state = unit.ZeroLevelState;
            return true;
        }
        if (promotionLevel < 0 || !TryResolve(unitId, promotionLevel - 1, out var rule) ||
            rule is null) return false;
        state = new UnitPromotionState(rule.SourceId, rule.UnitId, rule.AfterPromotionLevel,
            rule.SkillMaxStep, rule.AdditionalMaxHp, rule.AdditionalAttack, rule.AdditionalDefense,
            rule.AdditionalSkillStepMaxLevel, rule.AdditionalSkillPassiveMaxLevel);
        return true;
    }

    public bool TryGetUnit(int unitId, out UnitPromotionCatalogUnit? unit) =>
        unitsById.TryGetValue(unitId, out unit);

    // Offline candidate instances only; release/resource checks remain a separate gate.
    private static void Validate(
        CatalogDocument document,
        AlphaPlayableUnitCatalog playableUnitCatalog)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The unit Promotion catalog schema or state is not approved.");
        }

        var revision = document.SourceRevision ??
            throw new InvalidOperationException("The unit Promotion source revision is missing.");
        if (!string.Equals(
                revision.ResourceSnapshotArchiveSha256,
                ExpectedResourceSnapshotArchiveSha256,
                StringComparison.Ordinal) ||
            !string.Equals(
                revision.RemotePath,
                "Master/unit_promotions_57201.pack",
                StringComparison.Ordinal) ||
            !string.Equals(revision.PackageVersion, "57201", StringComparison.Ordinal) ||
            !string.Equals(revision.PackageSha512, ExpectedPackageSha512, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The unit Promotion source revision is not approved.");
        }

        var counts = document.Counts ??
            throw new InvalidOperationException("The unit Promotion catalog counts are missing.");
        if (counts.PlayableUnits != ExpectedPlayableUnitCount ||
            counts.SourceRows != ExpectedSourceRowCount ||
            counts.Transitions != ExpectedTransitionCount ||
            counts.MaterialItems != ExpectedMaterialItemCount)
        {
            throw new InvalidOperationException(
                "The unit Promotion catalog counts are not approved.");
        }

        var units = document.Units ??
            throw new InvalidOperationException("The unit Promotion catalog units are missing.");
        if (units.Count != ExpectedPlayableUnitCount)
        {
            throw new InvalidOperationException(
                "The unit Promotion catalog does not contain every playable unit.");
        }

        var approvedUnitIds = playableUnitCatalog.Units
            .Select(unit => unit.UnitId)
            .ToHashSet();
        var seenUnitIds = new HashSet<int>();
        var materialIds = new HashSet<int>();
        var transitionCount = 0;
        var tenLevelUnits = 0;
        var fifteenLevelUnits = 0;
        foreach (var unit in units)
        {
            if (unit is null || unit.UnitId <= 0 || !approvedUnitIds.Contains(unit.UnitId) ||
                !seenUnitIds.Add(unit.UnitId) || unit.BaselineSkillMaxStep != 2 ||
                unit.MaximumPromotionLevel is not (10 or 15) ||
                unit.Transitions is null ||
                unit.Transitions.Count != unit.MaximumPromotionLevel)
            {
                throw new InvalidOperationException(
                    "The unit Promotion catalog has an invalid playable-unit sequence.");
            }

            var zero = unit.ZeroLevelState;
            if (zero is null || zero.UnitId != unit.UnitId ||
                zero.SourceId != checked(unit.UnitId * 100) || zero.PromotionLevel != 0 ||
                zero.SkillMaxStep != unit.BaselineSkillMaxStep ||
                zero.AdditionalMaxHp <= 0 || zero.AdditionalAttack <= 0 ||
                zero.AdditionalDefense != 0 || zero.AdditionalSkillStepMaxLevel != 0 ||
                zero.AdditionalSkillPassiveMaxLevel != 0)
            {
                throw new InvalidOperationException(
                    "The unit Promotion catalog has an invalid zero-level state.");
            }

            if (unit.MaximumPromotionLevel == 10)
            {
                tenLevelUnits++;
            }
            else
            {
                fifteenLevelUnits++;
            }

            for (var index = 0; index < unit.Transitions.Count; index++)
            {
                var rule = unit.Transitions[index];
                var beforeLevel = index;
                var afterLevel = index + 1;
                if (rule is null || rule.UnitId != unit.UnitId ||
                    rule.SourceId != checked(unit.UnitId * 100 + afterLevel) ||
                    rule.BeforePromotionLevel != beforeLevel ||
                    rule.AfterPromotionLevel != afterLevel ||
                    rule.MinimumUnitRank is not (0 or 3) ||
                    rule.MinimumUnitLevel != 1 ||
                    rule.SkillMaxStep is not (2 or 3) ||
                    rule.AdditionalMaxHp < 0 || rule.AdditionalAttack < 0 ||
                    rule.AdditionalDefense < 0 ||
                    rule.AdditionalSkillStepMaxLevel < 0 ||
                    rule.AdditionalSkillPassiveMaxLevel < 0 ||
                    rule.Materials is null || rule.Materials.Count != 3 ||
                    rule.Materials.Select(material => material.ItemId).Distinct().Count() != 3 ||
                    rule.Materials.Any(material =>
                        material.AssortmentType != ItemAssortmentType ||
                        material.ItemId <= 0 || material.Count is < 1 or > 64))
                {
                    throw new InvalidOperationException(
                        "The unit Promotion catalog has an invalid transition rule.");
                }

                foreach (var material in rule.Materials)
                {
                    materialIds.Add(material.ItemId);
                }
            }

            transitionCount += unit.Transitions.Count;
        }

        if (!seenUnitIds.SetEquals(approvedUnitIds) || tenLevelUnits != 120 ||
            fifteenLevelUnits != 125 || transitionCount != ExpectedTransitionCount ||
            materialIds.Count != ExpectedMaterialItemCount)
        {
            throw new InvalidOperationException(
                "The unit Promotion catalog coverage is not approved.");
        }
    }

    private static IReadOnlyList<T> ReadOnly<T>(IReadOnlyList<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string RevisionId,
        string CatalogState,
        UnitPromotionCatalogSourceRevision? SourceRevision,
        UnitPromotionCatalogCounts? Counts,
        IReadOnlyList<UnitPromotionCatalogUnit>? Units);
}

public sealed record UnitPromotionCatalogSourceRevision(
    string ResourceSnapshotArchiveSha256,
    string RemotePath,
    string PackageVersion,
    string PackageSha512);

public sealed record UnitPromotionCatalogCounts(
    int PlayableUnits,
    int SourceRows,
    int Transitions,
    int MaterialItems);

public sealed record UnitPromotionCatalogUnit(
    int UnitId,
    int MaximumPromotionLevel,
    int BaselineSkillMaxStep,
    IReadOnlyList<UnitPromotionRule> Transitions,
    UnitPromotionState? ZeroLevelState);

public sealed record UnitPromotionRule(
    int SourceId,
    int UnitId,
    int BeforePromotionLevel,
    int AfterPromotionLevel,
    int MinimumUnitRank,
    int MinimumUnitLevel,
    int SkillMaxStep,
    int AdditionalMaxHp,
    int AdditionalAttack,
    int AdditionalDefense,
    int AdditionalSkillStepMaxLevel,
    int AdditionalSkillPassiveMaxLevel,
    IReadOnlyList<UnitPromotionMaterial> Materials);

public sealed record UnitPromotionMaterial(int AssortmentType, int ItemId, int Count);

public sealed record UnitPromotionState(
    int SourceId,
    int UnitId,
    int PromotionLevel,
    int SkillMaxStep,
    int AdditionalMaxHp,
    int AdditionalAttack,
    int AdditionalDefense,
    int AdditionalSkillStepMaxLevel,
    int AdditionalSkillPassiveMaxLevel);
