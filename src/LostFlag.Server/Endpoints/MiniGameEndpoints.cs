using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class MiniGameEndpoints
{
    /// <summary>
    /// WebApiHelper.Koikoi* — note the路由 has no separator between "minigame"
    /// and "koikoi"; the literals are attested in the client string table.
    /// </summary>
    private static readonly string[] KoiKoiRoutes =
    [
        "top", "setting", "start", "finish", "fixed_win_skip", "checkpoint", "retire"
    ];

    /// <summary>
    /// WebApiHelper.MiniGameShop* — the 木札 counter. These sit under "/minigame/"
    /// rather than "/minigamekoikoi/" but are served by the same store, because
    /// the shelf is priced in minigame point and pays out Koi-Koi customisation.
    /// </summary>
    private static readonly string[] MiniGameShopRoutes = ["shop_list", "shop_buy_item"];

    public static IEndpointRouteBuilder MapLostFlagMiniGameEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        foreach (var (path, route) in KoiKoiRoutes.Select(route => ("/minigamekoikoi/" + route, route))
            .Concat(MiniGameShopRoutes.Select(route => ("/minigame/" + route, route))))
        {
            var koikoiRoute = route;
            group.MapPost(
                path,
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        (request, cancellationToken) => KoiKoiAsync(
                            request,
                            store,
                            koikoiRoute,
                            context.RequestServices.GetService<PostgresKoikoiStore>(),
                            context.RequestServices.GetService<EventCompatibilitySnapshotAccessor>(),
                            cancellationToken),
                        loggerFactory));
        }

        return endpoints;
    }

    private static async Task<FlowResponse> KoiKoiAsync(
        ProtocolRequest request,
        IPlayerStore store,
        string route,
        PostgresKoikoiStore? koikoi,
        EventCompatibilitySnapshotAccessor? clock,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(request, store, cancellationToken);
        switch (route)
        {
            case "setting":
                RequireKoiKoiSettingBody(request.Body);
                break;
            case "retire":
                RequireEmptyBody(
                    request.Body,
                    "invalid_minigame_koikoi_retire_body",
                    "The Koi-Koi retire request body must be empty.");
                break;
            case "shop_list":
                RequireMiniGameShopListBody(request.Body);
                break;
            case "shop_buy_item":
                if (!ProtocolBodyGuard.HasValidHanafudaType(request.Body))
                    throw new ProtocolException("invalid_koikoi_request", "花札参数格式不正确，请重新进入。");
                break;
        }

        if (koikoi is null || clock is null)
        {
            // Without durable storage the mini-game cannot deal a hand, hold a
            // point balance or record a purchase. The read-only routes keep their
            // native empty acknowledgement; the ones that move state refuse
            // rather than lie. An empty shelf is the shop's empty acknowledgement.
            if (route is "top" or "setting" or "retire")
                return new FlowResponse(new JsonObject(), player);
            if (route is "shop_list")
            {
                return new FlowResponse(
                    new JsonObject
                    {
                        ["shop"] = EmptyShopSection(),
                        ["daily_shop"] = EmptyShopSection(),
                        ["event_shop"] = EmptyShopSection()
                    },
                    player);
            }

            throw new ProtocolException("koikoi_unavailable", "花札玩法尚未开放。");
        }

        var body = await koikoi.ExecuteAsync(
            new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
            route,
            request.Body,
            request.OperationId,
            Clock(clock),
            cancellationToken);
        return new FlowResponse(body, player);
    }

    private static DateTimeOffset Clock(EventCompatibilitySnapshotAccessor accessor) =>
        accessor.Current?.ServerTime
        ?? throw new InvalidOperationException("Koi-Koi operations require the authenticated protocol clock.");

    private static async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var player = await store.GetAuthorizedAsync(
            request.Player.UserId,
            request.Header.AccessToken,
            request.Header.SessionId,
            requireSessionId: true,
            cancellationToken);
        if (player is null)
        {
            throw new ProtocolException(
                "unauthorized",
                "The mini-game request session is not valid.");
        }

        return player;
    }

    private static void RequireEmptyBody(
        JsonObject body,
        string code,
        string message)
    {
        if (ProtocolBodyGuard.DomainKeyCount(body) != 0)
        {
            throw new ProtocolException(code, message);
        }
    }

    private static void RequireMiniGameShopListBody(JsonObject body)
    {
        if (!ProtocolBodyGuard.HasValidHanafudaType(body) ||
            ProtocolBodyGuard.HasUnexpectedKey(body, key => key == "minigame_type"))
        {
            throw new ProtocolException(
                "invalid_minigame_shop_list_body",
                "The mini-game shop list request body may only contain minigame_type 1.");
        }
    }

    private static void RequireKoiKoiSettingBody(JsonObject body)
    {
        // WebApiHelper.KoikoiSetting serializes its bool argument as the strings "0"/"1".
        if (ProtocolBodyGuard.DomainKeyCount(body) != 2 ||
            body["item_ids"] is not JsonArray itemIds ||
            body["is_bgm_change"] is not JsonValue bgmChange ||
            !(bgmChange.TryGetValue<bool>(out _) ||
              bgmChange.TryGetValue<string>(out var nativeFlag) && nativeFlag is "0" or "1"))
        {
            throw new ProtocolException(
                "invalid_minigame_koikoi_setting_body",
                "The Koi-Koi setting body must contain item_ids and is_bgm_change.");
        }

        if (itemIds.Any(itemId => itemId is not JsonValue itemValue ||
                                   !itemValue.TryGetValue<int>(out _)))
        {
            throw new ProtocolException(
                "invalid_minigame_koikoi_setting_body",
                "Koi-Koi item_ids must contain only integers.");
        }
    }

    private static JsonObject EmptyShopSection() =>
        new()
        {
            ["items"] = new JsonArray(),
            ["user_limit_items"] = new JsonArray(),
            ["enable_item_ids"] = new JsonArray()
        };
}
