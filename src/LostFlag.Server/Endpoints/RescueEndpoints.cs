using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class RescueEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagRescueEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var routes = new[]
        {
            ("rescue/request_list", "request_list"),
            ("rescue/acceptable_request_list", "acceptable_request_list"),
            ("rescue/search_request", "search_request"),
            ("rescue/post_request", "post_request"),
            ("rescue/sos", "sos"),
            ("rescue/accept", "accept"),
            ("rescue/accepted_request_detail", "accepted_request_detail"),
            ("rescue/mercenary_list_for_accept", "mercenary_list_for_accept"),
            ("rescue/request_result_list", "request_result_list"),
            ("rescue/requested_request_detail", "requested_request_detail"),
            ("rescue/cancel_request", "cancel_request"),
            ("rescue/cancel_accept", "cancel_accept"),
            ("rescue/battle_start", "battle_start"),
            ("rescue/battle_start_ongoing", "battle_start_ongoing"),
            ("rescue/battle_finish", "battle_finish"),
            ("rescue/battle_finish_ongoing", "battle_finish_ongoing"),
            ("rescue/battle_retire", "battle_retire"),
            ("rescue/commit_rescue_result", "commit_rescue_result"),
            ("rescue/save_decks", "save_decks"),
            ("rescue/save_raid_kaleidoscope", "save_raid_kaleidoscope")
        };

        foreach (var (path, route) in routes)
        {
            endpoints.MapPost(prefix + "/" + path,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store,
                    RescueFlowService flow, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        async (request, ct) =>
                        {
                            if (!request.IsEncrypted || request.Player is not { IsCreated: true } player ||
                                string.IsNullOrWhiteSpace(request.Header.SessionId))
                                throw new ProtocolException("unauthorized", "请先登录后操作救援。");
                            if (context.RequestServices.GetRequiredService<IConfiguration>().GetValue("NpcRescue:Enabled", false) &&
                                !Client195PatchCompatibility.SupportsNpc(request))
                                throw new ProtocolException("npc_rescue_patch_required", "采配委托已更新，请完全退出游戏后重新打开获取补丁。");
                            // An accepted request may still need its battle and settlement
                            // after publication ends. Only new requests/accepts are gated.
                            if (route is "post_request" or "accept")
                                GameplayPublicationGuard.RequireNewAction(context.RequestServices, GameplayMode.Rescue);
                            player = await store.GetAuthorizedAsync(
                                player.UserId, request.Header.AccessToken, request.Header.SessionId,
                                requireSessionId: true, ct)
                                ?? throw new ProtocolException("unauthorized", "救援请求会话已失效。");
                            var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                            // RequestJson adds user_id/uuid to every native body.
                            // Validate them against the session, then let the flow
                            // validate only the route's business fields.
                            FriendFlowService.ValidateBody(request.Body, player,
                                request.Body.Select(property => property.Key).ToArray(), "invalid_rescue_session_body");
                            var requestBody = request.Body.DeepClone().AsObject();
                            requestBody.Remove("user_id");
                            requestBody.Remove("uuid");
                            var body = await flow.ExecuteAsync(
                                new FriendSession(player.UserId, request.Header.AccessToken,
                                    request.Header.SessionId, player.DeviceUuid),
                                route,
                                requestBody,
                                request.OperationId,
                                now,
                                ct,
                                supportsRuinRescue: Client195PatchCompatibility.SupportsRuinRescue(request));
                            return new FlowResponse(body, player);
                        },
                        loggerFactory));
        }

        return endpoints;
    }
}
