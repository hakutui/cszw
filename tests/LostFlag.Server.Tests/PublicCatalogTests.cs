using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PublicCatalogTests
{
    [Fact]
    public void ArbitraryKeyOffersUseTheProvidedTerms()
    {
        var row = new RuinKeyShopOffer(11, 22, 33, "Sample", "Example", "Item/22/itm22.png", 72, 8);
        var catalog = new RuinKeyShopCatalog([row]);
        var item = Assert.Single(catalog.Offers).ToNativeItem();
        Assert.Equal("22", item["sale_any_id"]!.ToString());
        Assert.Equal("72", item["use_item_price"]!.ToString());
        Assert.Equal("8", item["limit_count"]!.ToString());
        Assert.Throws<InvalidDataException>(() => new RuinKeyShopCatalog([row, row]));
        Assert.Throws<InvalidDataException>(() => new RuinKeyShopCatalog([row with { Price = 0 }]));
    }

    [Fact]
    public void RescueOffersRespectCustomOrderAndLimit()
    {
        var first = new SpecializedGameplayShopOffer(71, 9, null, null, 6, 12, 2, SortNo: 4);
        var next = first with { ShopItemId = 8, SortNo = 7 };
        var sorted = SpecializedGameplayShopCatalog.OrderRescueOffers([next, first]);
        Assert.Equal(first, sorted[0]);
        Assert.Equal(next, sorted[1]);
        Assert.Throws<InvalidDataException>(() => SpecializedGameplayShopCatalog.OrderRescueOffers([first, first]));
    }

    [Fact]
    public void CatalogInputRejectsTraversalAndMissingDeploymentFiles()
    {
        Assert.Throws<ArgumentException>(() => CatalogInput.Read<int[]>("../outside"));
        Assert.Throws<InvalidDataException>(() => CatalogInput.Read<int[]>("missing-" + Guid.NewGuid().ToString("N")));
    }

    [Fact]
    public void CatalogParsingRejectsEmptyAndMalformedInputs()
    {
        Assert.Equal(new[] { 2, 4 }, CatalogInput.Parse<int[]>("[2,4]"u8));
        Assert.Throws<InvalidDataException>(() => CatalogInput.Parse<int[]>("null"u8));
        Assert.Throws<System.Text.Json.JsonException>(() => CatalogInput.Parse<int[]>("[false]"u8));
    }

    [Theory]
    [InlineData(201, 1031)]
    [InlineData(301, 1032)]
    public void DisplayTextDoesNotChangePriceOrReward(int category, int currency)
    {
        var offer = new SpecializedGameplayShopOffer(35, category, category == 201 ? 1 : null,
            category == 301 ? 1 : null, 20, 50, 3, Label: "Sample");
        Assert.Equal("Sample", offer.ToNativeItem()["name"]!.ToString());
        Assert.Equal("20", (offer with { Label = null }).ToNativeItem()["name"]!.ToString());
        var item = offer.ToNativeItem(name: "Display", description: "Sample description");
        Assert.Equal("Display", item["name"]!.ToString());
        Assert.Equal("Sample description", item["description"]!.ToString());
        Assert.Equal(currency.ToString(), item["use_item_type"]!.ToString());
        Assert.Equal("20", item["sale_any_id"]!.ToString());
        Assert.Equal("50", item["use_item_price"]!.ToString());
        Assert.Equal("3", item["limit_count"]!.ToString());
    }
}
