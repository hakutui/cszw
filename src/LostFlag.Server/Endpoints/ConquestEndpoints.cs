using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class ConquestEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagConquestEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var routes = new[]
        {
            ("conquest/conquest_request_list", "conquest_request_list"),
            ("conquest/temporary_order_request", "temporary_order_request"),
            ("conquest/cancel_temporary_order_request", "cancel_temporary_order_request"),
            ("conquest/conquest_orders_received", "conquest_orders_received"),
            ("conquest/conquest_finish", "conquest_finish"),
            ("conquest/give_medal", "give_medal"),
            ("conquest/auto_word", "auto_word")
        };
        foreach (var (path, route) in routes)
        {
            endpoints.MapPost(prefix + "/" + path,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store,
                    ConquestFlowService flow, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        async (request, ct) =>
                        {
                            if (!request.IsEncrypted || request.Player is not { IsCreated: true } player ||
                                string.IsNullOrWhiteSpace(request.Header.SessionId))
                                throw new ProtocolException("unauthorized", "请先登录后操作采配代行。");
                            // The native conquest directory is not recovered. Keep
                            // every mutating callback fail-closed; the empty list
                            // endpoint remains a compatibility read for older clients.
                            if (route is not "conquest_request_list" and not "conquest_orders_received" and not "auto_word")
                                GameplayPublicationGuard.RequireNewAction(context.RequestServices, GameplayMode.Conquest);
                            if (route == "conquest_orders_received" && request.Body.Count != 0)
                                GameplayPublicationGuard.RequireNewAction(context.RequestServices, GameplayMode.Conquest);
                            player = await store.GetAuthorizedAsync(
                                player.UserId, request.Header.AccessToken, request.Header.SessionId,
                                requireSessionId: true, ct)
                                ?? throw new ProtocolException("unauthorized", "采配代行请求会话已失效。");
                            var now = context.RequestServices
                                .GetRequiredService<EventCompatibilitySnapshotAccessor>()
                                .Current?.ServerTime ?? DateTimeOffset.UtcNow;
                            var body = await flow.ExecuteAsync(
                                new FriendSession(player.UserId, request.Header.AccessToken,
                                    request.Header.SessionId, player.DeviceUuid),
                                route,
                                request.Body,
                                request.OperationId,
                                now,
                                ct);
                            return new FlowResponse(body, player);
                        },
                        loggerFactory));
        }
        return endpoints;
    }
}
