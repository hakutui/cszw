using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LostFlag.Server.Application;

/// <summary>
/// Immutable official Master snapshot for the ordinary gacha pool. This catalog
/// only exposes verified prize evidence and weights; it never selects or grants prizes.
/// </summary>
public sealed class NormalGachaPrizeCatalog
{
    public const string FileName = "normal-gacha-prize-catalog-57201.json";
    public const string SchemaVersion = "lostflag-normal-gacha-prize-catalog/v1";
    public const int ExpectedPrizeCount = 201;

    private const string CatalogState = "immutable_official_master_content";
    private const string MasterRevision = "57201";
    private const string SourceOrigin = "official_master_decoded_csv";
    private const int PoolId = 10001;
    private const string PeriodStart = "2018-08-01 00:00:00";
    private const string PeriodEnd = "2037-12-31 23:59:59";
    private const string EquipmentCatalogFileName = "equipment-catalog-57701.json";
    private const string EquipmentCatalogMasterVersion = "57701";

    private static readonly TierDefinition[] TierDefinitions =
    [
        new(NormalGachaPrizeTier.CharacterThreeStar, "character_3_star", 1002, 2102, 3, 45),
        new(NormalGachaPrizeTier.CharacterTwoStar, "character_2_star", 1003, 2102, 2, 6),
        new(NormalGachaPrizeTier.CharacterOneStar, "character_1_star", 1004, 2102, 1, 9),
        new(NormalGachaPrizeTier.EquipmentThreeStar, "equipment_3_star", 3001, 2501, 3, 65),
        new(NormalGachaPrizeTier.EquipmentTwoStar, "equipment_2_star", 3002, 2501, 2, 67),
        new(NormalGachaPrizeTier.EquipmentOneStar, "equipment_1_star", 3003, 2501, 1, 9)
    ];

    private static readonly IReadOnlyDictionary<string, TierDefinition> TierDefinitionsByName =
        new ReadOnlyDictionary<string, TierDefinition>(
            TierDefinitions.ToDictionary(definition => definition.Name, StringComparer.Ordinal));

    private static readonly IReadOnlyDictionary<int, TierDefinition> TierDefinitionsByPrizeGroupId =
        new ReadOnlyDictionary<int, TierDefinition>(
            TierDefinitions.ToDictionary(definition => definition.PrizeGroupId));

    private static readonly ExpectedTierWeight[] ExpectedNormalTierWeights =
    [
        new("character_3_star", 10000101, 100001, 1002, 2),
        new("character_2_star", 10000102, 100001, 1003, 8),
        new("character_1_star", 10000103, 100001, 1004, 30),
        new("equipment_3_star", 10000104, 100001, 3001, 3),
        new("equipment_2_star", 10000105, 100001, 3002, 12),
        new("equipment_1_star", 10000106, 100001, 3003, 45)
    ];

    private static readonly ExpectedTierWeight[] ExpectedGuaranteedTierWeights =
    [
        new("character_3_star", 10000401, 100004, 1002, 20),
        new("character_2_star", 10000402, 100004, 1003, 380),
        new("equipment_3_star", 10000403, 100004, 3001, 30),
        new("equipment_2_star", 10000404, 100004, 3002, 570)
    ];

    private readonly IReadOnlyDictionary<NormalGachaPrizeTier, IReadOnlyList<NormalGachaPrize>> prizesByTier;
    private readonly IReadOnlyList<NormalGachaTierWeight> normalTierWeights;
    private readonly IReadOnlyList<NormalGachaTierWeight> guaranteedTierWeights;

    private NormalGachaPrizeCatalog(CatalogDocument document)
    {
        SourceRevision = document.SourceRevision!;
        Counts = document.Counts!;
        Pool = document.Pool!;
        Buttons = ReadOnly(document.Buttons!);
        normalTierWeights = ReadOnly(ProjectWeights(document.NormalTierWeights!));
        guaranteedTierWeights = ReadOnly(ProjectWeights(document.GuaranteedTierWeights!));

        var prizes = document.Prizes!
            .Select(prize =>
            {
                var definition = TierDefinitionsByPrizeGroupId[prize.GachaPrizeGroupId];
                return new NormalGachaPrize(
                    definition.Tier,
                    prize.GachaPrizeId,
                    prize.GachaPrizeGroupId,
                    prize.AnyType,
                    prize.AnyId,
                    prize.AnyNum,
                    prize.LotWeight,
                    prize.PeriodStartTime,
                    prize.PeriodEndTime);
            })
            .ToArray();

        Prizes = ReadOnly(prizes);
        prizesByTier = new ReadOnlyDictionary<NormalGachaPrizeTier, IReadOnlyList<NormalGachaPrize>>(
            TierDefinitions.ToDictionary(
                definition => definition.Tier,
                definition => (IReadOnlyList<NormalGachaPrize>)ReadOnly(
                    prizes.Where(prize => prize.Tier == definition.Tier).ToArray())));
    }

    public NormalGachaPrizeCatalogSourceRevision SourceRevision { get; }

    public NormalGachaPrizeCatalogCounts Counts { get; }

    public NormalGachaPool Pool { get; }

    public IReadOnlyList<NormalGachaButton> Buttons { get; }

    public IReadOnlyList<NormalGachaPrize> Prizes { get; }

    public static NormalGachaPrizeCatalog LoadFromContentRoot(string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);
        return Load(Path.Combine(contentRoot, "Content", FileName), contentRoot);
    }

    public static NormalGachaPrizeCatalog Load(string catalogPath, string contentRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(catalogPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRoot);

        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        var document = JsonSerializer.Deserialize<CatalogDocument>(
            utf8.GetString(File.ReadAllBytes(catalogPath)),
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            }) ?? throw new InvalidOperationException("The normal gacha prize catalog is empty.");

        Validate(document, contentRoot);
        return new NormalGachaPrizeCatalog(document);
    }

    public IReadOnlyList<NormalGachaPrize> GetPrizes(NormalGachaPrizeTier tier)
    {
        if (!prizesByTier.TryGetValue(tier, out var prizes))
        {
            throw new ArgumentOutOfRangeException(nameof(tier), tier, "The gacha prize tier is not supported.");
        }

        return prizes;
    }

    public IReadOnlyList<NormalGachaTierWeight> GetNormalTierWeights() => normalTierWeights;

    public IReadOnlyList<NormalGachaTierWeight> GetGuaranteedTierWeights() => guaranteedTierWeights;

    private static void Validate(CatalogDocument document, string contentRoot)
    {
        if (!string.Equals(document.SchemaVersion, SchemaVersion, StringComparison.Ordinal) ||
            !string.Equals(document.CatalogState, CatalogState, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The normal gacha prize catalog has an unsupported schema or state.");
        }

        ValidateSourceRevision(document.SourceRevision);
        ValidateCounts(document.Counts);
        ValidatePool(document.Pool);
        ValidateButtons(document.Buttons);
        ValidateTierWeights(document.NormalTierWeights, ExpectedNormalTierWeights, "normal");
        ValidateTierWeights(document.GuaranteedTierWeights, ExpectedGuaranteedTierWeights, "guaranteed");
        ValidatePrizes(document.Prizes, contentRoot);
    }

    private static void ValidateSourceRevision(NormalGachaPrizeCatalogSourceRevision? revision)
    {
        if (revision is null ||
            !string.Equals(revision.MasterRevision, MasterRevision, StringComparison.Ordinal) ||
            !string.Equals(revision.Origin, SourceOrigin, StringComparison.Ordinal) ||
            revision.SourceFiles is null ||
            revision.IdentityCatalogs is null ||
            !string.Equals(revision.SourceFiles.Gachas, "work/device-install/gachas-57201.decoded.csv", StringComparison.Ordinal) ||
            !string.Equals(revision.SourceFiles.GachaButtons, "work/device-install/gacha-buttons-57201.decoded.csv", StringComparison.Ordinal) ||
            !string.Equals(revision.SourceFiles.GachaBoxGroups, "work/device-install/gacha_box_groups-57201.decoded.csv", StringComparison.Ordinal) ||
            !string.Equals(revision.SourceFiles.GachaBoxes, "work/device-install/gacha_boxes-57201.decoded.csv", StringComparison.Ordinal) ||
            !string.Equals(revision.SourceFiles.GachaPrizes, "work/device-install/gacha_prizes-57201.decoded.csv", StringComparison.Ordinal) ||
            !string.Equals(revision.IdentityCatalogs.CharacterVariations, "Content/alpha-playable-unit-catalog.json", StringComparison.Ordinal) ||
            !string.Equals(revision.IdentityCatalogs.Equipment, "Content/equipment-catalog-57701.json", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The normal gacha prize catalog source revision is not approved.");
        }
    }

    private static void ValidateCounts(NormalGachaPrizeCatalogCounts? counts)
    {
        if (counts is null ||
            counts.PoolId != PoolId ||
            counts.EligibleButtons != 2 ||
            counts.NormalTierWeights != 6 ||
            counts.GuaranteedTierWeights != 4 ||
            counts.Prizes != ExpectedPrizeCount ||
            counts.CharacterThreeStarPrizes != 45 ||
            counts.CharacterTwoStarPrizes != 6 ||
            counts.CharacterOneStarPrizes != 9 ||
            counts.EquipmentThreeStarPrizes != 65 ||
            counts.EquipmentTwoStarPrizes != 67 ||
            counts.EquipmentOneStarPrizes != 9)
        {
            throw new InvalidOperationException("The normal gacha prize catalog counts are not approved.");
        }
    }

    private static void ValidatePool(NormalGachaPool? pool)
    {
        if (pool is null ||
            pool.GachaId != PoolId ||
            pool.GachaType != 2 ||
            pool.VisibleType != 0 ||
            pool.LotType != 0 ||
            pool.ReductionType != 0 ||
            !string.Equals(pool.PeriodStartTime, PeriodStart, StringComparison.Ordinal) ||
            !string.Equals(pool.PeriodEndTime, PeriodEnd, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The normal gacha prize catalog pool is not approved.");
        }
    }

    private static void ValidateButtons(IReadOnlyList<NormalGachaButton>? buttons)
    {
        var expected = new[]
        {
            new ExpectedButton(1000101, 300, 1, 0, 0, 0),
            new ExpectedButton(1000102, 3000, 10, 1, 100004, 1)
        };

        if (buttons is null || buttons.Count != expected.Length ||
            buttons.Select(button => button.GachaButtonId).Distinct().Count() != expected.Length)
        {
            throw new InvalidOperationException("The normal gacha prize catalog buttons are incomplete.");
        }

        for (var index = 0; index < expected.Length; index++)
        {
            var button = buttons[index];
            var approved = expected[index];
            if (button is null ||
                button.GachaButtonId != approved.Id ||
                button.GachaId != PoolId ||
                button.PriceAnyType != 1000 ||
                button.PriceAnyId != 0 ||
                button.PriceAnyNum != approved.PriceAnyNum ||
                button.LotNum != approved.LotNum ||
                button.GachaBoxGroupId != 100001 ||
                button.EnsuredLotNum1 != approved.EnsuredLotNum ||
                button.EnsuredGachaBoxGroupId1 != approved.EnsuredGroupId ||
                button.StampNum != approved.StampNum ||
                !string.Equals(button.PeriodStartTime, PeriodStart, StringComparison.Ordinal) ||
                !string.Equals(button.PeriodEndTime, PeriodEnd, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The normal gacha prize catalog buttons are not approved.");
            }
        }
    }

    private static void ValidateTierWeights(
        IReadOnlyList<TierWeightDocument>? weights,
        IReadOnlyList<ExpectedTierWeight> expected,
        string scope)
    {
        if (weights is null || weights.Count != expected.Count)
        {
            throw new InvalidOperationException($"The {scope} gacha tier weights are incomplete.");
        }

        for (var index = 0; index < expected.Count; index++)
        {
            var actual = weights[index];
            var approved = expected[index];
            if (actual is null ||
                !string.Equals(actual.Tier, approved.Tier, StringComparison.Ordinal) ||
                actual.GachaBoxId != approved.GachaBoxId ||
                actual.GachaBoxGroupId != approved.GachaBoxGroupId ||
                actual.GachaPrizeGroupId != approved.GachaPrizeGroupId ||
                actual.LotWeight != approved.LotWeight)
            {
                throw new InvalidOperationException($"The {scope} gacha tier weights are not approved.");
            }
        }
    }

    private static void ValidatePrizes(IReadOnlyList<PrizeDocument>? prizes, string contentRoot)
    {
        if (prizes is null || prizes.Count != ExpectedPrizeCount)
        {
            throw new InvalidOperationException("The normal gacha prize catalog has incomplete prize data.");
        }

        var characterVariationRarities = AlphaPlayableUnitCatalog.LoadFromContentRoot(contentRoot)
            .Units
            .ToDictionary(unit => (long)unit.CharacterVariationId, unit => unit.BasicRank);
        var equipmentRarities = LoadEquipmentRarities(contentRoot);
        var prizeIds = new HashSet<long>();
        var typeAndAnyIds = new HashSet<(int AnyType, long AnyId)>();
        var prizeCountsByGroup = TierDefinitions.ToDictionary(definition => definition.PrizeGroupId, _ => 0);

        foreach (var prize in prizes)
        {
            if (prize is null ||
                !TierDefinitionsByPrizeGroupId.TryGetValue(prize.GachaPrizeGroupId, out var definition) ||
                prize.GachaPrizeId <= 0 ||
                prize.AnyId <= 0 ||
                prize.AnyNum != 1 ||
                prize.LotWeight != 1 ||
                prize.AnyType != definition.AnyType ||
                !prizeIds.Add(prize.GachaPrizeId) ||
                !typeAndAnyIds.Add((prize.AnyType, prize.AnyId)) ||
                !HasValidPeriod(prize.PeriodStartTime, prize.PeriodEndTime))
            {
                throw new InvalidOperationException("The normal gacha prize catalog has invalid prize type, rarity, or uniqueness.");
            }

            var identityRarity = prize.AnyType switch
            {
                2102 when characterVariationRarities.TryGetValue(prize.AnyId, out var rarity) => rarity,
                2501 when equipmentRarities.TryGetValue(prize.AnyId, out var rarity) => rarity,
                _ => 0
            };
            if (identityRarity == 0)
            {
                throw new InvalidOperationException("The normal gacha prize catalog references an unknown identity catalog ID.");
            }

            if (identityRarity != definition.Rarity)
            {
                throw new InvalidOperationException("The normal gacha prize catalog identity rarity does not match its prize tier.");
            }

            prizeCountsByGroup[prize.GachaPrizeGroupId]++;
        }

        if (prizeIds.Count != ExpectedPrizeCount || typeAndAnyIds.Count != ExpectedPrizeCount ||
            TierDefinitions.Any(definition =>
                prizeCountsByGroup[definition.PrizeGroupId] != definition.ExpectedPrizeCount))
        {
            throw new InvalidOperationException("The normal gacha prize catalog has invalid prize counts.");
        }
    }

    private static IReadOnlyDictionary<long, int> LoadEquipmentRarities(string contentRoot)
    {
        var path = Path.Combine(contentRoot, "Content", EquipmentCatalogFileName);
        using var stream = File.OpenRead(path);
        var document = JsonSerializer.Deserialize<EquipmentIdentityDocument>(
            stream,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (document is null ||
            !string.Equals(document.MasterVersion, EquipmentCatalogMasterVersion, StringComparison.Ordinal) ||
            document.Equipments is null)
        {
            throw new InvalidOperationException("The equipment identity catalog is not approved.");
        }

        var equipmentRarities = new Dictionary<long, int>();
        foreach (var equipment in document.Equipments)
        {
            if (equipment is null || equipment.Id <= 0 || equipment.Rarity is < 1 or > 3 ||
                !equipmentRarities.TryAdd(equipment.Id, equipment.Rarity))
            {
                throw new InvalidOperationException("The equipment identity catalog has invalid IDs or rarities.");
            }
        }

        return equipmentRarities;
    }

    private static bool HasValidPeriod(string? start, string? end) =>
        DateTime.TryParseExact(
            start,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var startTime) &&
        DateTime.TryParseExact(
            end,
            "yyyy-MM-dd HH:mm:ss",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var endTime) &&
        endTime >= startTime;

    private static IReadOnlyList<NormalGachaTierWeight> ProjectWeights(
        IReadOnlyList<TierWeightDocument> weights) =>
        weights.Select(weight => new NormalGachaTierWeight(
            TierDefinitionsByName[weight.Tier].Tier,
            weight.GachaBoxId,
            weight.GachaBoxGroupId,
            weight.GachaPrizeGroupId,
            weight.LotWeight)).ToArray();

    private static IReadOnlyList<T> ReadOnly<T>(IReadOnlyList<T> source) =>
        new ReadOnlyCollection<T>(source.ToArray());

    private sealed record CatalogDocument(
        string SchemaVersion,
        string CatalogState,
        NormalGachaPrizeCatalogSourceRevision? SourceRevision,
        NormalGachaPrizeCatalogCounts? Counts,
        NormalGachaPool? Pool,
        IReadOnlyList<NormalGachaButton>? Buttons,
        IReadOnlyList<TierWeightDocument>? NormalTierWeights,
        IReadOnlyList<TierWeightDocument>? GuaranteedTierWeights,
        IReadOnlyList<PrizeDocument>? Prizes);

    private sealed record TierWeightDocument(
        string Tier,
        int GachaBoxId,
        int GachaBoxGroupId,
        int GachaPrizeGroupId,
        int LotWeight);

    private sealed record PrizeDocument(
        long GachaPrizeId,
        int GachaPrizeGroupId,
        int AnyType,
        long AnyId,
        int AnyNum,
        int LotWeight,
        string PeriodStartTime,
        string PeriodEndTime);

    private sealed record EquipmentIdentityDocument(
        string MasterVersion,
        IReadOnlyList<EquipmentIdentityItem> Equipments);

    private sealed record EquipmentIdentityItem(
        long Id,
        int Rarity);

    private sealed record TierDefinition(
        NormalGachaPrizeTier Tier,
        string Name,
        int PrizeGroupId,
        int AnyType,
        int Rarity,
        int ExpectedPrizeCount);

    private sealed record ExpectedTierWeight(
        string Tier,
        int GachaBoxId,
        int GachaBoxGroupId,
        int GachaPrizeGroupId,
        int LotWeight);

    private sealed record ExpectedButton(
        int Id,
        int PriceAnyNum,
        int LotNum,
        int EnsuredLotNum,
        int EnsuredGroupId,
        int StampNum);
}

public enum NormalGachaPrizeTier
{
    CharacterThreeStar,
    CharacterTwoStar,
    CharacterOneStar,
    EquipmentThreeStar,
    EquipmentTwoStar,
    EquipmentOneStar
}

public sealed record NormalGachaPrizeCatalogSourceRevision(
    string MasterRevision,
    string Origin,
    NormalGachaPrizeCatalogSourceFiles SourceFiles,
    NormalGachaPrizeCatalogIdentityCatalogs IdentityCatalogs);

public sealed record NormalGachaPrizeCatalogSourceFiles(
    string Gachas,
    string GachaButtons,
    string GachaBoxGroups,
    string GachaBoxes,
    string GachaPrizes);

public sealed record NormalGachaPrizeCatalogIdentityCatalogs(
    string CharacterVariations,
    string Equipment);

public sealed record NormalGachaPrizeCatalogCounts(
    int PoolId,
    int EligibleButtons,
    int NormalTierWeights,
    int GuaranteedTierWeights,
    int Prizes,
    [property: JsonPropertyName("character_3_star_prizes")] int CharacterThreeStarPrizes,
    [property: JsonPropertyName("character_2_star_prizes")] int CharacterTwoStarPrizes,
    [property: JsonPropertyName("character_1_star_prizes")] int CharacterOneStarPrizes,
    [property: JsonPropertyName("equipment_3_star_prizes")] int EquipmentThreeStarPrizes,
    [property: JsonPropertyName("equipment_2_star_prizes")] int EquipmentTwoStarPrizes,
    [property: JsonPropertyName("equipment_1_star_prizes")] int EquipmentOneStarPrizes);

public sealed record NormalGachaPool(
    int GachaId,
    int GachaType,
    int VisibleType,
    int LotType,
    int ReductionType,
    string PeriodStartTime,
    string PeriodEndTime);

public sealed record NormalGachaButton(
    int GachaButtonId,
    int GachaId,
    int PriceAnyType,
    int PriceAnyId,
    int PriceAnyNum,
    int LotNum,
    int GachaBoxGroupId,
    [property: JsonPropertyName("ensured_lot_num_1")] int EnsuredLotNum1,
    [property: JsonPropertyName("ensured_gacha_box_group_id_1")] int EnsuredGachaBoxGroupId1,
    int StampNum,
    string PeriodStartTime,
    string PeriodEndTime);

public sealed record NormalGachaTierWeight(
    NormalGachaPrizeTier Tier,
    int GachaBoxId,
    int GachaBoxGroupId,
    int GachaPrizeGroupId,
    int LotWeight);

public sealed record NormalGachaPrize(
    NormalGachaPrizeTier Tier,
    long GachaPrizeId,
    int GachaPrizeGroupId,
    int AnyType,
    long AnyId,
    int AnyNum,
    int LotWeight,
    string PeriodStartTime,
    string PeriodEndTime);
