using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

// Local shop prices.
internal static class RuinCommonKeyShopCatalog
{
    internal const int OfferId = 940410001;
    internal const int ItemId = 40020001;
    internal const int Category = NormalShopCatalog.ItemShopCategory;
    internal const int Price = 100;
    internal const int MonthlyLimit = 10;

    internal static DateTimeOffset MonthStart(DateTimeOffset now)
    {
        var businessDate = GameBusinessCalendar.GetBusinessDate(now);
        return new DateTimeOffset(businessDate.Year, businessDate.Month, 1, 5, 0, 0, TimeSpan.FromHours(9)).ToUniversalTime();
    }

    internal static DateTimeOffset MonthEnd(DateTimeOffset now) =>
        MonthStart(now).ToOffset(TimeSpan.FromHours(9)).AddMonths(1).ToUniversalTime();

    internal static JsonObject Item(int purchased = 0) => new()
    {
        ["id"] = Text(OfferId), ["shop_item_id"] = Text(OfferId),
        ["name"] = "通用遗迹钥匙",
        ["description"] = "立即领取任意一个正在探索的遗迹的一次探索奖励。每月限购10把，免费宝珠优先，不足部分使用付费宝珠。",
        ["sort_no"] = "400", ["image_path"] = ShopImagePathPolicy.ForWire("Item/40020001/itm40020001.png", 2201),
        ["shop_category"] = Text(Category), ["use_item_type"] = "1000", ["use_item_id"] = "0",
        ["use_item_price"] = Text(Price), ["use_ordinary_coin"] = "0",
        ["sale_any_type"] = "2201", ["sale_any_id"] = Text(ItemId), ["sale_any_num"] = "1",
        ["limit_count"] = Text(MonthlyLimit), ["reset_type"] = "3", ["public_period_view_type"] = "0",
        ["period_start_time"] = RuinExplorationClock.PublishedStart, ["period_end_time"] = RuinExplorationClock.PublishedEnd,
        ["event_group_id"] = "0", ["description_detail"] = string.Empty, ["expired_time"] = string.Empty,
        ["raid_id"] = "0", ["totalwar_id"] = "0", ["device_type"] = "0", ["purchase_type"] = "0",
        ["product_item_id"] = string.Empty, ["product_item_price"] = "0", ["charged_coin"] = "0", ["free_coin"] = "0",
        ["bonus_any_type"] = "0", ["bonus_any_id"] = "0", ["bonus_any_num"] = "0",
        ["bought_count"] = Text(purchased), ["enable_item"] = purchased < MonthlyLimit ? "1" : "0"
    };

    internal static JsonObject Limit(int purchased) => new()
    {
        ["shop_item_id"] = Text(OfferId), ["count"] = Text(purchased)
    };

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
