using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ItemSaleCatalogTests
{
    /// <summary>
    /// The single Master row that is sellable at a price of zero. It is the reason the
    /// sale flow emits one mutation instead of two — a zero coin credit is rejected by
    /// PlayerAssetPolicy.ValidateTransaction.
    /// </summary>
    private const int ZeroPricedItemId = 2_011_701;

    [Fact]
    public void LoadEmbeddedCarriesEveryMasterRowThatIsForSale()
    {
        var catalog = ItemSaleCatalog.LoadEmbedded();

        Assert.Equal(ItemSaleCatalog.ExpectedItemCount, catalog.Count);
        Assert.Equal(catalog.Count, catalog.Prices.Select(price => price.ItemId).Distinct().Count());
        Assert.All(catalog.Prices, price =>
        {
            Assert.True(price.ItemId > 0);
            Assert.False(string.IsNullOrWhiteSpace(price.Name));
            Assert.True(price.SalePrice >= 0);
            Assert.True(price.ItemCategory > 0);
        });
    }

    [Fact]
    public void ExactlyOneSellableItemIsPricedAtZero()
    {
        var catalog = ItemSaleCatalog.LoadEmbedded();

        var free = catalog.Prices.Where(price => price.SalePrice == 0).ToArray();
        Assert.Equal(ZeroPricedItemId, Assert.Single(free).ItemId);
    }

    [Theory]
    [InlineData(3_000_001, 200)]   // 兵法指南书：初传
    [InlineData(1_000_004, 1000)]  // 活力丹：大
    [InlineData(30_000_006, 300)]  // 跳过券
    [InlineData(30_000_032, 410_000)]
    [InlineData(ZeroPricedItemId, 0)]
    public void FindReturnsTheMasterPrice(int itemId, long expectedPrice)
    {
        var price = ItemSaleCatalog.LoadEmbedded().Find(itemId);

        Assert.NotNull(price);
        Assert.Equal(expectedPrice, price!.SalePrice);
        Assert.Equal(itemId, price.ItemId);
    }

    /// <summary>
    /// Membership is the whole authorisation rule, so absence has to read as a refusal
    /// for both an unknown id and a Master item flagged is_not_for_sale.
    /// </summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2_000_001)]     // an awakening shard: in Master, is_not_for_sale = 1
    [InlineData(int.MaxValue)]
    public void FindReturnsNullForAnythingNotOnTheSaleLedger(int itemId) =>
        Assert.Null(ItemSaleCatalog.LoadEmbedded().Find(itemId));

    [Fact]
    public void LoadRejectsALedgerThatDropsOrAddsARow()
    {
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["items"]!.AsArray().RemoveAt(0);

        Assert.Throws<InvalidOperationException>(() => ItemSaleCatalog.Load(Serialize(document)));
    }

    [Fact]
    public void LoadRejectsALedgerFromAnotherRevision()
    {
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["revision_id"] = "item-sale-master-57701/v2";

        Assert.Throws<InvalidOperationException>(() => ItemSaleCatalog.Load(Serialize(document)));
    }

    [Fact]
    public void LoadRejectsALedgerFromAnotherSchema()
    {
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["schema_version"] = "lostflag-item-sale-price-ledger/v2";

        Assert.Throws<InvalidOperationException>(() => ItemSaleCatalog.Load(Serialize(document)));
    }

    [Fact]
    public void LoadRejectsANegativePrice()
    {
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["items"]![0]!["sale_price"] = -1;

        Assert.Throws<InvalidOperationException>(() => ItemSaleCatalog.Load(Serialize(document)));
    }

    [Fact]
    public void LoadRejectsADuplicatedItemId()
    {
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        var items = document["items"]!.AsArray();
        items[1]!["item_id"] = items[0]!["item_id"]!.GetValue<int>();

        Assert.Throws<InvalidOperationException>(() => ItemSaleCatalog.Load(Serialize(document)));
    }

    /// <summary>
    /// UnmappedMemberHandling.Disallow: a regenerated ledger that grows a column has to
    /// fail at startup rather than silently drop it.
    /// </summary>
    [Fact]
    public void LoadRejectsAnUnknownColumn()
    {
        var document = JsonNode.Parse(EmbeddedLedger())!.AsObject();
        document["items"]![0]!["is_not_for_sale"] = 0;

        Assert.ThrowsAny<Exception>(() => ItemSaleCatalog.Load(Serialize(document)));
    }

    private static byte[] Serialize(JsonObject document) =>
        Encoding.UTF8.GetBytes(document.ToJsonString());

    private static string EmbeddedLedger()
    {
        using var stream = typeof(ItemSaleCatalog).Assembly
            .GetManifestResourceStream(ItemSaleCatalog.ResourceName)
            ?? throw new InvalidOperationException("The item sale price ledger is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
