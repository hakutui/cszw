using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

internal sealed class RuinKeyShopCatalog
{
    public const int ShopCategory = 5;
    public const int CurrencyAssortmentType = 1030;
    public const int KeyAssortmentType = 2201;
    private readonly RuinKeyShopOffer[] LocalOffers;
    public RuinKeyShopCatalog() : this(CatalogInput.Read<RuinKeyShopOffer[]>("ruin-key-shop")) { }
    internal RuinKeyShopCatalog(IEnumerable<RuinKeyShopOffer> offers)
    {
        LocalOffers = offers.ToArray();
        if (LocalOffers.Any(x => x.ShopItemId <= 0 || x.ItemId <= 0 || x.EventGroupId <= 0 ||
            x.Price <= 0 || x.AccountLimit <= 0 || string.IsNullOrWhiteSpace(x.Name)) ||
            LocalOffers.Select(x => x.ShopItemId).Distinct().Count() != LocalOffers.Length ||
            LocalOffers.Select(x => x.ItemId).Distinct().Count() != LocalOffers.Length)
            throw new InvalidDataException("Invalid ruin key offers.");
    }
    public IReadOnlyList<RuinKeyShopOffer> Offers => LocalOffers;
    public bool Contains(int shopItemId) => LocalOffers.Any(offer => offer.ShopItemId == shopItemId);
    public bool IsOfferId(int shopItemId) => Contains(shopItemId);
}

internal sealed record RuinKeyShopOffer(
    int ShopItemId, int ItemId, int EventGroupId, string Name, string Description, string ImagePath, int Price, int AccountLimit)
{
    public JsonObject ToNativeItem() => new()
    {
        ["id"] = ShopItemId.ToString(CultureInfo.InvariantCulture),
        ["event_group_id"] = EventGroupId.ToString(CultureInfo.InvariantCulture),
        ["name"] = Name,
        ["description"] = Description,
        ["sort_no"] = (ItemId - 40010000).ToString(CultureInfo.InvariantCulture),
        ["image_path"] = ShopImagePathPolicy.ForWire(ImagePath, RuinKeyShopCatalog.KeyAssortmentType),
        ["shop_category"] = RuinKeyShopCatalog.ShopCategory.ToString(CultureInfo.InvariantCulture),
        ["use_item_price"] = Price.ToString(CultureInfo.InvariantCulture),
        ["sale_any_type"] = RuinKeyShopCatalog.KeyAssortmentType.ToString(CultureInfo.InvariantCulture),
        ["sale_any_id"] = ItemId.ToString(CultureInfo.InvariantCulture),
        ["sale_any_num"] = "1",
        ["limit_count"] = AccountLimit.ToString(CultureInfo.InvariantCulture),
        ["reset_type"] = "0",
        ["public_period_view_type"] = "0",
        ["period_start_time"] = RuinExplorationClock.PublishedStart,
        ["period_end_time"] = RuinExplorationClock.PublishedEnd
    };
}
