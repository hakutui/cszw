using System.Collections.ObjectModel;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LostFlag.Server.Application;

public sealed class EquipmentProgressionCatalog
{
    public const string FileName = "equipment-progression-57701.json";
    public const string SchemaVersion = "lostflag-equipment-progression-catalog/v1";
    public const string RevisionId = "equipment-progression-57701/v1";
    public const string CatalogState = "immutable_master_static_data_only";
    public const int ExpectedNormalEquipments = 472;
    public const int ExpectedLevels = 250;
    public const int ExpectedRarityLimits = 5;
    public const int ExpectedExtendSteps = 16;
    public const string ExpectedLevelScheduleSha256 =
        "db869767c4acab269fcb5aab67242238fe4a37c184fc333e385ef2fcce51fedd";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly IReadOnlyDictionary<int, EquipmentProgressionEquipment> equipmentsById;
    private readonly IReadOnlyDictionary<int, EquipmentProgressionLevel> levelsByLevel;
    private readonly IReadOnlyDictionary<(int Rarity, int ExtendedCount),
        EquipmentProgressionExtendStep> extendStepsByState;

    private EquipmentProgressionCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        Levels = document.EquipmentLevels!.OrderBy(item => item.Level).ToArray();
        RarityLimits = document.RarityExtendLimits!.OrderBy(item => item.Rarity).ToArray();
        ExtendSteps = document.ExtendSteps!
            .OrderBy(item => item.Rarity)
            .ThenBy(item => item.ExtendedCount)
            .ToArray();
        Equipments = document.NormalEquipments!.OrderBy(item => item.EquipmentId).ToArray();
        equipmentsById = new ReadOnlyDictionary<int, EquipmentProgressionEquipment>(
            Equipments.ToDictionary(item => item.EquipmentId));
        levelsByLevel = new ReadOnlyDictionary<int, EquipmentProgressionLevel>(
            Levels.ToDictionary(item => item.Level));
        extendStepsByState = new ReadOnlyDictionary<(int, int), EquipmentProgressionExtendStep>(
            ExtendSteps.ToDictionary(item => (item.Rarity, item.ExtendedCount)));
    }

    public EquipmentProgressionSourceRevision SourceRevision { get; }

    public EquipmentProgressionCounts Counts { get; }

    public IReadOnlyList<EquipmentProgressionLevel> Levels { get; }

    public IReadOnlyList<EquipmentProgressionRarityLimit> RarityLimits { get; }

    public IReadOnlyList<EquipmentProgressionExtendStep> ExtendSteps { get; }

    public IReadOnlyList<EquipmentProgressionEquipment> Equipments { get; }

    public EquipmentProgressionExtendStep? FindExtendStep(int equipmentId, int extendedCount) =>
        equipmentsById.TryGetValue(equipmentId, out var equipment) &&
        extendStepsByState.TryGetValue((equipment.Rarity, extendedCount), out var step)
            ? step
            : null;

    public static EquipmentProgressionCatalog LoadFromContentRoot(string contentRootPath) =>
        Load(Path.Combine(contentRootPath, "Content", FileName));

    public static EquipmentProgressionCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            File.ReadAllText(path),
            JsonOptions) ?? throw new InvalidOperationException(
                "Equipment progression catalog is empty.");
        Validate(document);
        return new EquipmentProgressionCatalog(document);
    }

    public EquipmentEnhancementRuleResolution Resolve(
        int equipmentId,
        int rarity,
        int beforeLevel,
        int beforeExp,
        int extendedCount,
        long offeredExp)
    {
        if (offeredExp <= 0 ||
            !equipmentsById.TryGetValue(equipmentId, out var equipment) ||
            equipment.Rarity != rarity ||
            !extendStepsByState.TryGetValue((rarity, extendedCount), out var extendStep))
        {
            return EquipmentEnhancementRuleResolution.UnsupportedEquipment;
        }

        if (beforeExp < 0 || beforeLevel < 1 || beforeLevel > extendStep.LevelLimit ||
            !levelsByLevel.TryGetValue(extendStep.LevelLimit, out var capLevel) ||
            beforeExp > capLevel.CumulativeExp ||
            ResolveLevel(beforeExp, extendStep.LevelLimit) != beforeLevel)
        {
            return EquipmentEnhancementRuleResolution.UnsupportedTargetState;
        }

        if (beforeLevel == extendStep.LevelLimit)
        {
            return EquipmentEnhancementRuleResolution.TargetAtLevelCap;
        }

        var uncappedExp = checked((long)beforeExp + offeredExp);
        var afterExp = (int)Math.Min(uncappedExp, capLevel.CumulativeExp);
        var afterLevel = ResolveLevel(afterExp, extendStep.LevelLimit);
        var appliedExp = afterExp - beforeExp;
        if (afterLevel < beforeLevel || appliedExp <= 0)
        {
            return EquipmentEnhancementRuleResolution.UnsupportedTargetState;
        }

        return new EquipmentEnhancementRuleResolution(
            EquipmentEnhancementRuleResolutionStatus.Resolved,
            new EquipmentEnhancementRule(
                RevisionId,
                equipmentId,
                rarity,
                extendedCount,
                extendStep.LevelLimit,
                capLevel.CumulativeExp,
                beforeLevel,
                beforeExp,
                afterLevel,
                afterExp,
                offeredExp,
                appliedExp,
                offeredExp - appliedExp));
    }

    public EquipmentExtensionRuleResolution ResolveExtension(
        int equipmentId,
        int rarity,
        int beforeLevel,
        int beforeExp,
        int beforeExtendedCount,
        int requestedExtendedCount,
        int normalMaterialCount,
        int growthMaterialCount)
    {
        if (normalMaterialCount < 0 || growthMaterialCount < 0 ||
            !equipmentsById.TryGetValue(equipmentId, out var equipment) ||
            equipment.Rarity != rarity ||
            !extendStepsByState.TryGetValue(
                (rarity, beforeExtendedCount),
                out var beforeStep))
        {
            return EquipmentExtensionRuleResolution.UnsupportedEquipment;
        }

        if (beforeExp < 0 || beforeLevel < 1 || beforeLevel > beforeStep.LevelLimit ||
            !levelsByLevel.TryGetValue(beforeStep.LevelLimit, out var beforeCapLevel) ||
            beforeExp > beforeCapLevel.CumulativeExp ||
            ResolveLevel(beforeExp, beforeStep.LevelLimit) != beforeLevel)
        {
            return EquipmentExtensionRuleResolution.UnsupportedTargetState;
        }

        var extendLimit = RarityLimits
            .SingleOrDefault(item => item.Rarity == rarity)
            ?.ExtendCountLimit;
        if (extendLimit is null)
        {
            return EquipmentExtensionRuleResolution.UnsupportedEquipment;
        }

        if (beforeExtendedCount >= extendLimit)
        {
            return EquipmentExtensionRuleResolution.TargetAtExtendCap;
        }

        if (requestedExtendedCount <= beforeExtendedCount ||
            requestedExtendedCount > extendLimit)
        {
            return EquipmentExtensionRuleResolution.InvalidTargetExtendedCount;
        }

        var steps = Enumerable.Range(
                beforeExtendedCount + 1,
                requestedExtendedCount - beforeExtendedCount)
            .Select(extendedCount =>
                extendStepsByState.TryGetValue((rarity, extendedCount), out var step)
                    ? step
                    : null)
            .ToArray();
        if (steps.Any(step => step is null))
        {
            return EquipmentExtensionRuleResolution.UnsupportedEquipment;
        }

        var requiredMaterialCount = steps.Sum(step => step!.MaterialNum);
        var requiredGrowthMaterialCount = steps
            .Where(step => step!.IsGrowthMaterialOnly == 1)
            .Sum(step => step!.MaterialNum);
        if (normalMaterialCount + growthMaterialCount != requiredMaterialCount)
        {
            return EquipmentExtensionRuleResolution.MaterialCountMismatch;
        }

        if (growthMaterialCount < requiredGrowthMaterialCount)
        {
            return EquipmentExtensionRuleResolution.GrowthMaterialRequired;
        }

        var afterStep = steps[^1]!;
        return new EquipmentExtensionRuleResolution(
            EquipmentExtensionRuleResolutionStatus.Resolved,
            new EquipmentExtensionRule(
                RevisionId,
                equipmentId,
                rarity,
                beforeExtendedCount,
                requestedExtendedCount,
                beforeStep.LevelLimit,
                afterStep.LevelLimit,
                requiredMaterialCount,
                requiredGrowthMaterialCount,
                normalMaterialCount,
                growthMaterialCount,
                GoldCost: 0,
                steps.Select(step => new EquipmentExtensionStepRequirement(
                        step!.ExtendedCount,
                        step.LevelLimit,
                        step.MaterialNum,
                        step.IsGrowthMaterialOnly == 1))
                    .ToArray()));
    }

    private int ResolveLevel(int cumulativeExp, int maximumLevel)
    {
        var low = 1;
        var high = maximumLevel;
        while (low < high)
        {
            var middle = low + (high - low + 1) / 2;
            if (levelsByLevel[middle].CumulativeExp <= cumulativeExp)
            {
                low = middle;
            }
            else
            {
                high = middle - 1;
            }
        }

        return low;
    }

    private static void Validate(CatalogDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.RevisionId, RevisionId, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal) ||
            document.SourceRevision != new EquipmentProgressionSourceRevision("46502", "57701") ||
            document.Counts != new EquipmentProgressionCounts(
                ExpectedNormalEquipments,
                ExpectedLevels,
                ExpectedRarityLimits,
                ExpectedExtendSteps) ||
            document.EquipmentLevels is not { Count: ExpectedLevels } ||
            document.RarityExtendLimits is not { Count: ExpectedRarityLimits } ||
            document.ExtendSteps is not { Count: ExpectedExtendSteps } ||
            document.NormalEquipments is not { Count: ExpectedNormalEquipments })
        {
            throw new InvalidOperationException(
                "Equipment progression catalog metadata is invalid.");
        }

        var levels = document.EquipmentLevels.OrderBy(item => item.Level).ToArray();
        var levelSchedule = string.Join(
            ',',
            levels.Select(item => item.CumulativeExp));
        var levelScheduleSha256 = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(levelSchedule)))
            .ToLowerInvariant();
        if (!levels.Select(item => item.Level).SequenceEqual(Enumerable.Range(1, ExpectedLevels)) ||
            !levels.Select(item => item.MasterSourceId)
                .SequenceEqual(Enumerable.Range(1, ExpectedLevels)) ||
            levels[0].CumulativeExp != 0 ||
            levels.Zip(levels.Skip(1)).Any(pair =>
                pair.First.CumulativeExp >= pair.Second.CumulativeExp) ||
            !string.Equals(
                levelScheduleSha256,
                ExpectedLevelScheduleSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "Equipment progression EXP schedule is invalid.");
        }

        var expectedRarityLimits = new[] { (1, 4), (2, 4), (3, 5), (4, 5), (5, 5) };
        var rarityLimits = document.RarityExtendLimits
            .OrderBy(item => item.Rarity)
            .Select(item => (item.Rarity, item.ExtendCountLimit))
            .ToArray();
        if (!rarityLimits.SequenceEqual(expectedRarityLimits))
        {
            throw new InvalidOperationException(
                "Equipment progression rarity limits are invalid.");
        }

        var expectedLevelLimits = new Dictionary<int, int[]>
        {
            [1] = [10, 15, 20, 25, 30],
            [2] = [15, 20, 25, 30, 40],
            [3] = [20, 25, 30, 40, 50, 250]
        };
        foreach (var expected in expectedLevelLimits)
        {
            var steps = document.ExtendSteps
                .Where(item => item.Rarity == expected.Key)
                .OrderBy(item => item.ExtendedCount)
                .ToArray();
            if (!steps.Select(item => item.ExtendedCount)
                    .SequenceEqual(Enumerable.Range(0, expected.Value.Length)) ||
                !steps.Select(item => item.LevelLimit).SequenceEqual(expected.Value) ||
                steps.Any(item => item.MasterSourceId <= 0 || item.MaterialNum < 0 ||
                    item.IsGrowthMaterialOnly is not (0 or 1)))
            {
                throw new InvalidOperationException(
                    $"Equipment rarity {expected.Key} progression is invalid.");
            }
        }

        var equipments = document.NormalEquipments.OrderBy(item => item.EquipmentId).ToArray();
        if (equipments.Any(item => item.EquipmentId <= 0 || item.SortNo <= 0 ||
                item.Rarity is < 1 or > 3) ||
            equipments.Select(item => item.EquipmentId).Distinct().Count() != equipments.Length ||
            equipments.Select(item => item.SortNo).Distinct().Count() != equipments.Length ||
            equipments.Count(item => item.Rarity == 1) != 9 ||
            equipments.Count(item => item.Rarity == 2) != 79 ||
            equipments.Count(item => item.Rarity == 3) != 384)
        {
            throw new InvalidOperationException(
                "Equipment progression coverage is invalid.");
        }
    }

    private sealed record CatalogDocument(
        string? SchemaVersion,
        string? RevisionId,
        string? CatalogState,
        EquipmentProgressionSourceRevision? SourceRevision,
        EquipmentProgressionCounts? Counts,
        IReadOnlyList<EquipmentProgressionLevel>? EquipmentLevels,
        IReadOnlyList<EquipmentProgressionRarityLimit>? RarityExtendLimits,
        IReadOnlyList<EquipmentProgressionExtendStep>? ExtendSteps,
        IReadOnlyList<EquipmentProgressionEquipment>? NormalEquipments);
}

public enum EquipmentEnhancementRuleResolutionStatus
{
    Resolved,
    UnsupportedEquipment,
    UnsupportedTargetState,
    TargetAtLevelCap
}

public sealed record EquipmentEnhancementRuleResolution(
    EquipmentEnhancementRuleResolutionStatus Status,
    EquipmentEnhancementRule? Rule)
{
    public static EquipmentEnhancementRuleResolution UnsupportedEquipment { get; } =
        new(EquipmentEnhancementRuleResolutionStatus.UnsupportedEquipment, null);

    public static EquipmentEnhancementRuleResolution UnsupportedTargetState { get; } =
        new(EquipmentEnhancementRuleResolutionStatus.UnsupportedTargetState, null);

    public static EquipmentEnhancementRuleResolution TargetAtLevelCap { get; } =
        new(EquipmentEnhancementRuleResolutionStatus.TargetAtLevelCap, null);
}

public sealed record EquipmentEnhancementRule(
    string Revision,
    int EquipmentId,
    int Rarity,
    int ExtendedCount,
    int LevelCap,
    int CapExp,
    int BeforeLevel,
    int BeforeExp,
    int AfterLevel,
    int AfterExp,
    long OfferedExp,
    int AppliedExp,
    long OverflowExp);

public enum EquipmentExtensionRuleResolutionStatus
{
    Resolved,
    UnsupportedEquipment,
    UnsupportedTargetState,
    TargetAtExtendCap,
    InvalidTargetExtendedCount,
    MaterialCountMismatch,
    GrowthMaterialRequired
}

public sealed record EquipmentExtensionRuleResolution(
    EquipmentExtensionRuleResolutionStatus Status,
    EquipmentExtensionRule? Rule)
{
    public static EquipmentExtensionRuleResolution UnsupportedEquipment { get; } =
        new(EquipmentExtensionRuleResolutionStatus.UnsupportedEquipment, null);

    public static EquipmentExtensionRuleResolution UnsupportedTargetState { get; } =
        new(EquipmentExtensionRuleResolutionStatus.UnsupportedTargetState, null);

    public static EquipmentExtensionRuleResolution TargetAtExtendCap { get; } =
        new(EquipmentExtensionRuleResolutionStatus.TargetAtExtendCap, null);

    public static EquipmentExtensionRuleResolution InvalidTargetExtendedCount { get; } =
        new(EquipmentExtensionRuleResolutionStatus.InvalidTargetExtendedCount, null);

    public static EquipmentExtensionRuleResolution MaterialCountMismatch { get; } =
        new(EquipmentExtensionRuleResolutionStatus.MaterialCountMismatch, null);

    public static EquipmentExtensionRuleResolution GrowthMaterialRequired { get; } =
        new(EquipmentExtensionRuleResolutionStatus.GrowthMaterialRequired, null);
}

public sealed record EquipmentExtensionRule(
    string CatalogRevision,
    int EquipmentId,
    int Rarity,
    int BeforeExtendedCount,
    int AfterExtendedCount,
    int BeforeLevelCap,
    int AfterLevelCap,
    int RequiredMaterialCount,
    int RequiredGrowthMaterialCount,
    int NormalMaterialCount,
    int GrowthMaterialCount,
    int GoldCost,
    IReadOnlyList<EquipmentExtensionStepRequirement> Steps);

public sealed record EquipmentExtensionStepRequirement(
    int ExtendedCount,
    int LevelCap,
    int MaterialCount,
    bool GrowthMaterialOnly);

public sealed record EquipmentProgressionSourceRevision(
    string EquipmentMasterVersion,
    string EquipmentCatalogMasterVersion);

public sealed record EquipmentProgressionCounts(
    int NormalEquipments,
    int EquipmentLevels,
    int RarityExtendLimits,
    int ExtendSteps);

public sealed record EquipmentProgressionLevel(
    int MasterSourceId,
    int Level,
    int CumulativeExp);

public sealed record EquipmentProgressionRarityLimit(
    int MasterSourceId,
    int Rarity,
    int ExtendCountLimit);

public sealed record EquipmentProgressionExtendStep(
    int MasterSourceId,
    int Rarity,
    int ExtendedCount,
    int LevelLimit,
    // Digit suffixes need explicit names: SnakeCaseLower produces skill_level1.
    [property: JsonPropertyName("skill_level_1")] int SkillLevel1,
    [property: JsonPropertyName("skill_level_2")] int SkillLevel2,
    int MaterialNum,
    int IsGrowthMaterialOnly);

public sealed record EquipmentProgressionEquipment(
    int EquipmentId,
    int Rarity,
    int SortNo);
