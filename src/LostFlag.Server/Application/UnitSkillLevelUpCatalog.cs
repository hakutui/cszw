using System.Collections.ObjectModel;
using System.Text.Json;

namespace LostFlag.Server.Application;

public sealed class UnitSkillLevelUpCatalog
{
    public const string FileName = "unit-skill-progression-57701-v2.json";
    public const string SchemaVersion = "lostflag-unit-skill-progression-catalog/v2";
    public const string RevisionId = "unit-skill-progression-57701/v2";
    public const string CatalogState = "immutable_static_content_only";
    public const string RankPassiveRuleRevision = "unit-rank-passive-local/v1";
    public const int LearningType = 0;
    public const int ActiveSlot = 1;
    public const int BasePassiveSlot = 2;
    public const int RankPassiveSlot = 3;
    public const int RankPassiveUnlockRank = 3;
    public const int ExpectedPlayableUnits = 245;
    public const int ExpectedPublishedSkills = 735;
    public const int ExpectedUnresolvedRankSkills = 0;
    public const int ExpectedRankRows = 1225;
    public const int ExpectedPromotionRows = 3320;
    public const int ExpectedSkillLevelRows = 15;
    public const int ExpectedTransitions = 7865;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private static readonly Lazy<UnitSkillLevelUpCatalog> EmbeddedDefaultLazy =
        new(LoadEmbeddedDefault);

    private readonly IReadOnlyDictionary<int, UnitSkillLevelUpCatalogUnit> unitsById;
    private readonly IReadOnlyDictionary<(int UnitId, int LearningType, int SkillSlot),
        UnitSkillDefinition> skillsBySlot;
    private readonly IReadOnlyDictionary<int, UnitSkillLevelCost> costsByBeforeLevel;

    private UnitSkillLevelUpCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        LocalRuleRevision = document.LocalRuleRevision!;
        Counts = document.Counts!;
        Costs = document.SkillLevelGroups![0].Levels
            .OrderBy(level => level.Level)
            .ToArray();
        Units = document.Units!
            .OrderBy(unit => unit.UnitId)
            .Select(
                unit => new UnitSkillLevelUpCatalogUnit(
                    unit.UnitId,
                    unit.BasicRank,
                    unit.MaximumPromotionLevel,
                    unit.UnresolvedRankSkillId,
                    unit.RankCaps.OrderBy(cap => cap.Rank).ToArray(),
                    unit.PromotionCaps.OrderBy(cap => cap.PromotionLevel).ToArray(),
                    unit.Skills.OrderBy(skill => skill.SkillSlot).ToArray()))
            .ToArray();
        unitsById = new ReadOnlyDictionary<int, UnitSkillLevelUpCatalogUnit>(
            Units.ToDictionary(unit => unit.UnitId));
        skillsBySlot = new ReadOnlyDictionary<(int, int, int), UnitSkillDefinition>(
            Units
                .SelectMany(unit => unit.Skills)
                .ToDictionary(skill => (skill.UnitId, skill.LearningType, skill.SkillSlot)));
        costsByBeforeLevel = new ReadOnlyDictionary<int, UnitSkillLevelCost>(
            Costs.ToDictionary(level => level.Level));
    }

    public UnitSkillCatalogSourceRevision SourceRevision { get; }

    public string LocalRuleRevision { get; }

    public UnitSkillCatalogCounts Counts { get; }

    public IReadOnlyList<UnitSkillLevelCost> Costs { get; }

    public IReadOnlyList<UnitSkillLevelUpCatalogUnit> Units { get; }

    public static UnitSkillLevelUpCatalog EmbeddedDefault => EmbeddedDefaultLazy.Value;

    public static UnitSkillLevelUpCatalog LoadFromContentRoot(
        string contentRootPath,
        AlphaPlayableUnitCatalog playableCatalog) =>
        Load(Path.Combine(contentRootPath, "Content", FileName), playableCatalog);

    public static UnitSkillLevelUpCatalog Load(
        string path,
        AlphaPlayableUnitCatalog playableCatalog)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(playableCatalog);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            File.ReadAllText(path),
            JsonOptions) ?? throw new InvalidOperationException("Unit skill catalog is empty.");
        Validate(document, playableCatalog);
        return new UnitSkillLevelUpCatalog(document);
    }

    private static UnitSkillLevelUpCatalog LoadEmbeddedDefault()
    {
        using var stream = typeof(UnitSkillLevelUpCatalog).Assembly.GetManifestResourceStream(
            "LostFlag.UnitSkillProgressionV2") ?? throw new InvalidOperationException(
            "The embedded Unit skill catalog resource is missing.");
        using var reader = new StreamReader(stream);
        var document = JsonSerializer.Deserialize<CatalogDocument>(reader.ReadToEnd(), JsonOptions) ??
            throw new InvalidOperationException("The embedded Unit skill catalog is empty.");
        ValidateStructural(document);
        return new UnitSkillLevelUpCatalog(document);
    }

    public bool TryGetUnit(int unitId, out UnitSkillLevelUpCatalogUnit? unit) =>
        unitsById.TryGetValue(unitId, out unit);

    public bool TryGetSkill(
        int unitId,
        int learningType,
        int skillSlot,
        out UnitSkillDefinition? skill) =>
        skillsBySlot.TryGetValue((unitId, learningType, skillSlot), out skill);

    public bool TryGetRankPassive(
        int unitId,
        int unitRank,
        out UnitSkillDefinition? skill)
    {
        skill = null;
        if (unitRank < RankPassiveUnlockRank ||
            !TryGetUnit(unitId, out var unit) || unit is null ||
            !unit.RankCaps.Any(cap => cap.Rank == unitRank) ||
            !TryGetSkill(unitId, LearningType, RankPassiveSlot, out skill) || skill is null)
        {
            skill = null;
            return false;
        }

        return true;
    }

    public bool TryGetMaximumLevel(
        int unitId,
        int learningType,
        int skillSlot,
        int unitRank,
        int promotionLevel,
        out int maximumLevel)
    {
        maximumLevel = 0;
        if (!TryGetUnit(unitId, out var unit) || unit is null ||
            !TryGetSkill(unitId, learningType, skillSlot, out var skill) || skill is null)
        {
            return false;
        }

        if (skill.SkillSlot == RankPassiveSlot && unitRank < RankPassiveUnlockRank)
        {
            return false;
        }

        var rankCap = unit.RankCaps.SingleOrDefault(cap => cap.Rank == unitRank);
        var promotionCap = unit.PromotionCaps.SingleOrDefault(
            cap => cap.PromotionLevel == promotionLevel);
        if (rankCap is null || promotionCap is null)
        {
            return false;
        }

        maximumLevel = skill.Role == UnitSkillRole.Active
            ? rankCap.ActiveMaxLevel + promotionCap.ActiveAdditionalMaxLevel
            : rankCap.PassiveMaxLevel + promotionCap.PassiveAdditionalMaxLevel;
        return maximumLevel is >= 1 and <= ExpectedSkillLevelRows &&
               maximumLevel <= skill.AbsoluteMaxLevel;
    }

    public bool TryResolve(
        int unitId,
        int learningType,
        int skillSlot,
        int beforeLevel,
        int afterLevel,
        int unitRank,
        int promotionLevel,
        out UnitSkillLevelUpRule? rule)
    {
        rule = null;
        if (!TryGetSkill(unitId, learningType, skillSlot, out var skill) || skill is null ||
            !TryGetMaximumLevel(
                unitId,
                learningType,
                skillSlot,
                unitRank,
                promotionLevel,
                out var maximumLevel) ||
            beforeLevel < 1 || afterLevel <= beforeLevel || afterLevel > maximumLevel ||
            !costsByBeforeLevel.TryGetValue(beforeLevel, out var currentLevel) ||
            !costsByBeforeLevel.TryGetValue(afterLevel, out var targetLevel))
        {
            return false;
        }

        rule = new UnitSkillLevelUpRule(
            targetLevel.SourceId,
            unitId,
            learningType,
            skillSlot,
            skill.SkillId,
            skill.Role,
            beforeLevel,
            afterLevel,
            targetLevel.CumulativeSkillPoints - currentLevel.CumulativeSkillPoints,
            unitRank,
            promotionLevel,
            maximumLevel,
            skill.RequiresExistingSkill);
        return true;
    }

    public static IReadOnlyDictionary<int, int> GetSkillPointSchedule() =>
        EmbeddedDefault.Costs.ToDictionary(row => row.Level, row => row.CumulativeSkillPoints);

    private static void Validate(
        CatalogDocument document,
        AlphaPlayableUnitCatalog playableCatalog)
    {
        ValidateStructural(document);
        var playableUnits = playableCatalog.Units
            .Where(unit =>
                unit.SourceIsNotPlayable == 0 &&
                unit.ResourceClosure.CorePlayableResourcesPresent)
            .OrderBy(unit => unit.UnitId)
            .ToArray();
        var playableIds = playableUnits.Select(unit => unit.UnitId).ToArray();
        var catalogUnits = document.Units!;
        var catalogIds = catalogUnits.Select(unit => unit.UnitId).Order().ToArray();
        if (!catalogIds.SequenceEqual(playableIds))
        {
            throw new InvalidOperationException(
                "Unit skill catalog does not exactly cover the playable-unit catalog.");
        }

        foreach (var playableUnit in playableUnits)
        {
            var unit = catalogUnits.Single(candidate => candidate.UnitId == playableUnit.UnitId);
            if (playableUnit.SkillIds is null || playableUnit.SkillIds.Count != 3 ||
                unit.Skills.Single(skill => skill.SkillSlot == ActiveSlot).SkillId !=
                    playableUnit.SkillIds[0] ||
                unit.Skills.Single(skill => skill.SkillSlot == BasePassiveSlot).SkillId !=
                    playableUnit.SkillIds[1] ||
                unit.Skills.Single(skill => skill.SkillSlot == RankPassiveSlot).SkillId !=
                    playableUnit.SkillIds[2])
            {
                throw new InvalidOperationException(
                    $"Unit {playableUnit.UnitId} skill identities do not match the playable catalog.");
            }
        }
    }

    private static void ValidateStructural(CatalogDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            !string.Equals(document.LocalRuleRevision, RankPassiveRuleRevision, StringComparison.Ordinal) ||
            document.SourceRevision is null ||
            !IsValidSourceRevision(document.SourceRevision) ||
            document.Counts is null ||
            document.Counts != new UnitSkillCatalogCounts(
                ExpectedPlayableUnits,
                ExpectedPublishedSkills,
                ExpectedUnresolvedRankSkills,
                ExpectedRankRows,
                ExpectedPromotionRows,
                ExpectedSkillLevelRows,
                ExpectedTransitions) ||
            document.SkillLevelGroups is not { Count: 1 } ||
            document.SkillLevelGroups[0].SkillLevelGroupId != 1 ||
            document.SkillLevelGroups[0].Levels is not { Count: ExpectedSkillLevelRows } ||
            document.Units is not { Count: ExpectedPlayableUnits })
        {
            throw new InvalidOperationException("Unit skill catalog metadata is invalid.");
        }

        var levels = document.SkillLevelGroups[0].Levels.OrderBy(level => level.Level).ToArray();
        if (!levels.Select(row => row.Level).SequenceEqual(Enumerable.Range(1, ExpectedSkillLevelRows)) ||
            levels.Any(row => row.SourceId <= 0 || row.CumulativeSkillPoints <= 0) ||
            levels.Zip(levels.Skip(1)).Any(pair => pair.First.CumulativeSkillPoints >= pair.Second.CumulativeSkillPoints))
        {
            throw new InvalidOperationException("Unit skill cost schedule is invalid.");
        }

        var catalogIds = document.Units.Select(unit => unit.UnitId).Order().ToArray();
        if (catalogIds.Distinct().Count() != catalogIds.Length)
        {
            throw new InvalidOperationException(
                "Unit skill catalog has duplicate unit IDs.");
        }

        var publishedSkillIds = new HashSet<int>();
        var transitionCount = 0;
        foreach (var unit in document.Units)
        {
            ValidateUnit(unit, publishedSkillIds, ref transitionCount);
        }

        if (publishedSkillIds.Count != ExpectedPublishedSkills ||
            transitionCount != ExpectedTransitions)
        {
            throw new InvalidOperationException("Unit skill catalog counts are invalid.");
        }
    }

    private static void ValidateUnit(
        UnitSkillLevelUpCatalogUnit unit,
        ISet<int> publishedSkillIds,
        ref int transitionCount)
    {
        if (unit.UnitId <= 0 || unit.BasicRank is < 1 or > 3 ||
            unit.MaximumPromotionLevel is not (10 or 15) ||
            unit.RankCaps is not { Count: 5 } ||
            unit.PromotionCaps is null ||
            unit.PromotionCaps.Count != unit.MaximumPromotionLevel + 1 ||
            unit.UnresolvedRankSkillId != 0 ||
            unit.Skills is not { Count: 3 } ||
            unit.RankCaps.Select(cap => cap.Rank).Distinct().Count() != unit.RankCaps.Count ||
            unit.Skills.Select(skill => skill.SkillSlot).Distinct().Count() != unit.Skills.Count)
        {
            throw new InvalidOperationException(
                $"Unit {unit.UnitId} has invalid skill catalog metadata.");
        }

        var rankCaps = unit.RankCaps.OrderBy(cap => cap.Rank).ToArray();
        if (!rankCaps.Select(cap => cap.Rank).SequenceEqual(Enumerable.Range(1, 5)))
        {
            throw new InvalidOperationException(
                $"Unit {unit.UnitId} has invalid Rank skill caps.");
        }

        foreach (var rankCap in rankCaps)
        {
            if (rankCap.ActiveMaxLevel is <= 0 or > ExpectedSkillLevelRows ||
                rankCap.PassiveMaxLevel is <= 0 or > ExpectedSkillLevelRows ||
                (rankCap.Rank > 1 && (rankCap.ActiveMaxLevel < rankCaps[rankCap.Rank - 2].ActiveMaxLevel ||
                                      rankCap.PassiveMaxLevel < rankCaps[rankCap.Rank - 2].PassiveMaxLevel)))
            {
                throw new InvalidOperationException(
                    $"Unit {unit.UnitId} has invalid Rank skill caps.");
            }
        }

        var promotionCaps = unit.PromotionCaps.OrderBy(cap => cap.PromotionLevel).ToArray();
        if (!promotionCaps.Select(cap => cap.PromotionLevel)
                .SequenceEqual(Enumerable.Range(0, unit.MaximumPromotionLevel + 1)) ||
            promotionCaps.Any(cap => cap.ActiveAdditionalMaxLevel != 0) ||
            promotionCaps.Any(cap => cap.PassiveAdditionalMaxLevel !=
                (unit.MaximumPromotionLevel == 15 ? Math.Max(0, cap.PromotionLevel - 10) : 0)))
        {
            throw new InvalidOperationException(
                $"Unit {unit.UnitId} has invalid Promotion skill caps.");
        }

        var expectedSkills = new[]
        {
            (Slot: ActiveSlot, Role: UnitSkillRole.Active, Type: 1, Maximum: 10, Existing: false),
            (Slot: BasePassiveSlot, Role: UnitSkillRole.BasePassive, Type: 2,
                Maximum: unit.MaximumPromotionLevel, Existing: false),
            (Slot: RankPassiveSlot, Role: UnitSkillRole.RankPassive, Type: 2,
                Maximum: unit.MaximumPromotionLevel, Existing: true)
        };
        foreach (var expected in expectedSkills)
        {
            var skill = unit.Skills.SingleOrDefault(candidate => candidate.SkillSlot == expected.Slot);
            if (skill is null || skill.UnitId != unit.UnitId ||
                skill.LearningType != LearningType || skill.SkillId <= 0 ||
                !string.Equals(skill.Role, expected.Role, StringComparison.Ordinal) ||
                skill.MasterType != expected.Type || skill.SkillLevelGroupId != 1 ||
                skill.AbsoluteMaxLevel != expected.Maximum ||
                skill.RequiresExistingSkill != expected.Existing ||
                !publishedSkillIds.Add(skill.SkillId))
            {
                throw new InvalidOperationException(
                    $"Unit {unit.UnitId} skill slot {expected.Slot} is invalid.");
            }

            transitionCount += skill.AbsoluteMaxLevel - 1;
        }
    }

    private static bool IsValidSourceRevision(UnitSkillCatalogSourceRevision source) =>
        source.ResourceSnapshotArchiveSha256 is { Length: 64 } &&
        IsValidPackage(source.SkillLevels, "Master/skill_levels_12100.pack") &&
        IsValidPackage(source.Skills, "Master/skills_57701.pack") &&
        IsValidPackage(source.Units, "Master/units_57201.pack") &&
        IsValidPackage(source.UnitRanks, "Master/unit_ranks_57201.pack") &&
        IsValidPackage(source.UnitPromotions, "Master/unit_promotions_57201.pack");

    private static bool IsValidPackage(UnitSkillSourcePackage? package, string expectedPath) =>
        package is not null &&
        string.Equals(package.RemotePath, expectedPath, StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(package.PackageVersion) &&
        package.PackageSha512 is { Length: 128 } &&
        package.PackageSha512.All(character => Uri.IsHexDigit(character));

    private sealed record CatalogDocument(
        string? SchemaVersion,
        string? RevisionId,
        string? CatalogState,
        string? LocalRuleRevision,
        UnitSkillCatalogSourceRevision? SourceRevision,
        UnitSkillCatalogCounts? Counts,
        IReadOnlyList<UnitSkillLevelGroup>? SkillLevelGroups,
        IReadOnlyList<UnitSkillLevelUpCatalogUnit>? Units);
}

public static class UnitSkillRole
{
    public const string Active = "active";
    public const string BasePassive = "base_passive";
    public const string RankPassive = "rank_passive";
}

public sealed record UnitSkillCatalogSourceRevision(
    string ResourceSnapshotArchiveSha256,
    UnitSkillSourcePackage SkillLevels,
    UnitSkillSourcePackage Skills,
    UnitSkillSourcePackage Units,
    UnitSkillSourcePackage UnitRanks,
    UnitSkillSourcePackage UnitPromotions);

public sealed record UnitSkillSourcePackage(
    string RemotePath,
    string PackageVersion,
    string PackageSha512);

public sealed record UnitSkillCatalogCounts(
    int PlayableUnits,
    int PublishedSkills,
    int UnresolvedRankSkills,
    int RankRows,
    int PromotionRows,
    int SkillLevelRows,
    int Transitions);

public sealed record UnitSkillLevelGroup(
    int SkillLevelGroupId,
    IReadOnlyList<UnitSkillLevelCost> Levels);

public sealed record UnitSkillLevelCost(
    int SourceId,
    int Level,
    int CumulativeSkillPoints);

public sealed record UnitSkillLevelUpCatalogUnit(
    int UnitId,
    int BasicRank,
    int MaximumPromotionLevel,
    int UnresolvedRankSkillId,
    IReadOnlyList<UnitSkillRankCap> RankCaps,
    IReadOnlyList<UnitSkillPromotionCap> PromotionCaps,
    IReadOnlyList<UnitSkillDefinition> Skills);

public sealed record UnitSkillRankCap(
    int Rank,
    int ActiveMaxLevel,
    int PassiveMaxLevel);

public sealed record UnitSkillPromotionCap(
    int PromotionLevel,
    int ActiveAdditionalMaxLevel,
    int PassiveAdditionalMaxLevel);

public sealed record UnitSkillDefinition(
    int UnitId,
    int LearningType,
    int SkillSlot,
    int SkillId,
    string Role,
    int MasterType,
    int SkillLevelGroupId,
    int AbsoluteMaxLevel,
    bool RequiresExistingSkill);

public sealed record UnitSkillLevelUpRule(
    int SourceId,
    int UnitId,
    int LearningType,
    int SkillSlot,
    int SkillId,
    string Role,
    int BeforeLevel,
    int AfterLevel,
    int SkillPointCost,
    int UnitRank,
    int PromotionLevel,
    int MaximumLevel,
    bool RequiresExistingSkill);
