using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Application;

internal sealed record RuinShardCurrency(int Id, string Name, string ImagePath);
internal sealed record RuinShardOffer(int Id, int CurrencyId, int Step, int EquipmentId, string Name, int Price, int EquipmentType);

internal sealed class RuinShardShopCatalog
{
    // Local integration mapping: original shard category is not recovered.
    // Native104 is a Koi-Koi category; use the existing ordinary item tab.
    public const int Category = NormalShopCatalog.ItemShopCategory;
    public const string Revision = "ruin-shard-exchange-evidence-20261022-v2";
    public IReadOnlyList<RuinShardCurrency> Currencies { get; }
    // Keep fingerprints stable across catalog additions so pre-upgrade receipts replay.
    public const string PurchaseFingerprintVersion = "ruin-shard-exchange-evidence-20261021-v1";
    public IReadOnlyList<RuinShardOffer> Offers { get; }

    public RuinShardShopCatalog()
    {
        using var stream = typeof(RuinShardShopCatalog).Assembly.GetManifestResourceStream("LostFlag.RuinShardCurrencies")
            ?? throw new InvalidOperationException("Native ruin shard currencies missing.");
        Currencies = JsonSerializer.Deserialize<RuinShardCurrency[]>(stream)
            ?? throw new InvalidOperationException("Native ruin shard currencies invalid.");
        using var offers = typeof(RuinShardShopCatalog).Assembly.GetManifestResourceStream("LostFlag.RuinShardOffers")
            ?? throw new InvalidOperationException("Ruin shard offers missing.");
        Offers = JsonSerializer.Deserialize<RuinShardOffer[]>(offers)
            ?? throw new InvalidOperationException("Ruin shard offers invalid.");
        if (Currencies.Count != 28 || Currencies.Select(item => item.Id).Distinct().Count() != 28 ||
            Offers.Select(item => item.CurrencyId).Distinct().Count() != Currencies.Count ||
            Offers.Select(item => item.Id).Distinct().Count() != Offers.Count ||
            Offers.Any(offer => !Currencies.Any(currency => currency.Id == offer.CurrencyId) ||
                offer.Id <= 0 || offer.Step is < 1 or > 10 || offer.Price <= 0 ||
                offer.EquipmentId <= 0 || string.IsNullOrWhiteSpace(offer.Name) ||
                offer.EquipmentType != (offer.EquipmentId == 33001 ? 3 : 1)) ||
            Offers.GroupBy(offer => offer.CurrencyId).Any(series =>
                !series.Select(offer => offer.Step).Order().SequenceEqual(Enumerable.Range(1,series.Count()))))
            throw new InvalidOperationException("Ruin shard currency/offer coverage mismatch.");
    }

    public RuinShardOffer? Find(int id) => Offers.SingleOrDefault(offer => offer.Id == id);
    public JsonObject Item(RuinShardOffer offer, int purchased, bool enabled) => new()
    {
        ["id"] = Text(offer.Id), ["shop_item_id"] = Text(offer.Id), ["name"] = offer.Name,
        ["description"] = Currencies.Single(item => item.Id == offer.CurrencyId).Name +
            "交换；可任意顺序兑换，每档永久限购一份。",
        ["description_detail"] = string.Empty, ["sort_no"] = ShopItemSortPolicy.ForWire(offer.Id, 2501),
        ["image_path"] = ShopImagePathPolicy.ForWire($"Equipment/{offer.EquipmentId:D6}/equ{offer.EquipmentId:D6}.png",2501),
        ["shop_category"] = Text(Category), ["use_item_type"] = "2201",
        ["use_item_id"] = Text(offer.CurrencyId), ["use_item_price"] = Text(offer.Price),
        ["sale_any_type"] = "2501", ["sale_any_id"] = Text(offer.EquipmentId), ["sale_any_num"] = "1",
        ["limit_count"] = "1", ["reset_type"] = "0", ["public_period_view_type"] = "0",
        ["period_start_time"] = Storage.RuinExplorationClock.PublishedStart,
        ["period_end_time"] = Storage.RuinExplorationClock.PublishedEnd,
        ["use_ordinary_coin"] = "0", ["charged_coin"] = "0", ["free_coin"] = "0",
        ["bonus_any_type"] = "0", ["bonus_any_id"] = "0", ["bonus_any_num"] = "0",
        ["bought_count"] = Text(purchased), ["enable_item"] = enabled ? "1" : "0"
    };

    public static bool Enabled(RuinShardOffer offer, ISet<int> purchased) =>
        !purchased.Contains(offer.Id);
    public static JsonObject Limit(RuinShardOffer offer, bool purchased) => new()
        { ["shop_item_id"] = Text(offer.Id), ["count"] = purchased ? "1" : "0" };
    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
