using System.Text.Json;
using System.Text.Json.Serialization;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

/// <summary>Immutable Master identities. Publication is controlled separately.</summary>
public sealed class LaunchGachaCatalog
{
    public const string FileName = "launch-gacha-catalog-57201.json";
    internal static IReadOnlyList<int> OriginalPoolIds { get; } =
        Array.AsReadOnly(CatalogInput.Read<int[]>("original-pools"));
    public static IReadOnlyList<int> PoolIds { get; } = Array.AsReadOnly(OriginalPoolIds.Concat(FollowupGachaCatalog.PoolIds).Order().ToArray());
    public IReadOnlyList<LaunchGachaPool> Pools { get; }
    private LaunchGachaCatalog(IReadOnlyList<LaunchGachaPool> pools) => Pools = pools;

    public static LaunchGachaCatalog LoadFromContentRoot(string root)
    {
        var catalog = Parse(File.ReadAllText(Path.Combine(root, "Content", FileName)));
        var additionPath = Path.Combine(root, "Content", "gacha-90010-catalog.json");
        if (!File.Exists(additionPath)) return WithFollowups(root, catalog);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
        options.Converters.Add(new JsonStringEnumConverter());
        var addition = JsonSerializer.Deserialize<Document>(File.ReadAllText(additionPath), options)
            ?? throw new InvalidOperationException("Empty pool 90010 catalog.");
        if (addition.SchemaVersion != "lostflag-launch-gacha/v1" ||
            addition.Source != "project_composed_id_recipe" || addition.Pools is not { Count: 1 })
            throw new InvalidOperationException("Invalid pool 90010 catalog identity.");
        var pool = addition.Pools[0];
        var prizes = pool.Boxes.SelectMany(b => b.Prizes).ToArray();
        if (pool.PoolId != 90010 || pool.PoolRevision != $"master-{addition.MasterRevision}/pool-90010" ||
            pool.EventGroupId != 0 || pool.FrontImagePath != "90010" || pool.BoxGroupId != 900101 ||
            !pool.UsesNativeBoxWeights || !pool.GuaranteesMinimumTwoStarOnLastTenDraw ||
            !pool.PickupCharacterVariationIds.Order().SequenceEqual(new[] { 4701, 7601, 8901 }) ||
            pool.Boxes.Count != 8 || pool.Boxes.Sum(b => b.LotWeight) != 1000 ||
            pool.Boxes.Select(b => b.BoxId).Distinct().Count() != 8 ||
            pool.Boxes.Any(b => b.LotWeight <= 0 || b.Prizes.Count == 0 ||
                b.Prizes.Any(p => p.Tier != b.Tier || p.LotWeight <= 0 || p.AnyNum != 1 ||
                    p.AnyId <= 0 || p.AnyId > int.MaxValue || p.GachaPrizeId <= 0 || p.GachaPrizeId > int.MaxValue ||
                    p.GachaPrizeGroupId != b.PrizeGroupId || p.AnyType is not (2102 or 2501))) ||
            prizes.Select(p => p.GachaPrizeId).Distinct().Count() != prizes.Length ||
            !pool.PickupCharacterVariationIds.Order().SequenceEqual(prizes.Where(p => p.AnyType == 2102 && p.PickupType == 1)
                .Select(p => checked((int)p.AnyId)).Distinct().Order()) ||
            !prizes.Where(p => p.AnyType == 2501 && p.PickupType == 1).Select(p => p.AnyId).Order()
                .SequenceEqual(new long[] { 31003, 31044, 31050 }) ||
            pool.TenDrawLastDrawBoxWeights is not { Count: 6 } guaranteed || guaranteed.Values.Sum() != 1000 ||
            guaranteed.Any(pair => pair.Value <= 0 || !pool.Boxes.Any(b => b.BoxId == pair.Key &&
                b.Tier is not (NormalGachaPrizeTier.CharacterOneStar or NormalGachaPrizeTier.EquipmentOneStar))) ||
            !pool.RequiredResourcePaths.Contains("Android/Gacha/90010"))
            throw new InvalidOperationException("Invalid pool 90010 prizes or weights.");
        return WithFollowups(root, new LaunchGachaCatalog(catalog.Pools.Concat(new[] { pool }).ToList().AsReadOnly()));
    }

    private static LaunchGachaCatalog WithFollowups(string root, LaunchGachaCatalog catalog)
    {
        var path = Path.Combine(root, "Content", FollowupGachaCatalog.FileName);
        if (!File.Exists(path)) return catalog;
        return new LaunchGachaCatalog(catalog.Pools.Concat(FollowupGachaCatalog.Parse(File.ReadAllText(path)))
            .ToList().AsReadOnly());
    }

    public static LaunchGachaCatalog Parse(string json)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        options.Converters.Add(new JsonStringEnumConverter());
        var doc = JsonSerializer.Deserialize<Document>(json, options)
            ?? throw new InvalidOperationException("Empty launch gacha catalog.");
        if (doc.SchemaVersion != "lostflag-launch-gacha/v1" || doc.MasterRevision != "57201" ||
            doc.Source != "official_master_decoded_csv" || doc.Pools is null ||
            !doc.Pools.Select(p => p.PoolId).Order().SequenceEqual(OriginalPoolIds))
            throw new InvalidOperationException("Invalid launch gacha catalog identity.");
        foreach (var pool in doc.Pools)
        {
            var expectedGroup = pool.PoolId switch { 30001 => 0, 30002 or 30003 => 1, 30008 or 30009 => 2, 30011 or 30012 => 3, _ => 5 };
            var prizes = pool.Boxes.SelectMany(b => b.Prizes).ToArray();
            if (pool.PoolRevision != $"master-57201/pool-{pool.PoolId}" || pool.EventGroupId != expectedGroup ||
                pool.BoxGroupId <= 0 || pool.FrontImagePath != pool.PoolId.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                pool.Boxes.Count == 0 || pool.Boxes.Select(b => b.BoxId).Distinct().Count() != pool.Boxes.Count ||
                pool.UsesNativeBoxWeights != (pool.PoolId == 30001) ||
                pool.GuaranteesMinimumTwoStarOnLastTenDraw != (pool.PoolId != 30001) ||
                (pool.UsesNativeBoxWeights && (pool.Boxes.Count != 6 || pool.Boxes.Sum(b => b.LotWeight) != 100)) ||
                prizes.Length == 0 || prizes.Select(p => p.GachaPrizeId).Distinct().Count() != prizes.Length ||
                pool.Boxes.Any(b => b.LotWeight <= 0 || b.Prizes.Count == 0 ||
                    b.Prizes.Any(p => p.Tier != b.Tier || p.LotWeight <= 0 || p.AnyNum != 1 ||
                        p.GachaPrizeGroupId != b.PrizeGroupId || p.AnyType is not (2102 or 2501))) ||
                !pool.Boxes.Select(b => b.Tier).Distinct().Order().SequenceEqual(Enum.GetValues<NormalGachaPrizeTier>().Order()) ||
                !pool.PickupCharacterVariationIds.Order().SequenceEqual(prizes.Where(p => p.AnyType == 2102 && p.PickupType == 1).Select(p => checked((int)p.AnyId)).Distinct().Order()) ||
                pool.RequiredResourcePaths.Count == 0)
                throw new InvalidOperationException($"Invalid launch gacha pool {pool.PoolId}.");
        }
        return new LaunchGachaCatalog(doc.Pools.AsReadOnly());
    }

    public void ValidatePresentation(GachaPresentationCatalog presentation)
    {
        foreach (var pool in Pools)
            if (!presentation.TryGet(pool.PoolId, pool.PoolRevision, out var entry) ||
                !entry.PickupCharacterVariationIds.SetEquals(pool.PickupCharacterVariationIds))
                throw new InvalidOperationException($"PV pickups disagree with Master pool {pool.PoolId}.");
    }

    public LaunchGachaPool? Find(int id) => Pools.SingleOrDefault(p => p.PoolId == id);

    private sealed record Document(string SchemaVersion, string MasterRevision, string Source, List<LaunchGachaPool> Pools);
}

public sealed record LaunchGachaPool(
    int PoolId, string PoolRevision, int EventGroupId, string FrontImagePath,
    int BoxGroupId, string MasterStart, string MasterEnd,
    IReadOnlyList<LaunchGachaBox> Boxes, IReadOnlyList<int> PickupCharacterVariationIds,
    IReadOnlyList<string> RequiredResourcePaths, bool OriginalArchiveUiAvailable,
    bool? UseNativeBoxWeights = null, bool? TenDrawLastDrawMinimumTwoStar = null,
    IReadOnlyDictionary<int, int>? TenDrawLastDrawBoxWeights = null)
{
    public bool UsesNativeBoxWeights => UseNativeBoxWeights ?? false;
    public bool GuaranteesMinimumTwoStarOnLastTenDraw => TenDrawLastDrawMinimumTwoStar ?? true;

    public NormalGachaPoolRevision ToRevision()
    {
        var prizes = Boxes.SelectMany(b => b.Prizes).Select(p => p.ToPrize()).ToArray();
        return new NormalGachaPoolRevision(PoolRevision, DateTimeOffset.ParseExact(
            MasterStart + "+09:00", "yyyy-MM-dd HH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture),
            prizes, prizes.GroupBy(p => p.Tier).ToDictionary(g => g.Key, g => g.Count()), PoolId, this);
    }
}
public sealed record LaunchGachaBox(int BoxId, int PrizeGroupId, NormalGachaPrizeTier Tier, int LotWeight, IReadOnlyList<LaunchGachaPrize> Prizes);
public sealed record LaunchGachaPrize(NormalGachaPrizeTier Tier, long GachaPrizeId, int GachaPrizeGroupId,
    int AnyType, long AnyId, int AnyNum, int LotWeight, string PeriodStartTime, string PeriodEndTime, int PickupType)
{
    public NormalGachaPrize ToPrize() => new(Tier, GachaPrizeId, GachaPrizeGroupId, AnyType, AnyId, AnyNum, LotWeight, PeriodStartTime, PeriodEndTime);
}
