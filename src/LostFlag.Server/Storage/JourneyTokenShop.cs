using LostFlag.Server.Application;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Storage;

// A group may return later. Keep one stock counter per actual opening date,
// independent of the daily shelf and of the 10x ordinary item allowance.
internal static class JourneyTokenShop
{
    internal const int JourneyToken = 30019001;
    internal const int JourneyOffer = 970012002;
    private const int JourneySlot = 989000000;
    internal const int Price = 200000;

    internal static int? Group(int id)
    {
        if (id < JourneySlot + 10000 || id >= JourneySlot + 1000000) return null;
        return (id - JourneySlot) / 10000;
    }

    internal static EventShopOffer Offer(int id) => new(
        id, "旅路之证", "每期普通活动限兑换1个，可跨期累积。集齐6个可在商城「推荐」兑换哈克奥罗【崭新旅途】，也可留给今后加入的角色。",
        0, "Item/30019001/itm30019001.png", 2201, JourneyToken, 1,
        EventShopPolicy.LocalEventPointLedgerAssortmentType, 0, Price, 1);

    internal static EventShopConfig Append(EventShopConfig config, DateTimeOffset starts)
    {
        var first = new DateTimeOffset(2026, 12, 10, 16, 0, 0, TimeSpan.Zero);
        if (starts < first || config.CurrencyType != EventShopPolicy.EventPointCurrencyType ||
            config.EventGroupId is < 1 or > 99 || !LaunchEventShopCatalog.IsKnownConfigVersion(config.ConfigVersion))
            return config;
        int day = (starts - first).Days;
        if (day >= 10000) return config;
        int id = JourneySlot + 10000 * config.EventGroupId + day;
        var rows = new List<EventShopOffer>(config.Offers.Count + 1) { Offer(id) };
        foreach (var existing in config.Offers)
        {
            if (Group(existing.ShopItemId) != null ||
                existing.RewardAssortmentType == 2201 && existing.RewardAssetId == JourneyToken)
                throw new InvalidOperationException("Duplicate event token offer.");
            rows.Add(existing);
        }
        return config with { Offers = rows.AsReadOnly() };
    }

    internal static EventShopOffer? Receipt(string version, int id)
    {
        if (Group(id) is int group && LaunchEventShopCatalog.IsKnownConfigVersion(version) &&
            EventShopPolicy.GetConfig(version).EventGroupId == group)
            return Offer(id);
        return null;
    }

    internal static bool RecommendedPayment(CharacterShopOffer offer)
    {
        if (offer.Id == JourneyOffer)
            return offer.Category == 1 && offer.UnitId == 12002 && offer.PaymentType == 2201 &&
                   offer.PaymentId == JourneyToken && offer.Price == 6;
        return offer.PaymentType == 1101 && offer.PaymentId == 0;
    }

    internal static IEnumerable<long>? Changed(int id) =>
        id == JourneyOffer ? new long[] { JourneyToken } : null;

    internal static int? ResolveGroup(int id) => Group(id) ?? LaunchEventShopCatalog.FindOfferGroup(id);

    internal static JsonObject Details(JsonObject item)
    {
        if (int.TryParse(item["id"]?.ToString(), out var id) &&
            (id == JourneyOffer || Group(id) != null))
            item["description_detail"] = item["description"]?.ToString();
        return item;
    }
}
