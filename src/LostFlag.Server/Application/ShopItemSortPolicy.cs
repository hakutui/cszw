using System.Globalization;
namespace LostFlag.Server.Application;

// Native shop cards sort by this wire field. Leave catalog identity and prices intact.
internal static class ShopItemSortPolicy
{
    internal static System.Text.Json.Nodes.JsonObject Apply(System.Text.Json.Nodes.JsonObject item)
    {
        if (item["sale_any_type"]?.ToString() == "2501" &&
            int.TryParse(item["sort_no"]?.ToString(), out var sort) && sort < 2_000_000_000)
            item["sort_no"] = ForWire(sort, 2501);
        if (item["shop_category"]?.ToString() == "3" &&
            int.TryParse(item["id"]?.ToString(), out var id) && id is >= 831001 and <= 831017)
            item["description"] = "使用100个免费宝珠兑换1个当前调伏战门票，不限购。";
        return item;
    }

    internal static string ForWire(int sortNo, int rewardType) =>
        (rewardType == 2501 ? checked(2_000_000_000 + sortNo % 100_000_000) : sortNo)
            .ToString(CultureInfo.InvariantCulture);
}
