using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class KoikoiShopCatalogTests
{
    /// <summary>
    /// Only card backs are on sale; home media are already unlocked.
    /// Voices and the single card front are not,
    /// because their icons exist in neither resource layer and every one of those
    /// cells would render as a white block.
    /// </summary>
    private static readonly IReadOnlyDictionary<int, int> PublishedScope = new Dictionary<int, int>
    {
        [KoikoiMasterCatalog.CardBackCategory] = 6
    };

    [Fact]
    public void LoadEmbeddedPublishesTheApprovedShelfAtTheWikiPrice()
    {
        var shop = KoikoiShopCatalog.LoadEmbedded(Master);

        Assert.Equal(KoikoiShopCatalog.ExpectedOfferCount, shop.Offers.Count);
        Assert.Equal(
            PublishedScope.OrderBy(entry => entry.Key),
            shop.Offers.GroupBy(offer => offer.ItemCategory)
                .ToDictionary(group => group.Key, group => group.Count())
                .OrderBy(entry => entry.Key));
        // wiki 常設木札交換: 背景 / BGM / 札柄 are 10,000 木札 with an exchange
        // limit of one, so a player can never hold two of the same piece.
        Assert.All(shop.Offers, offer => Assert.Equal(KoikoiShopCatalog.OfferPrice, offer.Price));
        Assert.All(shop.Offers, offer => Assert.Equal(KoikoiShopCatalog.OfferPlayerLimit, offer.PlayerLimit));
    }

    [Fact]
    public void EveryOfferIsResolvableAndOrderedForTheShelf()
    {
        var shop = KoikoiShopCatalog.LoadEmbedded(Master);

        // sort_no drives the cell order; a gap or a repeat would shuffle the
        // shelf between responses.
        Assert.Equal(
            Enumerable.Range(1, shop.Offers.Count),
            shop.Offers.Select(offer => offer.SortNo));
        Assert.Equal(shop.Offers.Count, shop.Offers.Select(offer => offer.ItemId).Distinct().Count());
        Assert.All(shop.Offers, offer => Assert.True(shop.TryGetOffer(offer.ItemId, out var found)
            && found.ItemId == offer.ItemId));
        Assert.False(shop.TryGetOffer(1, out _));
    }

    [Fact]
    public void EveryOfferAgreesWithTheKoiKoiMasterAndCarriesAShelfLabel()
    {
        var master = Master;
        var shop = KoikoiShopCatalog.LoadEmbedded(master);

        foreach (var offer in shop.Offers)
        {
            // The granted item id is the shop item id, so a drifted master would
            // silently hand out something other than the pictured piece.
            Assert.Equal(offer.ItemCategory, master.GetItemCategory(offer.ItemId));
            Assert.True(master.IsCustomisationItem(offer.ItemId));
            Assert.False(string.IsNullOrWhiteSpace(offer.Name));
            Assert.False(string.IsNullOrWhiteSpace(offer.Description));
        }
    }

    [Fact]
    public void PeriodsAreTheOfficialWindowAndCoverTheCurrentCompatibilityClock()
    {
        var shop = KoikoiShopCatalog.LoadEmbedded(Master);

        // The client parses every ShopItemResponseData field as a string, so the
        // official window is carried through verbatim rather than synthesised.
        Assert.All(shop.Offers, offer =>
        {
            Assert.True(DateTime.TryParse(offer.PeriodStartTime, out var start));
            Assert.True(DateTime.TryParse(offer.PeriodEndTime, out var end));
            Assert.True(start < end);
            // 2019 is inside the window the compatibility clock reports; an
            // expired window is exactly what blanked the shop tabs before.
            Assert.True(start < new DateTime(2019, 1, 1) && end > new DateTime(2019, 1, 1));
        });
    }

    [Fact]
    public void LoadRejectsALedgerThatWidensTheApprovedScope()
    {
        var master = Master;
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        var offers = document["offers"]!.AsArray();
        // A voice item: published in the master, but with no icon package, so it
        // must never reach the shelf however the ledger is regenerated.
        offers.Add(new JsonObject
        {
            ["item_id"] = master.Voices[0],
            ["item_category"] = KoikoiMasterCatalog.VoiceCategory,
            ["sort_no"] = offers.Count + 1,
            ["name"] = "voice",
            ["description"] = "voice",
            ["price"] = KoikoiShopCatalog.OfferPrice,
            ["player_limit"] = KoikoiShopCatalog.OfferPlayerLimit,
            ["period_start_time"] = "2018-01-01 00:00:00",
            ["period_end_time"] = "2037-12-31 23:59:59"
        });
        document["offer_count"] = offers.Count;

        Assert.Throws<InvalidOperationException>(() =>
            KoikoiShopCatalog.Load(Encoding.UTF8.GetBytes(document.ToJsonString()), master));
    }

    [Fact]
    public void LoadRejectsALedgerThatDisagreesWithTheMaster()
    {
        var master = Master;
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        // Same count and same category totals, but the first offer now claims a
        // category the master does not give it.
        document["offers"]![0]!["item_category"] = KoikoiMasterCatalog.BgmCategory;

        Assert.Throws<InvalidOperationException>(() =>
            KoikoiShopCatalog.Load(Encoding.UTF8.GetBytes(document.ToJsonString()), master));
    }

    [Fact]
    public void LoadRejectsALedgerThatRepricesTheShelf()
    {
        var master = Master;
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["offers"]![0]!["price"] = 1;

        Assert.Throws<InvalidOperationException>(() =>
            KoikoiShopCatalog.Load(Encoding.UTF8.GetBytes(document.ToJsonString()), master));
    }

    [Fact]
    public void LoadRejectsALedgerThatPaysOrChargesInTheWrongCurrency()
    {
        var master = Master;
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["payment_assortment_type"] = KoikoiMasterCatalog.ItemAssortmentType;

        Assert.Throws<InvalidOperationException>(() =>
            KoikoiShopCatalog.Load(Encoding.UTF8.GetBytes(document.ToJsonString()), master));
    }

    private static KoikoiMasterCatalog Master => KoikoiMasterCatalog.LoadFromContentRoot(ServerContentRoot);

    private static string EmbeddedLedger()
    {
        using var stream = typeof(KoikoiShopCatalog).Assembly
            .GetManifestResourceStream(KoikoiShopCatalog.ResourceName)
            ?? throw new InvalidOperationException("The Koi-Koi shop product ledger is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        foreach (var startingDirectory in new[] {
                     Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") ?? Directory.GetCurrentDirectory(),
                     AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new InvalidOperationException("Could not locate the LostFlag.Server project root.");
    }
}
