using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Endpoints;

public static class ShopEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagShopEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapPost("/shop/bulk_quote",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, ShopFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store, flow.BulkQuoteAsync, loggerFactory));
        group.MapPost("/shop/bulk_buy",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, ShopFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store, flow.BulkBuyAsync, loggerFactory));

        group.MapPost(
            "/shop/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                ShopFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    async (request, ct) =>
                    {
                        var response = await flow.ListAsync(request, ct);
                        if (context.RequestServices.GetService<PostgresPlayerAssetStore>() is not null)
                        for (var mirrorCategory = 1; mirrorCategory <= 8; mirrorCategory++)
                        {
                            if (mirrorCategory is not (1 or 7 or 8)) continue;
                            var wanted = request.Body["shop_categories"] is JsonArray mirrorCategories
                                ? mirrorCategories.Any(value => IsCategory(value, mirrorCategory))
                                : IsCategory(request.Body["shop_category"], mirrorCategory);
                            if (!wanted || mirrorCategory == 8 && !new TubeJadePolicy(
                                    context.RequestServices.GetRequiredService<IConfiguration>()).Available(request.Player!.UserId,
                                    context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow())) continue;
                            var mirrorRequest = request with { Body = new JsonObject { ["shop_category"] = mirrorCategory } };
                            var mirror = await ExecuteRescueAsync(context, mirrorRequest, "permanent_mirror_shop_list", ct);
                            MergeSection(response.Body, mirror, "shop");
                        }
                        if (RequestsExpeditionShop(request.Body, buying: false))
                        {
                            var expedition = await ExecuteRescueAsync(context, request, "expedition_shop_list", ct);
                            MergeSection(response.Body, expedition, "shop");
                        }
                        if (RequestsRescueShop(request.Body, buying: false))
                        {
                            var rescue = await ExecuteRescueAsync(context, request, "rescue_shop_list", ct);
                            MergeSection(response.Body, rescue, "shop");
                            RescueFlowService.ProjectProfile(response.Body, rescue["user_rescue_status"]!.AsObject());
                        }
                        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                        if (RequestsRuinKeys(context, request.Body, buying: false) &&
                            context.RequestServices.GetService<PostgresPlayerAssetStore>() is not null &&
                            context.RequestServices.GetRequiredService<IOptions<GameplayPublicationOptions>>()
                                .Value.AllowsRequest(GameplayMode.Ruin, now))
                        {
                            var keys = await ExecuteRuinKeysAsync(context, request, buying: false, ct);
                            MergeSection(response.Body, keys, "shop");
                            if (keys["user_deposit_amount"] is JsonObject deposit)
                                response.Body["user_deposit_amount"] = deposit.DeepClone();
                            MergeSection(response.Body, keys, "event_shop");
                            var events = response.Body["user_events"] as JsonArray ?? new JsonArray();
                            foreach (var state in keys["user_events"]!.AsArray())
                            {
                                var existing = events.FirstOrDefault(row => row?["event_group_id"]?.ToString() ==
                                    state!["event_group_id"]!.ToString());
                                if (existing is not null) events.Remove(existing);
                                events.Add(state!.DeepClone());
                            }
                            if (response.Body["user_events"] is null) response.Body["user_events"] = events;
                        }
                        await context.RequestServices.GetRequiredService<CharacterShopService>()
                            .AppendAsync(request, response.Body, ct);
                        if (RequestsRuinShards(context, request.Body, buying: false) &&
                            context.RequestServices.GetService<PostgresPlayerAssetStore>() is not null)
                        {
                            var shards = await ExecuteRuinShardsAsync(context, request, false, ct);
                            MergeSection(response.Body, shards, "shop");
                            response.Body["lostflag_ruin_shard_currencies"] = shards["lostflag_ruin_shard_currencies"]!.DeepClone();
                            response.Body["user_items"] = shards["user_items"]!.DeepClone();
                        }
                        return response;
                    },
                    loggerFactory));

        group.MapPost(
            "/shop/daily_shop_update",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                ShopFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.DailyUpdateAsync,
                    loggerFactory));

        group.MapPost(
            "/shop/buy_item",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                ShopFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    async (request, ct) => int.TryParse(request.Body["shop_item_id"]?.ToString(), out var itemId) &&
                        CharacterShopCatalog.IsCharacterOfferId(itemId) &&
                        !IsCategory(request.Body["shop_category"], NormalShopCatalog.MikujiShopCategory)
                        ? await context.RequestServices.GetRequiredService<CharacterShopService>().BuyAsync(request, ct)
                        : itemId is 960010001 or 960070001 or 960080001
                        ? new FlowResponse(await ExecuteRescueAsync(context, request, "permanent_mirror_shop_buy_item", ct), request.Player)
                        : RequestsRuinShards(context, request.Body, buying: true)
                        ? new FlowResponse(await ExecuteRuinShardsAsync(context, request, true, ct), request.Player)
                        : RequestsExpeditionShop(request.Body, buying: true)
                        ? new FlowResponse(await ExecuteRescueAsync(context, request, "expedition_shop_buy_item", ct), request.Player)
                        : RequestsRuinKeys(context, request.Body, buying: true)
                        ? new FlowResponse(await ExecuteRuinKeysAsync(context, request, buying: true, ct), request.Player)
                        : RequestsRescueShop(request.Body, buying: true)
                            ? new FlowResponse(await ExecuteRescueAsync(context, request, "rescue_shop_buy_item", ct), request.Player)
                            : await flow.BuyAsync(request, ct),
                    loggerFactory));

        return endpoints;
    }

    private static void MergeSection(JsonObject target, JsonObject source, string section)
    {
        foreach (var key in new[] { "items", "user_limit_items", "enable_item_ids" })
            foreach (var item in source[section]![key]!.AsArray())
                target[section]![key]!.AsArray().Add(item!.DeepClone());
    }

    private static bool RequestsRuinShards(HttpContext context, JsonObject body, bool buying) => buying
        ? int.TryParse(body["shop_item_id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
            context.RequestServices.GetRequiredService<RuinShardShopCatalog>().Find(id) is not null
        : body["shop_categories"] is JsonArray categories && categories.Any(value =>
            value?.ToString() == RuinShardShopCatalog.Category.ToString(CultureInfo.InvariantCulture));

    private static async Task<JsonObject> ExecuteRuinShardsAsync(HttpContext context, ProtocolRequest request, bool buying, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated:true } player)
            throw new ProtocolException("unauthorized","需要有效的登录会话。");
        var operation = request.OperationId;
        if (buying && request.Body.TryGetPropertyValue("request_id",out var node))
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out operation) || !PlayerOperationIdPolicy.IsValid(operation))
                throw new ProtocolException("operation_id_invalid","交换操作标识无效。");
        }
        var session = new FriendSession(player.UserId,request.Header.AccessToken,request.Header.SessionId,player.DeviceUuid);
        var service = context.RequestServices.GetRequiredService<RuinShardShopService>();
        return buying ? await service.BuyAsync(session,request.Body,operation,ct) : await service.ListAsync(session,ct);
    }

    private static bool RequestsRuinKeys(HttpContext context, JsonObject body, bool buying) => buying
        ? int.TryParse(body["shop_item_id"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) &&
            (context.RequestServices.GetRequiredService<RuinKeyShopCatalog>().Contains(id) || id == RuinCommonKeyShopCatalog.OfferId)
        : body["shop_categories"] is JsonArray categories && categories.Any(node =>
            int.TryParse(node?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var category) &&
            category is RuinKeyShopCatalog.ShopCategory or RuinCommonKeyShopCatalog.Category);

    private static async Task<JsonObject> ExecuteRuinKeysAsync(HttpContext context, ProtocolRequest request,
        bool buying, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
            throw new ProtocolException("unauthorized", "A valid login session is required.");
        var operationId = request.OperationId;
        if (buying && request.Body.TryGetPropertyValue("request_id", out var node))
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out operationId) ||
                !PlayerOperationIdPolicy.IsValid(operationId))
                throw new ProtocolException("operation_id_invalid", "The shop operation ID is invalid.");
        }
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        var service = context.RequestServices.GetRequiredService<RuinKeyShopService>();
        var session = new FriendSession(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid);
        return buying ? await service.BuyAsync(session, request.Body, operationId, now, ct)
            : await service.ListAsync(session, request.Body, now, ct);
    }

    internal static bool RequestsRescueShop(JsonObject body, bool buying) => buying
        ? IsRescueCategory(body["shop_category"])
        : body["shop_categories"] is JsonArray categories && categories.Any(IsRescueCategory);

    internal static bool RequestsExpeditionShop(JsonObject body, bool buying) => buying
        ? IsCategory(body["shop_category"], SpecializedGameplayShopCatalog.ExpeditionCategory)
        : body["shop_categories"] is JsonArray categories && categories.Any(node =>
            IsCategory(node, SpecializedGameplayShopCatalog.ExpeditionCategory));

    private static bool IsRescueCategory(JsonNode? node) => IsCategory(node, SpecializedGameplayShopCatalog.RescuePointCategory);

    private static bool IsCategory(JsonNode? node, int expected) => node is JsonValue value &&
        ((value.TryGetValue<int>(out var category) && category == expected) ||
         value.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out category) &&
         category == expected);

    private static async Task<JsonObject> ExecuteRescueAsync(HttpContext context, ProtocolRequest request,
        string route, CancellationToken ct)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
            throw new ProtocolException("unauthorized", "A valid login session is required.");
        var operationId = request.OperationId;
        if (route.EndsWith("_buy_item", StringComparison.Ordinal) && request.Body.TryGetPropertyValue("request_id", out var node))
        {
            if (node is not JsonValue value || !value.TryGetValue<string>(out operationId) ||
                !PlayerOperationIdPolicy.IsValid(operationId))
                throw new ProtocolException("operation_id_invalid", "The shop operation ID is invalid.");
        }
        var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
        return await context.RequestServices.GetRequiredService<SpecializedGameplayShopService>().ExecuteAsync(
            new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            route, request.Body, operationId, now, ct);
    }
}
