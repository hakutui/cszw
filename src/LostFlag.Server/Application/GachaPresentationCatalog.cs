using System.Collections.ObjectModel;
using System.Text;
using System.Text.Json;

namespace LostFlag.Server.Application;

/// <summary>
/// Versioned optional presentation data. It does not publish a pool, alter a
/// draw, or grant a reward; it only describes clips for an already-settled draw.
/// </summary>
public sealed class GachaPresentationCatalog
{
    public const string FileName = "gacha-presentation-v1.json";
    public const int Version = 1;
    public const string RandomWithoutReplacement = "random_without_replacement";

    private static readonly string[] RequiredGenericMovieKeys =
    [
        "gacha_movie_001",
        "gacha_movie_002"
    ];

    private readonly IReadOnlyDictionary<(int PoolId, string PoolRevision), GachaPresentationPool> pools;

    private GachaPresentationCatalog(
        string revision,
        IReadOnlyDictionary<(int PoolId, string PoolRevision), GachaPresentationPool> pools)
    {
        Revision = revision;
        this.pools = pools;
    }

    public string Revision { get; }

    public IReadOnlyCollection<GachaPresentationPool> Pools => pools.Values.ToArray();

    public static GachaPresentationCatalog LoadFromContentRoot(string contentRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);
        var original = Load(Path.Combine(contentRootPath, "Content", FileName));
        var additionPath = Path.Combine(contentRootPath, "Content", FollowupGachaCatalog.PresentationFileName);
        if (!File.Exists(additionPath)) return original;
        var addition = Load(additionPath);
        if (addition.Revision != "followup-740" ||
            !addition.Pools.Select(pool => pool.PoolId).Order().SequenceEqual(FollowupGachaCatalog.PoolIds.Order()) ||
            addition.Pools.Any(pool => pool.PoolRevision != $"followup-740/pool-{pool.PoolId}"))
            throw new InvalidOperationException("Invalid follow-up gacha presentation identity.");
        return new GachaPresentationCatalog(original.Revision + "+" + addition.Revision,
            new ReadOnlyDictionary<(int PoolId, string PoolRevision), GachaPresentationPool>(
                original.Pools.Concat(addition.Pools).ToDictionary(pool => (pool.PoolId, pool.PoolRevision))));
    }

    /// <summary>
    /// Allows deployment to retain its old wire response until the catalog and
    /// its DI registration are deliberately copied into that deployment.
    /// </summary>
    public static GachaPresentationCatalog? TryLoadFromContentRoot(string contentRootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentRootPath);
        var path = Path.Combine(contentRootPath, "Content", FileName);
        return File.Exists(path) ? LoadFromContentRoot(contentRootPath) : null;
    }

    public static GachaPresentationCatalog Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        return Parse(utf8.GetString(File.ReadAllBytes(path)));
    }

    public static GachaPresentationCatalog Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);
        var document = JsonSerializer.Deserialize<GachaPresentationCatalogDocument>(
            json,
            new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
            }) ?? throw new InvalidOperationException("The gacha presentation catalog is empty.");

        Validate(document);
        var projectedPools = document.Pools!
            .Select(pool => new GachaPresentationPool(
                pool.PoolId,
                pool.PoolRevision!,
                pool.PickupCharacterVariationIds!.ToHashSet(),
                new ReadOnlyDictionary<int, string>(
                    new Dictionary<int, string>(pool.CharacterPvs!)),
                Array.AsReadOnly(pool.GenericMovieKeys!.ToArray())))
            .ToArray();

        return new GachaPresentationCatalog(
            document.Revision!,
            new ReadOnlyDictionary<(int PoolId, string PoolRevision), GachaPresentationPool>(
                projectedPools.ToDictionary(
                    pool => (pool.PoolId, pool.PoolRevision),
                    pool => pool)));
    }

    public bool TryGet(int poolId, string poolRevision, out GachaPresentationPool pool)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolRevision);
        return pools.TryGetValue((poolId, poolRevision), out pool!);
    }

    private static void Validate(GachaPresentationCatalogDocument document)
    {
        if (document.Version != Version)
        {
            throw new InvalidOperationException("The gacha presentation catalog version must be 1.");
        }

        if (string.IsNullOrWhiteSpace(document.Revision))
        {
            throw new InvalidOperationException("The gacha presentation catalog revision is required.");
        }

        if (!string.Equals(
                document.FallbackSelection,
                RandomWithoutReplacement,
                StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                "The gacha presentation catalog fallback_selection must be random_without_replacement.");
        }

        if (document.Pools is null || document.Pools.Count == 0)
        {
            throw new InvalidOperationException("The gacha presentation catalog must contain at least one pool.");
        }

        var keys = new HashSet<(int PoolId, string PoolRevision)>();
        foreach (var pool in document.Pools)
        {
            if (pool is null || pool.PoolId <= 0 || string.IsNullOrWhiteSpace(pool.PoolRevision))
            {
                throw new InvalidOperationException("Each gacha presentation pool requires pool_id and pool_revision.");
            }

            if (!keys.Add((pool.PoolId, pool.PoolRevision)))
            {
                throw new InvalidOperationException(
                    $"The gacha presentation catalog duplicates pool {pool.PoolId}/{pool.PoolRevision}.");
            }

            if (pool.PickupCharacterVariationIds is null ||
                pool.PickupCharacterVariationIds.Count == 0 ||
                pool.PickupCharacterVariationIds.Any(id => id <= 0) ||
                pool.PickupCharacterVariationIds.Distinct().Count() != pool.PickupCharacterVariationIds.Count)
            {
                throw new InvalidOperationException(
                    $"Gacha presentation pool {pool.PoolId} requires distinct positive pickup_character_variation_ids.");
            }

            if (pool.CharacterPvs is null ||
                pool.CharacterPvs.Any(mapping =>
                    mapping.Key <= 0 ||
                    string.IsNullOrWhiteSpace(mapping.Value) ||
                    !pool.PickupCharacterVariationIds.Contains(mapping.Key)))
            {
                throw new InvalidOperationException(
                    $"Gacha presentation pool {pool.PoolId} has a character_pvs mapping outside its pickups.");
            }

            if (pool.GenericMovieKeys is null ||
                !pool.GenericMovieKeys.SequenceEqual(RequiredGenericMovieKeys, StringComparer.Ordinal))
            {
                throw new InvalidOperationException(
                    $"Gacha presentation pool {pool.PoolId} must use gacha_movie_001 and gacha_movie_002 in order.");
            }
        }
    }
}
