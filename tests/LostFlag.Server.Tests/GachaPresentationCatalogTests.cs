using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaPresentationCatalogTests
{
    [Fact]
    public void ParseAcceptsVersionedPoolWithOnlyVerifiedPickupIds()
    {
        var catalog = GachaPresentationCatalog.Parse(CatalogJson(
            """
            "pools": [
              {
                "pool_id": 30003,
                "pool_revision": "master-57201/pool-30003",
                "pickup_character_variation_ids": [901, 1401],
                "character_pvs": { "901": "character_901_pv" },
                "generic_movie_keys": ["gacha_movie_001", "gacha_movie_002"]
              }
            ]
            """));

        Assert.Equal("test-revision", catalog.Revision);
        Assert.True(catalog.TryGet(30003, "master-57201/pool-30003", out var pool));
        Assert.Equal(new[] { 901, 1401 }, pool.PickupCharacterVariationIds.Order());
        Assert.Equal("character_901_pv", pool.CharacterPvs[901]);
    }

    [Fact]
    public void ParseRejectsNonPickupCharacterPvsAndInvalidFallback()
    {
        var invalidMapping = CatalogJson(
            """
            "pools": [
              {
                "pool_id": 30003,
                "pool_revision": "master-57201/pool-30003",
                "pickup_character_variation_ids": [901],
                "character_pvs": { "1401": "invented" },
                "generic_movie_keys": ["gacha_movie_001", "gacha_movie_002"]
              }
            ]
            """);
        var invalidFallback = invalidMapping.Replace(
            "random_without_replacement",
            "weighted_random",
            StringComparison.Ordinal);

        Assert.Contains(
            "outside its pickups",
            Assert.Throws<InvalidOperationException>(() => GachaPresentationCatalog.Parse(invalidMapping)).Message);
        Assert.Contains(
            "fallback_selection",
            Assert.Throws<InvalidOperationException>(() => GachaPresentationCatalog.Parse(invalidFallback)).Message);
    }

    [Fact]
    public void CurrentCatalogContainsTheNineVerifiedEventPoolsAndNoNormalUpPool()
    {
        var catalog = GachaPresentationCatalog.Load(Path.Combine(
            FindServerContentRoot(),
            "Content",
            GachaPresentationCatalog.FileName));

        Assert.Equal(10, catalog.Pools.Count);
        Assert.False(catalog.TryGet(10001, "lostflag-normal-gacha-master-57201/v1", out _));
        Assert.True(catalog.TryGet(30001, "master-57201/pool-30001", out var firstPool));
        Assert.Equal(new[] { 701, 1801 }, firstPool.PickupCharacterVariationIds.Order());
        Assert.True(catalog.TryGet(30020, "master-57201/pool-30020", out var finalPool));
        Assert.Equal(new[] { 6001 }, finalPool.PickupCharacterVariationIds);
    }

    private static string CatalogJson(string body) =>
        """
        {
          "version": 1,
          "revision": "test-revision",
          "fallback_selection": "random_without_replacement",
        """ + body + "\n}";

    private static string FindServerContentRoot()
    {
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Content", GachaPresentationCatalog.FileName)))
        {
            return AppContext.BaseDirectory;
        }

        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var contentRoot = Path.Combine(directory.FullName, "src", "LostFlag.Server");
            if (File.Exists(Path.Combine(contentRoot, "Content", GachaPresentationCatalog.FileName)))
            {
                return contentRoot;
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag server content root.");
    }
}
