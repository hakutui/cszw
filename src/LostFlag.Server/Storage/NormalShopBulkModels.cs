using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;

namespace LostFlag.Server.Storage;

internal sealed record NormalShopBulkLine(int ShopItemId, int PurchaseNum);
internal sealed record NormalShopBulkCost(int AssortmentType, long AssetId, long Required, long Owned);
internal sealed record NormalShopBulkQuote(string QuoteId, int ShopCategory, DateOnly ServerDate,
    DateTimeOffset ExpiresAtUtc, string Snapshot, IReadOnlyList<NormalShopBulkLine> Items,
    IReadOnlyList<NormalShopBulkCost> Costs)
{
    public bool CanPurchase => Items.Count > 0 && Costs.All(cost => cost.Owned >= cost.Required);
}
internal sealed record NormalShopBulkBuyRequest(long UserId, int ShopCategory, string QuoteId,
    string RequestId, DateOnly ServerDate, DateTimeOffset RequestedAtUtc, string? ReleaseRevision)
{
    internal bool IncludeCommonKey { get; init; }
    internal Func<DateTimeOffset>? UtcNow { get; init; }
    internal Func<DateTimeOffset, bool>? CommonKeyAvailability { get; init; }
}
internal sealed record NormalShopBulkResult(string? ResponseJson, string? ErrorCode = null);

internal partial interface INormalShopStore
{
    Task<NormalShopBulkQuote> QuoteAsync(long userId, int category, DateOnly date, DateTimeOffset now,
        string? releaseRevision, NormalShopCatalog catalog, CancellationToken ct, bool includeCommonKey = false);
    Task<NormalShopBulkResult> BuyBulkAsync(NormalShopBulkBuyRequest request, NormalShopCatalog catalog,
        Func<IReadOnlyList<NormalShopBulkLine>, PlayerAssetBalances, string> responseFactory, CancellationToken ct);
}
internal sealed partial class NormalShopStore
{
    internal Task<int> CommonKeyPurchaseCountAsync(long userId, DateTimeOffset now, CancellationToken ct) =>
        inner is PostgresNormalShopStore postgres
            ? postgres.CommonKeyPurchaseCountAsync(userId, now, ct)
            : throw new InvalidOperationException("Common-key purchases require PostgreSQL storage.");
    internal Task<NormalShopBulkQuote> QuoteAsync(long userId, int category, DateOnly date, DateTimeOffset now,
        string? releaseRevision, NormalShopCatalog catalog, CancellationToken ct, bool includeCommonKey = false) =>
        inner.QuoteAsync(userId, category, date, now, releaseRevision, catalog, ct, includeCommonKey);
    internal Task<NormalShopBulkResult> BuyBulkAsync(NormalShopBulkBuyRequest request, NormalShopCatalog catalog,
        Func<IReadOnlyList<NormalShopBulkLine>, PlayerAssetBalances, string> responseFactory, CancellationToken ct) =>
        inner.BuyBulkAsync(request, catalog, responseFactory, ct);
}

internal static class NormalShopBulkPolicy
{
    internal const string QuoteRoute = "shop/bulk_quote";
    internal const string BuyRoute = "shop/bulk_buy";
    internal const string QuoteFingerprint = "normal-shop-bulk-quote-v1";
    internal static readonly TimeSpan QuoteLifetime = TimeSpan.FromMinutes(10);

    internal static void RequireCategory(int category)
    {
        if (category is < 1 or > 3)
            throw new Protocol.ProtocolException("normal_shop_bulk_category_invalid", "仅支持普通、每日和道具商店一键购买。");
    }

    internal static IReadOnlyList<NormalShopOffer> Offers(int category, NormalShopCatalog catalog, NormalShopPlayerState state,
        bool includeCommonKey = false)
    {
        RequireCategory(category);
        return (category switch
        {
            1 => catalog.GetNormalOffers(),
            2 => state.DailyOffers,
            _ => catalog.GetItemOffers()
        }).Concat(category == 3 && includeCommonKey ? [CommonKeyOffer] : [])
            .Where(offer => offer.IsPublished && offer.PlayerLimit > 0).OrderBy(offer => offer.ShopItemId).ToArray();
    }

    internal static readonly NormalShopOffer CommonKeyOffer = new(RuinCommonKeyShopCatalog.OfferId, 3,
        "通用遗迹钥匙", "每月限购10个", "Item/40020001/itm40020001.png",
        RuinCommonKeyShopCatalog.Price, RuinCommonKeyShopCatalog.ItemId, 1, RuinCommonKeyShopCatalog.MonthlyLimit,
        400, true, 1000);

    private static int Purchased(NormalShopPlayerState state, int id) => id == RuinCommonKeyShopCatalog.OfferId
        ? state.CommonKeyPurchaseCount : state.Purchases.GetValueOrDefault(id)?.PurchaseCount ?? 0;

    internal static string Snapshot(int category, DateOnly date, string? revision,
        IReadOnlyList<NormalShopOffer> offers, NormalShopPlayerState state, int refresh) =>
        JsonSemanticFingerprint.Compute(new JsonObject
        {
            ["category"] = category, ["date"] = date.ToString("yyyy-MM-dd"),
            ["release"] = revision, ["refresh"] = category == 2 ? refresh : 0,
            ["offers"] = JsonSerializer.SerializeToNode(offers),
            ["common_key_month"] = offers.Any(offer => offer.ShopItemId == RuinCommonKeyShopCatalog.OfferId)
                ? state.CommonKeyMonthStart?.ToString("O") : null,
            ["purchases"] = JsonSerializer.SerializeToNode(offers.Select(offer => new
            {
                offer.ShopItemId, Count = Purchased(state, offer.ShopItemId)
            }).ToArray())
        });

    internal static NormalShopBulkQuote Create(int category, DateOnly date, DateTimeOffset now,
        string? revision, NormalShopCatalog catalog, NormalShopPlayerState state, int refresh, PlayerAssetBalances assets,
        bool includeCommonKey = false)
    {
        var offers = Offers(category, catalog, state, includeCommonKey);
        var items = offers.Select(offer => new NormalShopBulkLine(offer.ShopItemId,
            Math.Max(0, offer.PlayerLimit - Purchased(state, offer.ShopItemId))))
            .Where(line => line.PurchaseNum > 0).ToArray();
        var costs = items.Where(line => line.ShopItemId != RuinCommonKeyShopCatalog.OfferId)
            .Select(line => (Line: line, Offer: offers.Single(offer => offer.ShopItemId == line.ShopItemId)))
            .GroupBy(row => (row.Offer.PaymentAssortmentType, row.Offer.PaymentAssetId))
            .Select(group => new NormalShopBulkCost(group.Key.PaymentAssortmentType, group.Key.PaymentAssetId,
                group.Aggregate(0L, (sum, row) => checked(sum + checked(row.Offer.OrdinaryCoinPrice * row.Line.PurchaseNum))),
                Owned(assets, group.Key.PaymentAssortmentType, group.Key.PaymentAssetId)))
            .ToList();
        var keyCost = checked((long)(items.SingleOrDefault(line => line.ShopItemId == RuinCommonKeyShopCatalog.OfferId)?.PurchaseNum ?? 0)
            * RuinCommonKeyShopCatalog.Price);
        if (keyCost > 0)
        {
            // Ordinary offers require free gems. Reserve those before the key's free-first split.
            var reservedFree = costs.Where(cost => cost.AssortmentType == 1002).Sum(cost => cost.Required);
            var free = Math.Min(Math.Max(0, assets.FreeCoin - reservedFree), keyCost);
            var paid = keyCost - free;
            var freeIndex = costs.FindIndex(cost => cost.AssortmentType == 1002 && cost.AssetId == 0);
            if (freeIndex >= 0) costs[freeIndex] = costs[freeIndex] with { Required = checked(costs[freeIndex].Required + free) };
            else if (free > 0) costs.Add(new(1002, 0, free, assets.FreeCoin));
            if (paid > 0) costs.Add(new(PlayerAssetPolicy.PaidPreciousCoinAssortmentType, 0, paid, assets.PaidCoin));
        }
        return new NormalShopBulkQuote(Guid.NewGuid().ToString("N"), category, date, now + QuoteLifetime,
            Snapshot(category, date, revision, offers, state, refresh), items,
            costs.OrderBy(cost => cost.AssortmentType).ThenBy(cost => cost.AssetId).ToArray());
    }

    internal static long Owned(PlayerAssetBalances assets, int type, long id) => type switch
    {
        NormalShopCatalog.OrdinaryCoinAssortmentType => assets.OrdinaryCoin,
        NormalShopCatalog.FreePreciousCoinAssortmentType => assets.FreeCoin,
        PlayerAssetPolicy.PaidPreciousCoinAssortmentType => assets.PaidCoin,
        NormalShopCatalog.ItemAssortmentType => assets.Items.FirstOrDefault(item => item.ItemId == id)?.Amount ?? 0,
        _ => 0
    };

    internal static IReadOnlyList<PlayerAssetMutation> Mutations(NormalShopBulkQuote quote, IReadOnlyList<NormalShopOffer> offers) =>
        quote.Costs.Select(cost => new PlayerAssetMutation(cost.AssortmentType, cost.AssetId, -cost.Required))
            .Concat(quote.Items.Select(line =>
            {
                var offer = offers.Single(offer => offer.ShopItemId == line.ShopItemId);
                return new PlayerAssetMutation(NormalShopCatalog.ItemAssortmentType, offer.RewardItemId, checked(offer.RewardAmount * line.PurchaseNum));
            })).GroupBy(mutation => (mutation.AssortmentType, mutation.AssetId))
            .Select(group => new PlayerAssetMutation(group.Key.AssortmentType, group.Key.AssetId,
                group.Aggregate(0L, (total, mutation) => checked(total + mutation.Delta))))
            .Where(mutation => mutation.Delta != 0).ToArray();

    internal static string BuyFingerprint(NormalShopBulkBuyRequest request) =>
        $"bulk:{request.ShopCategory}:{request.QuoteId}";
    internal static string AssetOperationKey(string requestId) => "normal-shop-bulk:" +
        JsonSemanticFingerprint.Compute(new JsonObject { ["request_id"] = requestId });
}
