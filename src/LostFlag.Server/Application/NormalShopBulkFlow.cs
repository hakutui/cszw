using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Application;

public sealed partial class ShopFlowService
{
    public async Task<FlowResponse> BulkQuoteAsync(ProtocolRequest request, CancellationToken ct)
    {
        var player = await RequireAuthorizedSessionAsync(request, ct);
        var category = RequireBulkCategory(request.Body);
        var binding = RequireShopContentBinding();
        var now = utcNow();
        var quote = await normalShopStore.QuoteAsync(player.UserId, category,
            ShopBusinessCalendar.GetBusinessDate(now), now, binding.Release?.RevisionId.ToString("D"),
            GetNormalShopCatalog(binding), ct, IncludeCommonKey(category, now));
        return new FlowResponse(new JsonObject
        {
            ["quote_id"] = quote.QuoteId, ["shop_category"] = quote.ShopCategory,
            ["expires_at"] = quote.ExpiresAtUtc.ToUnixTimeSeconds(), ["can_purchase"] = quote.CanPurchase,
            ["items"] = new JsonArray(quote.Items.Select(line => (JsonNode?)new JsonObject
            { ["shop_item_id"] = line.ShopItemId, ["purchase_num"] = line.PurchaseNum }).ToArray()),
            ["costs"] = new JsonArray(quote.Costs.Select(cost => (JsonNode?)new JsonObject
            {
                ["assortment_type"] = cost.AssortmentType, ["asset_id"] = cost.AssetId,
                ["required"] = cost.Required, ["owned"] = cost.Owned
            }).ToArray())
        }, player);
    }

    public async Task<FlowResponse> BulkBuyAsync(ProtocolRequest request, CancellationToken ct)
    {
        var player = await RequireAuthorizedSessionAsync(request, ct);
        var category = RequireBulkCategory(request.Body);
        var quoteId = BatchOperationRequest.RequireId(request.Body, "quote_id");
        if (!Guid.TryParseExact(quoteId, "N", out _))
            throw new ProtocolException("normal_shop_bulk_requote_required", "报价已失效，请重新确认。");
        var requestId = BatchOperationRequest.RequireId(request.Body, "request_id");
        var binding = RequireShopContentBinding();
        var catalog = GetNormalShopCatalog(binding);
        var now = utcNow();
        var date = ShopBusinessCalendar.GetBusinessDate(now);
        var stamina = await staminaReader.GetStaminaAsync(player.UserId, ct);
        var state = await normalShopStore.GetStateAsync(player.UserId, date, catalog, ct);
        var includeCommonKey = IncludeCommonKey(category, now);
        var offers = NormalShopBulkPolicy.Offers(category, catalog, state, includeCommonKey);
        var result = await normalShopStore.BuyBulkAsync(new NormalShopBulkBuyRequest(player.UserId, category,
            quoteId, requestId, date, now, binding.Release?.RevisionId.ToString("D"))
            { IncludeCommonKey = includeCommonKey, UtcNow = utcNow,
                CommonKeyAvailability = at => IncludeCommonKey(category, at) }, catalog, (lines, after) =>
        {
            var response = BuildNormalPurchaseResponse(offers.Single(offer => offer.ShopItemId == lines[0].ShopItemId), date, now);
            if (lines[0].ShopItemId == RuinCommonKeyShopCatalog.OfferId)
                response["shop_item"] = RuinCommonKeyShopCatalog.Item();
            AddPurchaseAssets(response, player, after, stamina);
            response["purchased_items"] = new JsonArray(lines.Select(line => (JsonNode?)new JsonObject
            { ["shop_item_id"] = line.ShopItemId, ["purchase_num"] = line.PurchaseNum }).ToArray());
            response["rewards"] = new JsonArray(lines.Select(line =>
            {
                var offer = offers.Single(offer => offer.ShopItemId == line.ShopItemId);
                return (JsonNode?)new JsonObject
                {
                    ["any_type"] = NormalShopCatalog.ItemAssortmentType.ToString(),
                    ["any_id"] = offer.RewardItemId.ToString(),
                    ["any_num"] = checked(offer.RewardAmount * line.PurchaseNum).ToString()
                };
            }).ToArray());
            return SerializePurchaseSnapshot(response);
        }, ct);
        if (result.ErrorCode is { } error)
            throw new ProtocolException(error, error switch
            {
                "normal_shop_bulk_insufficient_balance" => "余额不足，请确认各项货币。",
                "normal_shop_bulk_requote_required" => "商店库存或报价已变化，请重新确认。",
                "normal_shop_bulk_empty" => "暂无可购买的限购商品。",
                _ => "操作编号已使用或购买正在处理中。"
            });
        var body = ParseStoredShopResponse(result.ResponseJson, player, stamina);
        var fresh = await normalShopStore.GetStateAsync(player.UserId, date, catalog, ct);
        body["shop"] = category == 2 ? EmptyShopSection() : BuildNormalShopSection(
            category == 1 ? catalog.GetNormalOffers() : catalog.GetItemOffers(), fresh.Purchases);
        body["daily_shop"] = category == 2 ? BuildDailyShopSection(fresh.DailyOffers, fresh.Purchases, date) : EmptyShopSection();
        if (includeCommonKey)
        {
            var count = await normalShopStore.CommonKeyPurchaseCountAsync(player.UserId, now, ct);
            var shop = body["shop"]!.AsObject();
            shop["items"]!.AsArray().Add(RuinCommonKeyShopCatalog.Item(count));
            shop["user_limit_items"]!.AsArray().Add(RuinCommonKeyShopCatalog.Limit(count));
            if (count < RuinCommonKeyShopCatalog.MonthlyLimit)
                shop["enable_item_ids"]!.AsArray().Add(RuinCommonKeyShopCatalog.OfferId.ToString());
            body["user_limit_items"] = new JsonArray(RuinCommonKeyShopCatalog.Limit(count));
            if (body["shop_item"]?["id"]?.ToString() == RuinCommonKeyShopCatalog.OfferId.ToString())
                body["shop_item"] = RuinCommonKeyShopCatalog.Item(count);
        }
        return new FlowResponse(body, player);
    }

    private bool IncludeCommonKey(int category, DateTimeOffset now) => category == 3 && hasPostgresAssets &&
        gameplayPublication.Value.AllowsRequest(GameplayMode.Ruin, now) && now < RuinExplorationClock.PermanentEnd;

    private static int RequireBulkCategory(JsonObject body)
    {
        if (!TryReadInt(body, "shop_category", out var category))
            throw new ProtocolException("normal_shop_bulk_category_invalid", "商店分类无效。");
        NormalShopBulkPolicy.RequireCategory(category);
        return category;
    }
}
