using System.Collections.ObjectModel;
using System.Text.Json;

namespace LostFlag.Server.Application;

public sealed class UnitRankUpCatalog
{
    public const string FileName = "unit-rank-progression-57201.json";
    public const string SchemaVersion = "lostflag-unit-rank-progression-catalog/v1";
    public const string RevisionId = "unit-rank-progression-57201/v1";
    public const string MasterStaticRevision = "unit-ranks-and-units-master-57201/v1";
    public const string LocalRuleRevision = "unit-rank-local-compatibility-cost/v1";
    public const string CatalogState =
        "immutable_master_static_data_with_local_compatibility_costs";
    public const int CommonMaterialItemId = 2000001;
    public const int ItemAssortmentType = 2201;
    public const int ExpectedPlayableUnits = 245;
    public const int ExpectedSourceRows = 1225;
    public const int ExpectedTransitions = 980;

    private static readonly Lazy<IReadOnlyDictionary<int, int>> ExternalCosts = new(() =>
    {
        var rows = CatalogInput.Read<Dictionary<int, int>>("rank-costs");
        if (rows.Count != 4 || Enumerable.Range(1, 4).Any(rank => !rows.TryGetValue(rank, out var price) || price <= 0))
            throw new InvalidDataException("Invalid rank costs.");
        return new ReadOnlyDictionary<int, int>(rows);
    });
    private static IReadOnlyDictionary<int, int> ExpectedCosts => ExternalCosts.Value;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, UnitRankUpCatalogUnit> unitsById;
    private readonly IReadOnlyDictionary<(int UnitId, int BeforeRank), UnitRankUpRule>
        rulesByState;
    private readonly IReadOnlyDictionary<(int UnitId, int Rank), UnitRankState> rankStates;

    private UnitRankUpCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        rankStates = new ReadOnlyDictionary<(int, int), UnitRankState>(
            document.Units!.SelectMany(unit => unit.RankStates.Select(state => (unit.UnitId, State: state)))
                .ToDictionary(entry => (entry.UnitId, entry.State.Rank), entry => entry.State));
        Units = document.Units!
            .OrderBy(unit => unit.UnitId)
            .Select(
                unit => new UnitRankUpCatalogUnit(
                    unit.UnitId,
                    unit.SegmentItemId,
                    MaximumRank: 5,
                    unit.Transitions
                        .OrderBy(transition => transition.BeforeRank)
                        .Select(
                            transition => new UnitRankUpRule(
                                transition.TargetRank.MasterSourceId,
                                unit.UnitId,
                                transition.BeforeRank,
                                transition.AfterRank,
                                transition.ExclusiveMaterialItemId,
                                transition.GenericMaterialItemId,
                                transition.LocalCompatibilityTotalCost,
                                transition.TargetRank.EquipSlotNum,
                                transition.TargetRank.SkillCaps.StepMaxLevel,
                                transition.TargetRank.SkillCaps.PassiveMaxLevel,
                                transition.TargetRank.StatAdditions.MaxHp,
                                transition.TargetRank.StatAdditions.Attack,
                                transition.TargetRank.StatAdditions.Defense,
                                transition.TargetRank.StatAdditions.Ratio))
                        .ToArray()))
            .ToArray();
        unitsById = new ReadOnlyDictionary<int, UnitRankUpCatalogUnit>(
            Units.ToDictionary(unit => unit.UnitId));
        rulesByState = new ReadOnlyDictionary<(int, int), UnitRankUpRule>(
            Units
                .SelectMany(unit => unit.Transitions)
                .ToDictionary(rule => (rule.UnitId, rule.BeforeRank)));
    }

    public UnitRankUpCatalogSourceRevision SourceRevision { get; }

    public UnitRankUpCatalogCounts Counts { get; }

    public IReadOnlyList<UnitRankUpCatalogUnit> Units { get; }

    public static UnitRankUpCatalog LoadFromContentRoot(
        string contentRootPath,
        AlphaPlayableUnitCatalog playableCatalog) =>
        Load(
            Path.Combine(contentRootPath, "Content", FileName),
            playableCatalog);

    public static UnitRankUpCatalog Load(
        string path,
        AlphaPlayableUnitCatalog playableCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(playableCatalog);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            File.ReadAllText(path),
            JsonOptions) ?? throw new InvalidOperationException("Unit Rank-up catalog is empty.");
        Validate(document, playableCatalog);
        return new UnitRankUpCatalog(document);
    }

    public bool TryResolve(
        int unitId,
        int beforeRank,
        out UnitRankUpRule? rule) =>
        rulesByState.TryGetValue((unitId, beforeRank), out rule);

    public bool TryGetUnit(int unitId, out UnitRankUpCatalogUnit? unit) =>
        unitsById.TryGetValue(unitId, out unit);

    // Read the selected Master state, including Rank1; transition additions are not cumulative.
    internal bool TryGetState(int unitId, int rank, out UnitRankState? state) =>
        rankStates.TryGetValue((unitId, rank), out state);

    public static IReadOnlyDictionary<int, int> GetLocalCostSchedule() => ExpectedCosts;

    // Offline candidate instances only; original runtime singleton remains immutable.
    private static void Validate(
        CatalogDocument document,
        AlphaPlayableUnitCatalog playableCatalog)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            document.RevisionComponents is null ||
            !string.Equals(
                document.RevisionComponents.MasterStaticData,
                MasterStaticRevision,
                StringComparison.Ordinal) ||
            !string.Equals(
                document.RevisionComponents.LocalCompatibilityCost,
                LocalRuleRevision,
                StringComparison.Ordinal) ||
            document.LocalCompatibilityCost is null ||
            !string.Equals(
                document.LocalCompatibilityCost.RevisionId,
                LocalRuleRevision,
                StringComparison.Ordinal) ||
            !string.Equals(
                document.LocalCompatibilityCost.EvidenceBoundary,
                "not_original_server_dynamic_configuration",
                StringComparison.Ordinal) ||
            document.LocalCompatibilityCost.GenericMaterialItemId != CommonMaterialItemId ||
            !CostScheduleMatches(document.LocalCompatibilityCost.TotalCostByBeforeRank) ||
            document.SourceRevision is null ||
            string.IsNullOrWhiteSpace(document.SourceRevision.ResourceSnapshotArchiveSha256) ||
            !string.Equals(
                document.SourceRevision.UnitRanks.RemotePath,
                "Master/unit_ranks_57201.pack",
                StringComparison.Ordinal) ||
            !string.Equals(
                document.SourceRevision.Units.RemotePath,
                "Master/units_57201.pack",
                StringComparison.Ordinal) ||
            document.Counts is null ||
            document.Counts.PlayableUnits != ExpectedPlayableUnits ||
            document.Counts.UnitRankRows != ExpectedSourceRows ||
            document.Counts.Transitions != ExpectedTransitions ||
            document.Units is not { Count: ExpectedPlayableUnits })
        {
            throw new InvalidOperationException("Unit Rank-up catalog metadata is invalid.");
        }

        var playableIds = playableCatalog.Units
            .Where(unit => unit.SourceIsNotPlayable == 0 &&
                unit.ResourceClosure.CorePlayableResourcesPresent)
            .Select(unit => unit.UnitId)
            .Order()
            .ToArray();
        var catalogIds = document.Units.Select(unit => unit.UnitId).Order().ToArray();
        if (!catalogIds.SequenceEqual(playableIds) || catalogIds.Distinct().Count() != catalogIds.Length)
        {
            throw new InvalidOperationException(
                "Unit Rank-up catalog does not exactly cover the playable-unit catalog.");
        }

        var transitionCount = 0;
        foreach (var unit in document.Units)
        {
            if (unit.UnitId <= 0 || unit.SegmentItemId <= 0 ||
                unit.SegmentItemId == CommonMaterialItemId ||
                unit.RankStates is not { Count: 5 } ||
                unit.Transitions is not { Count: 4 } ||
                !unit.RankStates.Select(state => state.Rank).SequenceEqual([1, 2, 3, 4, 5]) ||
                unit.RankStates.Any(state => state.MasterSourceId <= 0 ||
                    state.EquipSlotNum is < 1 or > 4 || state.StatAdditions.Ratio <= 0))
            {
                throw new InvalidOperationException(
                    $"Unit {unit.UnitId} has invalid Rank-up catalog metadata.");
            }

            var expectedBeforeRank = 1;
            foreach (var transition in unit.Transitions.OrderBy(rule => rule.BeforeRank))
            {
                var target = transition.TargetRank;
                var expectedTarget = unit.RankStates.Single(
                    state => state.Rank == transition.AfterRank);
                if (transition.BeforeRank != expectedBeforeRank ||
                    transition.AfterRank != expectedBeforeRank + 1 ||
                    transition.ExclusiveMaterialItemId != unit.SegmentItemId ||
                    transition.GenericMaterialItemId != CommonMaterialItemId ||
                    transition.LocalCompatibilityTotalCost != ExpectedCosts[expectedBeforeRank] ||
                    target != expectedTarget ||
                    target.MasterSourceId <= 0 || target.Rank != transition.AfterRank ||
                    target.EquipSlotNum is < 1 or > 4 ||
                    target.SkillCaps.StepMaxLevel is < 1 or > 10 ||
                    target.SkillCaps.PassiveMaxLevel is < 1 or > 10 ||
                    target.StatAdditions.Ratio <= 0)
                {
                    throw new InvalidOperationException(
                        $"Unit {unit.UnitId} Rank {expectedBeforeRank} transition is invalid.");
                }

                expectedBeforeRank++;
                transitionCount++;
            }
        }

        if (transitionCount != ExpectedTransitions)
        {
            throw new InvalidOperationException("Unit Rank-up transition count is invalid.");
        }
    }

    private static bool CostScheduleMatches(IReadOnlyDictionary<string, int>? costs) =>
        costs is not null && costs.Count == ExpectedCosts.Count && ExpectedCosts.All(
            cost => costs.TryGetValue(
                        cost.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        out var value) &&
                    value == cost.Value);

    private sealed record CatalogDocument(
        string? SchemaVersion,
        string? RevisionId,
        string? CatalogState,
        UnitRankUpRevisionComponents? RevisionComponents,
        UnitRankUpCatalogSourceRevision? SourceRevision,
        UnitRankUpLocalCompatibilityCost? LocalCompatibilityCost,
        UnitRankUpCatalogCounts? Counts,
        IReadOnlyList<UnitRankUpRawUnit>? Units);
}

public sealed record UnitRankUpCatalogSourceRevision(
    string ResourceSnapshotArchiveSha256,
    UnitRankUpSourcePackage UnitRanks,
    UnitRankUpSourcePackage Units);

public sealed record UnitRankUpSourcePackage(
    string RemotePath,
    string PackageVersion,
    string PackageSha512);

public sealed record UnitRankUpRevisionComponents(
    string MasterStaticData,
    string LocalCompatibilityCost);

public sealed record UnitRankUpLocalCompatibilityCost(
    string RevisionId,
    string EvidenceBoundary,
    int GenericMaterialItemId,
    IReadOnlyDictionary<string, int> TotalCostByBeforeRank);

public sealed record UnitRankUpCatalogCounts(
    int PlayableUnits,
    int UnitRankRows,
    int Transitions);

internal sealed record UnitRankUpRawUnit(
    int UnitId,
    int SegmentItemId,
    IReadOnlyList<UnitRankState> RankStates,
    IReadOnlyList<UnitRankTransition> Transitions);

internal sealed record UnitRankState(
    int MasterSourceId,
    int Rank,
    int EquipSlotNum,
    UnitRankSkillCaps SkillCaps,
    UnitRankStatAdditions StatAdditions);

internal sealed record UnitRankSkillCaps(int StepMaxLevel, int PassiveMaxLevel);

internal sealed record UnitRankStatAdditions(
    int MaxHp,
    int Attack,
    int Defense,
    int Ratio);

internal sealed record UnitRankTransition(
    int BeforeRank,
    int AfterRank,
    int ExclusiveMaterialItemId,
    int GenericMaterialItemId,
    int LocalCompatibilityTotalCost,
    UnitRankState TargetRank);

public sealed record UnitRankUpCatalogUnit(
    int UnitId,
    int SegmentItemId,
    int MaximumRank,
    IReadOnlyList<UnitRankUpRule> Transitions);

public sealed record UnitRankUpRule(
    int SourceId,
    int UnitId,
    int BeforeRank,
    int AfterRank,
    int SegmentItemId,
    int CommonMaterialItemId,
    int TotalMaterialCost,
    int EquipSlotNum,
    int SkillStepMaxLevel,
    int SkillPassiveMaxLevel,
    int AdditionalMaxHp,
    int AdditionalAttack,
    int AdditionalDefense,
    int AdditionalRatio);
