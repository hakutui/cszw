using System.Text.Json;

namespace LostFlag.Server.Storage;

// Explicitly approved additions; retain every historical offer identity and price.
internal static class EventPtShopSupplements
{
    internal const int FirstOfferId = 990_100_000;
    internal const int LastOfferId = 990_199_999;
    // Reserve identities per mirror so resubmitting an old quote cannot buy a pricier tier.
    private const int FirstTierId = 1_010_000_000;
    private const int TierStride = 32;
    private const int MaxExchanges = 10;
    private const string ExchangeDescription =
        "活动加成灯幻镜。每面最多兑换10次，每次获得1面等级1、未突破的镜子。刷新商店可查看下一档，价格翻倍。";
    private static readonly Lazy<IReadOnlyDictionary<int, EventShopOffer[]>> Rows = new(Load);
    internal static bool IsSupplement(int id) => id is >= FirstOfferId and <= LastOfferId;
    internal static bool IsMirror(long id) => Rows.Value.Values.SelectMany(v => v)
        .Any(o => o.RewardAssetId == id);

    internal static EventShopConfig ExpandExchangeTiers(EventShopConfig config)
    {
        List<EventShopOffer>? expanded = null;
        for (var index = 0; index < config.Offers.Count; index++)
        {
            var offer = config.Offers[index];
            if (!IsSupplement(offer.ShopItemId))
            {
                expanded?.Add(offer);
                continue;
            }

            if (expanded is null)
            {
                expanded = new List<EventShopOffer>(config.Offers.Count);
                for (var previous = 0; previous < index; previous++)
                    expanded.Add(config.Offers[previous]);
            }

            expanded.Add(offer with { Description = ExchangeDescription });
            var price = offer.PriceAmount;
            for (var tier = 1; tier < MaxExchanges; tier++)
            {
                price *= 2;
                expanded.Add(CreateTier(offer, tier, price));
            }
        }

        if (expanded is null)
            return config;

        var ids = new HashSet<int>();
        foreach (var offer in expanded)
        {
            if (!ids.Add(offer.ShopItemId))
                throw new InvalidDataException("PT mirror exchange tiers collide with existing offers.");
        }
        return config with { Offers = expanded.AsReadOnly() };
    }
    internal static EventShopOffer? FindPurchasedTier(EventShopConfig config, EventShopOrder order)
    {
        if (order.ShopItemId < FirstTierId ||
            order.ShopItemId >= FirstTierId + (LastOfferId - FirstOfferId + 1) * TierStride)
            return null;

        var offset = order.ShopItemId - FirstTierId;
        var tier = offset % TierStride;
        if (tier is 0 or >= MaxExchanges)
            return null;

        var sourceId = FirstOfferId + offset / TierStride;
        foreach (var offer in config.Offers)
        {
            if (offer.ShopItemId == sourceId)
                return CreateTier(offer, tier, order.CurrencyCost);
        }
        return null;
    }

    private static EventShopOffer CreateTier(EventShopOffer source, int tier, long price)
    {
        var tierId = FirstTierId + (source.ShopItemId - FirstOfferId) * TierStride + tier;
        return source with
        {
            ShopItemId = tierId,
            Description = ExchangeDescription,
            PriceAmount = price,
            PrerequisiteShopItemId = tier == 1 ? source.ShopItemId : tierId - 1
        };
    }

    internal static EventShopConfig Apply(EventShopConfig config)
    {
        if (config.ConfigVersion.EndsWith("-wiki-v1", StringComparison.Ordinal) ||
            !Rows.Value.TryGetValue(config.EventGroupId, out var additions)) return config;
        var start = config.Offers.Count;
        if (additions.Any(a => config.Offers.Any(o => o.ShopItemId == a.ShopItemId ||
                o.RewardAssortmentType == 2501 && o.RewardAssetId == a.RewardAssetId)))
            throw new InvalidDataException("PT supplement duplicates an existing event mirror.");
        return config with { Offers = Array.AsReadOnly(config.Offers.Concat(additions.Select((o, i) =>
            o with { SortNo = start + i + 1 })).ToArray()) };
    }

    private static IReadOnlyDictionary<int, EventShopOffer[]> Load()
    {
        using var stream = typeof(EventPtShopSupplements).Assembly
            .GetManifestResourceStream("LostFlag.EventPtShopSupplements")
            ?? throw new InvalidDataException("PT shop supplements missing.");
        var rows = JsonSerializer.Deserialize<Row[]>(stream) ?? [];
        if (rows.Length != 72 || rows.Select(r => r.Id).Distinct().Count() != rows.Length ||
            rows.Select(r => (r.Group, r.Mirror)).Distinct().Count() != rows.Length ||
            rows.Any(r => !IsSupplement(r.Id) || r.Group is < 5 or > 93 ||
                r.Mirror is < 21001 or > 39999 || r.Price != 10000 || string.IsNullOrWhiteSpace(r.Name)))
            throw new InvalidDataException("Invalid approved PT mirror supplements.");
        return rows.GroupBy(r => r.Group).ToDictionary(g => g.Key, g => g.Select(r =>
            new EventShopOffer(r.Id, r.Name,
                "活动加成灯幻镜。兑换获得等级1、未突破的镜子；每期每账号限兑换1面。",
                0, string.Empty, 2501, r.Mirror, 1, EventShopPolicy.LocalEventPointLedgerAssortmentType,
                0, r.Price, 1)).ToArray());
    }

    private sealed record Row(int Id, int Group, int Mirror, string Name, int Price);
}
