using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ShopImagePathPolicyTests
{
    [Theory]
    [InlineData("Item/30000042/itm30000042.png")]
    [InlineData("Item/03000001/itm03000001.png")]
    [InlineData("Item/03000001/itm03000001")]
    [InlineData(" Item/03000001/itm03000001.png ")]
    [InlineData("Item\\03000001\\itm03000001.png")]
    public void Blanks_size_less_item_sprite_names_for_item_rewards(string imagePath)
    {
        // The client cannot resolve the size-less Master shape inside the bundle; an
        // empty path makes it derive itm<id>_m.png / itm<id>_s.png natively.
        Assert.Equal(
            string.Empty,
            ShopImagePathPolicy.ForWire(imagePath, ShopImagePathPolicy.ItemAssortmentType));
    }

    [Theory]
    [InlineData("Equipment/100001/equ100001.png")]
    [InlineData("Equipment/100001/equ100001")]
    public void Blanks_size_less_equipment_sprite_names_for_equipment_rewards(string imagePath)
    {
        Assert.Equal(
            string.Empty,
            ShopImagePathPolicy.ForWire(imagePath, ShopImagePathPolicy.EquipmentAssortmentType));
    }

    [Theory]
    [InlineData("Item/14000002/Item_14000002.pack", ShopImagePathPolicy.ItemAssortmentType)]
    [InlineData("Item/14000001/Item_14000001.pack", ShopImagePathPolicy.ItemAssortmentType)]
    [InlineData(" Item/14000002/Item_14000002.pack ", ShopImagePathPolicy.ItemAssortmentType)]
    [InlineData("Item\\14000002\\Item_14000002.pack", ShopImagePathPolicy.ItemAssortmentType)]
    [InlineData("Equipment/100001/Equipment_100001.pack", ShopImagePathPolicy.EquipmentAssortmentType)]
    public void Bundle_hints_use_the_native_reward_sprite(string imagePath, int assortmentType)
    {
        Assert.Equal(string.Empty, ShopImagePathPolicy.ForWire(imagePath, assortmentType));
    }

    [Fact]
    public void Catalog_completion_item_uses_native_item_icon()
    {
        var catalog = new NormalShopCatalog();
        var offers = catalog.GetNormalOffers().Concat(catalog.GetItemOffers())
            .Concat(catalog.CreateDailyOfferSet(1, new DateOnly(2026, 11, 6)));
        Assert.All(offers, offer => Assert.Equal(string.Empty,
            ShopImagePathPolicy.ForWire(offer.ImagePath, ShopImagePathPolicy.ItemAssortmentType)));
        var completion = catalog.FindItemOffer(NormalShopCatalog.ExpeditionCompletionShopItemId)!;
        Assert.Equal(14_000_002, completion.RewardItemId);
        Assert.Equal(500, completion.OrdinaryCoinPrice);
        Assert.Equal(2, completion.PlayerLimit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Empty_input_stays_empty(string? imagePath)
    {
        Assert.Equal(
            string.Empty,
            ShopImagePathPolicy.ForWire(imagePath, ShopImagePathPolicy.ItemAssortmentType));
        Assert.Equal(string.Empty, ShopImagePathPolicy.ForWire(imagePath, 2102));
    }

    [Theory]
    [InlineData("Item/30000042/itm30000042_m.png")]
    [InlineData("Item/30000042/itm30000042_s.png")]
    [InlineData("Equipment/100001/equ100001_m.png")]
    [InlineData("Panel/Shop/special_offer.png")]
    public void Keeps_explicit_loadable_overrides(string imagePath)
    {
        Assert.Equal(
            imagePath,
            ShopImagePathPolicy.ForWire(imagePath, ShopImagePathPolicy.ItemAssortmentType));
        Assert.Equal(
            imagePath,
            ShopImagePathPolicy.ForWire(imagePath, ShopImagePathPolicy.EquipmentAssortmentType));
    }

    [Theory]
    [InlineData(2102)]
    [InlineData(2601)]
    [InlineData(2602)]
    public void Leaves_other_assortment_types_untouched(int assortmentType)
    {
        const string imagePath = "Item/30000042/itm30000042.png";
        Assert.Equal(imagePath, ShopImagePathPolicy.ForWire(imagePath, assortmentType));
        const string bundlePath = "Item/14000002/Item_14000002.pack";
        Assert.Equal(bundlePath, ShopImagePathPolicy.ForWire(bundlePath, assortmentType));
    }
}
