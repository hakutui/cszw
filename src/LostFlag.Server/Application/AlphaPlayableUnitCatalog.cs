using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable Alpha-only playable-unit evidence catalog. Loading this catalog
/// never grants a unit or enables any acquisition flow.
/// </summary>
public sealed class AlphaPlayableUnitCatalog
{
    public const string FileName = "alpha-playable-unit-catalog.json";
    public const string SchemaVersion = "lostflag-alpha-playable-unit-catalog/v1";

    private const string CatalogState = "immutable_static_content_only";
    private const string UnitsRevision = "units_57202";
    private const string VariationsRevision = "character_variations_57204";
    private const string PersonsRevision = "character_persons_57210";
    private const string TranslationsRevision = "lf-p9e-zh-Hans-v1";
    private const string ResourceSnapshotArchiveSha256 =
        "af1ff006a07d32acf536c8c3d6a9543bdf453aba392588a06703771ae98c6431";

    public const int ExpectedPlayableUnitCount = 245;
    public const int ExpectedCharacterVariationCount = 245;
    public const int ExpectedCharacterPersonCount = 144;
    public const int ExpectedLocalAlphaEligibilityCount = 17;
    public const int HistoricalGachaPrizeAnyType = 2102;

    private static readonly Lazy<HashSet<int>> Eligibility = new(() =>
        CatalogInput.Read<HashSet<int>>("unit-eligibility"));
    private static IReadOnlySet<int> ExpectedLocalAlphaEligibilityUnitIds => Eligibility.Value;

    private readonly IReadOnlyDictionary<int, AlphaPlayableUnit> unitsById;

    private readonly IReadOnlyDictionary<int, int> developmentOpenings;

    private AlphaPlayableUnitCatalog(CatalogDocument document, IReadOnlyDictionary<int, int>? developmentOpenings = null)
    {
        this.developmentOpenings = developmentOpenings ?? new Dictionary<int, int>();
        var sourceRevision = document.SourceRevision ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing its source revision.");
        var counts = document.Counts ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing its counts.");
        var persons = document.Persons ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing persons.");
        var units = document.Units ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing units.");

        SourceRevision = sourceRevision;
        Counts = counts;
        Persons = ReadOnly(persons);
        Units = ReadOnly(units);
        unitsById = new ReadOnlyDictionary<int, AlphaPlayableUnit>(
            Units.ToDictionary(unit => unit.UnitId));
    }

    public AlphaPlayableUnitCatalogSourceRevision SourceRevision { get; }

    public AlphaPlayableUnitCatalogCounts Counts { get; }

    public IReadOnlyList<AlphaPlayableUnitPerson> Persons { get; }

    public IReadOnlyList<AlphaPlayableUnit> Units { get; }

    public static AlphaPlayableUnitCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName));
    }

    public static AlphaPlayableUnitCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var json = utf8.GetString(File.ReadAllBytes(path));
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            json,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            }) ?? throw new InvalidOperationException("The Alpha playable-unit catalog is empty.");

        Validate(document);
        return new AlphaPlayableUnitCatalog(document);
    }

    public bool TryGetUnit(int unitId, out AlphaPlayableUnit? unit) =>
        unitsById.TryGetValue(unitId, out unit);

    internal bool TryGetBattleOpeningPerformanceId(int unitId, out int performanceId) =>
        developmentOpenings.TryGetValue(unitId, out performanceId) ||
        Storage.RecoveredBattlePrologueCatalog.TryGetDeterministicPerformanceId(unitId, out performanceId);

    private static void Validate(CatalogDocument document)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog has an unsupported schema or state.");
        }

        var revision = document.SourceRevision ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing its source revision.");
        if (!string.Equals(revision.Units, UnitsRevision, StringComparison.Ordinal) ||
            !string.Equals(revision.CharacterVariations, VariationsRevision, StringComparison.Ordinal) ||
            !string.Equals(revision.CharacterPersons, PersonsRevision, StringComparison.Ordinal) ||
            !string.Equals(revision.Translations, TranslationsRevision, StringComparison.Ordinal) ||
            !string.Equals(
                revision.ResourceSnapshotArchiveSha256,
                ResourceSnapshotArchiveSha256,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog source revision is not approved.");
        }

        var counts = document.Counts ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing its counts.");
        if (counts.PlayableUnits != ExpectedPlayableUnitCount ||
            counts.CharacterVariations != ExpectedCharacterVariationCount ||
            counts.CharacterPersons != ExpectedCharacterPersonCount ||
            counts.LocalAlphaEligibility != ExpectedLocalAlphaEligibilityCount ||
            counts.MissingRequiredResources is < 0 or > ExpectedPlayableUnitCount)
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog counts are not approved.");
        }

        var persons = document.Persons ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing persons.");
        var units = document.Units ??
            throw new InvalidOperationException("The Alpha playable-unit catalog is missing units.");
        if (persons.Count != ExpectedCharacterPersonCount || units.Count != ExpectedPlayableUnitCount)
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog has incomplete static data.");
        }

        var personIds = new HashSet<int>();
        foreach (var person in persons)
        {
            if (person is null || person.CharacterPersonId <= 0 ||
                string.IsNullOrWhiteSpace(person.SourceName) ||
                !personIds.Add(person.CharacterPersonId))
            {
                throw new InvalidOperationException("The Alpha playable-unit catalog has invalid person joins.");
            }
        }

        var unitIds = new HashSet<int>();
        var variationIds = new HashSet<int>();
        var referencedPersonIds = new HashSet<int>();
        var localEligibilityUnitIds = new HashSet<int>();
        foreach (var unit in units)
        {
            ValidateUnit(unit, personIds, unitIds, variationIds, referencedPersonIds, localEligibilityUnitIds);
        }

        var unitsMissingOptionalResources = units.Count(unit =>
            unit is not null && !unit.ResourceClosure.AllRequiredResourcesPresent);

        if (unitIds.Count != ExpectedPlayableUnitCount ||
            variationIds.Count != ExpectedCharacterVariationCount ||
            referencedPersonIds.Count != ExpectedCharacterPersonCount ||
            !referencedPersonIds.SetEquals(personIds) ||
            counts.MissingRequiredResources != unitsMissingOptionalResources ||
            localEligibilityUnitIds.Count != ExpectedLocalAlphaEligibilityCount ||
            !localEligibilityUnitIds.SetEquals(ExpectedLocalAlphaEligibilityUnitIds))
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog has invalid counts or joins.");
        }
    }

    private static void ValidateUnit(
        AlphaPlayableUnit? unit,
        IReadOnlySet<int> personIds,
        ISet<int> unitIds,
        ISet<int> variationIds,
        ISet<int> referencedPersonIds,
        ISet<int> localEligibilityUnitIds)
    {
        if (unit is null || unit.UnitId <= 0 || unit.CharacterVariationId <= 0 ||
            unit.CharacterPersonId <= 0 || unit.SourceIsNotPlayable != 0 ||
            string.IsNullOrWhiteSpace(unit.ApprovedChineseName) ||
            string.IsNullOrWhiteSpace(unit.ApprovedVoiceActor) ||
            !unitIds.Add(unit.UnitId) || !variationIds.Add(unit.CharacterVariationId) ||
            !personIds.Contains(unit.CharacterPersonId))
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog has invalid unit identity data.");
        }

        referencedPersonIds.Add(unit.CharacterPersonId);

        if (unit.UnitJob < 0 || unit.UnitAttributes is null || unit.UnitAttributes.Count != 4 ||
            unit.UnitAttributes.Any(attribute => attribute < 0) ||
            unit.SegmentItemId <= 0 || unit.LevelTableId <= 0 ||
            unit.ModelIds is null || unit.ModelIds.Count == 0 || unit.ModelIds.Any(id => id <= 0) ||
            unit.UnitTextureIds is null || unit.UnitTextureIds.Count == 0 ||
            unit.UnitTextureIds.Any(id => id < 0) || unit.CharacterTextureId <= 0 ||
            unit.BasicRank <= 0 || unit.BasicStats is null || unit.BasicStats.MaxHp < 0 ||
            unit.BasicStats.Attack < 0 || unit.BasicStats.Defense < 0 || unit.GrowthLevel <= 0 ||
            unit.GrowthStats is null || unit.GrowthStats.MaxHp <= 0 ||
            unit.GrowthStats.Attack <= 0 || unit.GrowthStats.Defense < 0 ||
            unit.SkillIds is null || unit.SkillIds.Count != 3 || unit.SkillIds[0] <= 0 ||
            unit.SkillIds[1] <= 0 || unit.SkillIds[2] < 0 || unit.CooldownMillis < 0 ||
            unit.AttackRange is null || unit.AttackRange.RangeType <= 0 ||
            unit.AttackRange.PositionalType < 0 || unit.AttackRange.BasePointAreaId < 0 ||
            unit.AttackRange.TargetAreaId < 0 || unit.WeaponGroupId < 0 ||
            unit.ProloguePerformanceGroupId <= 0)
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog has invalid required unit fields.");
        }

        if (unit.HistoricalGachaPrizeEvidence)
        {
            if (!string.Equals(
                    unit.Eligibility,
                    "historical_gacha_prize_evidence",
                    StringComparison.Ordinal) ||
                !unit.HistoricalGachaPrizeId.HasValue ||
                unit.HistoricalGachaPrizeId.Value <= 0)
            {
                throw new InvalidOperationException(
                    "The Alpha playable-unit catalog has invalid historical gacha prize evidence.");
            }
        }
        else
        {
            if (!string.Equals(
                    unit.Eligibility,
                    "local_alpha_eligibility_not_official",
                    StringComparison.Ordinal) ||
                unit.HistoricalGachaPrizeId is not null)
            {
                throw new InvalidOperationException(
                    "The Alpha playable-unit catalog has invalid local gacha prize evidence.");
            }

            localEligibilityUnitIds.Add(unit.UnitId);
        }

        var paths = unit.ResourcePaths;
        var closure = unit.ResourceClosure;
        if (paths is null || closure is null ||
            paths.UnitModelMaterial is null ||
            paths.UnitModelMaterial.Count != unit.ModelIds.Distinct().Count() ||
            paths.UnitModelMaterial.Any(path =>
                string.IsNullOrWhiteSpace(path) ||
                !path.StartsWith("Android/UnitParts/CharacterMaterial/", StringComparison.Ordinal)) ||
            string.IsNullOrWhiteSpace(paths.CharacterTexture) ||
            !paths.CharacterTexture.StartsWith(
                $"Android/CharacterTex/{unit.CharacterTextureId:D7}/",
                StringComparison.Ordinal) ||
            paths.SoundVoice is null ||
            paths.SoundVoice.Any(path =>
                string.IsNullOrWhiteSpace(path) ||
                !path.StartsWith("Android/Sound/Voice/", StringComparison.Ordinal)) ||
            !closure.CorePlayableResourcesPresent ||
            (closure.SoundVoicePresent && paths.SoundVoice.Count == 0) ||
            closure.AllRequiredResourcesPresent !=
                (closure.CorePlayableResourcesPresent && closure.SoundVoicePresent))
        {
            throw new InvalidOperationException("The Alpha playable-unit catalog resource closure is incomplete.");
        }
    }

    private static IReadOnlyList<T> ReadOnly<T>(IReadOnlyList<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string CatalogState,
        AlphaPlayableUnitCatalogSourceRevision? SourceRevision,
        AlphaPlayableUnitCatalogCounts? Counts,
        IReadOnlyList<AlphaPlayableUnitPerson>? Persons,
        IReadOnlyList<AlphaPlayableUnit>? Units);
}

public sealed record AlphaPlayableUnitCatalogSourceRevision(
    string Units,
    string CharacterVariations,
    string CharacterPersons,
    string Translations,
    string ResourceSnapshotArchiveSha256);

public sealed record AlphaPlayableUnitCatalogCounts(
    int PlayableUnits,
    int CharacterVariations,
    int CharacterPersons,
    int LocalAlphaEligibility,
    int MissingRequiredResources);

public sealed record AlphaPlayableUnitPerson(int CharacterPersonId, string SourceName);

public sealed record AlphaPlayableUnit(
    int UnitId,
    int CharacterVariationId,
    int CharacterPersonId,
    string ApprovedChineseName,
    string ApprovedVoiceActor,
    int SourceIsNotPlayable,
    int UnitJob,
    IReadOnlyList<int> UnitAttributes,
    int SegmentItemId,
    int LevelTableId,
    IReadOnlyList<int> ModelIds,
    IReadOnlyList<int> UnitTextureIds,
    int CharacterTextureId,
    int BasicRank,
    AlphaPlayableUnitStats BasicStats,
    int GrowthLevel,
    AlphaPlayableUnitStats GrowthStats,
    IReadOnlyList<int> SkillIds,
    int CooldownMillis,
    AlphaPlayableUnitAttackRange AttackRange,
    int WeaponGroupId,
    int ProloguePerformanceGroupId,
    bool HistoricalGachaPrizeEvidence,
    long? HistoricalGachaPrizeId,
    string Eligibility,
    AlphaPlayableUnitResourcePaths ResourcePaths,
    AlphaPlayableUnitResourceClosure ResourceClosure)
{
    // Populated only by the validated isolated-development definition.
    public bool DevelopmentIsLiberator { get; init; }
    public int DevelopmentAdditionalEquipmentSlots { get; init; }
    public int HistoricalGachaPrizeAnyId => CharacterVariationId;
}

public sealed record AlphaPlayableUnitStats(int MaxHp, int Attack, int Defense);

public sealed record AlphaPlayableUnitAttackRange(
    int RangeType,
    int PositionalType,
    int BasePointAreaId,
    int TargetAreaId);

public sealed record AlphaPlayableUnitResourcePaths(
    IReadOnlyList<string> UnitModelMaterial,
    string CharacterTexture,
    IReadOnlyList<string> SoundVoice);

public sealed record AlphaPlayableUnitResourceClosure(
    bool UnitModelMaterialPresent,
    bool CharacterTexturePresent,
    bool SoundVoicePresent,
    bool AllRequiredResourcesPresent)
{
    public bool CorePlayableResourcesPresent =>
        UnitModelMaterialPresent && CharacterTexturePresent;
}
