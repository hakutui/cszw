using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaPrizeCatalogTests
{
    [Fact]
    public void LoadFromContentRootProjectsTheVerifiedPoolTiersAndPrizes()
    {
        var catalog = NormalGachaPrizeCatalog.LoadFromContentRoot(ServerContentRoot);

        Assert.Equal("57201", catalog.SourceRevision.MasterRevision);
        Assert.Equal("official_master_decoded_csv", catalog.SourceRevision.Origin);
        Assert.Equal(10001, catalog.Pool.GachaId);
        Assert.Equal(NormalGachaPrizeCatalog.ExpectedPrizeCount, catalog.Prizes.Count);
        Assert.Equal(2, catalog.Buttons.Count);
        Assert.Equal(new[] { 1000101, 1000102 }, catalog.Buttons.Select(button => button.GachaButtonId));
        Assert.All(catalog.Buttons, button =>
        {
            Assert.Equal(1000, button.PriceAnyType);
            Assert.Equal(0, button.PriceAnyId);
            Assert.Equal(100001, button.GachaBoxGroupId);
        });

        Assert.Equal(
            new[] { 2, 8, 30, 3, 12, 45 },
            catalog.GetNormalTierWeights().Select(weight => weight.LotWeight));
        Assert.Equal(
            new[] { 20, 380, 30, 570 },
            catalog.GetGuaranteedTierWeights().Select(weight => weight.LotWeight));

        Assert.Equal(45, catalog.GetPrizes(NormalGachaPrizeTier.CharacterThreeStar).Count);
        Assert.Equal(6, catalog.GetPrizes(NormalGachaPrizeTier.CharacterTwoStar).Count);
        Assert.Equal(9, catalog.GetPrizes(NormalGachaPrizeTier.CharacterOneStar).Count);
        Assert.Equal(65, catalog.GetPrizes(NormalGachaPrizeTier.EquipmentThreeStar).Count);
        Assert.Equal(67, catalog.GetPrizes(NormalGachaPrizeTier.EquipmentTwoStar).Count);
        Assert.Equal(9, catalog.GetPrizes(NormalGachaPrizeTier.EquipmentOneStar).Count);

        Assert.All(
            catalog.GetPrizes(NormalGachaPrizeTier.CharacterThreeStar)
                .Concat(catalog.GetPrizes(NormalGachaPrizeTier.CharacterTwoStar))
                .Concat(catalog.GetPrizes(NormalGachaPrizeTier.CharacterOneStar)),
            prize => Assert.Equal(2102, prize.AnyType));
        Assert.All(
            catalog.GetPrizes(NormalGachaPrizeTier.EquipmentThreeStar)
                .Concat(catalog.GetPrizes(NormalGachaPrizeTier.EquipmentTwoStar))
                .Concat(catalog.GetPrizes(NormalGachaPrizeTier.EquipmentOneStar)),
            prize => Assert.Equal(2501, prize.AnyType));

        var latestCharacter = catalog.Prizes.Single(prize => prize.GachaPrizeId == 10001177);
        var latestEquipment = catalog.Prizes.Single(prize => prize.GachaPrizeId == 10001201);
        Assert.Equal(4108, latestCharacter.AnyId);
        Assert.Equal("2024-11-01 15:00:00", latestCharacter.PeriodStartTime);
        Assert.Equal(21075, latestEquipment.AnyId);
        Assert.Equal("2025-11-01 15:00:00", latestEquipment.PeriodStartTime);
        Assert.All(catalog.Prizes, prize =>
        {
            Assert.Equal(1, prize.AnyNum);
            Assert.Equal(1, prize.LotWeight);
            Assert.NotEmpty(prize.PeriodStartTime);
            Assert.NotEmpty(prize.PeriodEndTime);
        });
    }

    [Fact]
    public void LoadRejectsAnUnapprovedSourceRevision()
    {
        var root = LoadCanonicalJson();
        root["source_revision"]!["master_revision"] = "invalid";

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaPrizeCatalog.Load(fixture.Path, ServerContentRoot));

        Assert.Contains("source revision", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAnyButtonOutsideTheTwoFreeJewelButtons()
    {
        var root = LoadCanonicalJson();
        root["buttons"]![0]!["gacha_button_id"] = 1000103;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaPrizeCatalog.Load(fixture.Path, ServerContentRoot));

        Assert.Contains("buttons", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAnUnapprovedGuaranteedTierWeight()
    {
        var root = LoadCanonicalJson();
        root["guaranteed_tier_weights"]![1]!["lot_weight"] = 381;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaPrizeCatalog.Load(fixture.Path, ServerContentRoot));

        Assert.Contains("guaranteed gacha tier weights", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAnInvalidPrizeTypeOrDuplicateCharacterVariation()
    {
        var invalidType = LoadCanonicalJson();
        FindPrize(invalidType, 10001001)["any_type"] = 2501;

        using (var fixture = new CatalogFixture(invalidType))
        {
            var exception = Assert.Throws<InvalidOperationException>(
                () => NormalGachaPrizeCatalog.Load(fixture.Path, ServerContentRoot));
            Assert.Contains("prize type", exception.Message, StringComparison.Ordinal);
        }

        var duplicateVariation = LoadCanonicalJson();
        FindPrize(duplicateVariation, 10001002)["any_id"] = 801;

        using var duplicateFixture = new CatalogFixture(duplicateVariation);
        var duplicateException = Assert.Throws<InvalidOperationException>(
            () => NormalGachaPrizeCatalog.Load(duplicateFixture.Path, ServerContentRoot));
        Assert.Contains("uniqueness", duplicateException.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsAPrizeThatIsNotPresentInItsIdentityCatalog()
    {
        var root = LoadCanonicalJson();
        FindPrize(root, 10001001)["any_id"] = 999999;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaPrizeCatalog.Load(fixture.Path, ServerContentRoot));

        Assert.Contains("identity catalog ID", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void LoadRejectsValidIdentitiesPlacedInTheWrongRarityTier()
    {
        var root = LoadCanonicalJson();
        var threeStar = FindPrize(root, 10001001);
        var oneStar = root["prizes"]!.AsArray()
            .Select(node => node!.AsObject())
            .First(prize => prize["gacha_prize_group_id"]!.GetValue<int>() == 1004);
        var threeStarId = threeStar["any_id"]!.GetValue<long>();
        threeStar["any_id"] = oneStar["any_id"]!.GetValue<long>();
        oneStar["any_id"] = threeStarId;

        using var fixture = new CatalogFixture(root);

        var exception = Assert.Throws<InvalidOperationException>(
            () => NormalGachaPrizeCatalog.Load(fixture.Path, ServerContentRoot));

        Assert.Contains("identity rarity", exception.Message, StringComparison.Ordinal);
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static JsonObject LoadCanonicalJson() =>
        JsonNode.Parse(File.ReadAllText(
            Path.Combine(ServerContentRoot, "Content", NormalGachaPrizeCatalog.FileName)))!.AsObject();

    private static JsonObject FindPrize(JsonObject root, long gachaPrizeId) =>
        root["prizes"]!.AsArray()
            .Select(node => node!.AsObject())
            .Single(prize => prize["gacha_prize_id"]!.GetValue<long>() == gachaPrizeId);

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[]
                 {
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName,
                        "src",
                        "LostFlag.Server",
                        "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }

    private sealed class CatalogFixture : IDisposable
    {
        private readonly string root;

        public CatalogFixture(JsonObject document)
        {
            root = System.IO.Path.Combine(
                System.IO.Path.GetTempPath(),
                "lost-flag-normal-gacha-prize-catalog-tests",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            Path = System.IO.Path.Combine(root, NormalGachaPrizeCatalog.FileName);
            File.WriteAllText(Path, document.ToJsonString());
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
