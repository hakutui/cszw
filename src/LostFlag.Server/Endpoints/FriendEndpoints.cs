using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace LostFlag.Server.Endpoints;

public static class FriendEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagFriendEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/friend/nice",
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
                    (request, cancellationToken) =>
                        PersistentNiceMutationAsync(
                            context.RequestServices,
                            flow => flow.SendAsync(request, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/nice_history_list",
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
                    (request, cancellationToken) =>
                        PersistentNiceHistoryOrFallbackAsync(
                            context.RequestServices,
                            flow => flow.HistoryAsync(request, cancellationToken),
                            () => ListAsync(request, store, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_list",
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
                    (request, cancellationToken) =>
                        PersistentOrFallbackAsync(
                            context.RequestServices,
                            flow => flow.ListAsync(request, cancellationToken),
                            () => FriendListAsync(request, store, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_recommended_list",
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
                    (request, cancellationToken) =>
                        PersistentOrFallbackAsync(
                            context.RequestServices,
                            flow => flow.RecommendedAsync(request, cancellationToken),
                            () => FriendRecommendedListAsync(request, store, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_search",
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
                    (request, cancellationToken) =>
                        PersistentOrFallbackAsync(
                            context.RequestServices,
                            flow => flow.SearchAsync(request, cancellationToken),
                            () => SearchAsync(request, store, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_apply",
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
                    (request, cancellationToken) =>
                        PersistentMutationAsync(
                            context.RequestServices,
                            flow => flow.ApplyAsync(request, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_approval",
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
                    (request, cancellationToken) =>
                        PersistentMutationAsync(
                            context.RequestServices,
                            flow => flow.ApprovalAsync(request, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_release",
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
                    (request, cancellationToken) =>
                        PersistentMutationAsync(
                            context.RequestServices,
                            flow => flow.ReleaseAsync(request, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_blacklist",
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
                    (request, cancellationToken) =>
                        PersistentMutationAsync(
                            context.RequestServices,
                            flow => flow.BlacklistAsync(request, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/friend_config",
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
                    (request, cancellationToken) =>
                        PersistentMutationAsync(
                            context.RequestServices,
                            flow => flow.ConfigureAsync(request, cancellationToken)),
                    loggerFactory));

        group.MapPost(
            "/friend/mercenary_list",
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
                    (request, cancellationToken) =>
                        context.RequestServices.GetService<MercenaryDirectoryFlowService>() is { } flow
                            ? flow.ListAsync(request, cancellationToken)
                            : FriendMercenaryListAsync(request, store, cancellationToken),
                    loggerFactory));

        return endpoints;
    }

    private static Task<FlowResponse> PersistentOrFallbackAsync(
        IServiceProvider services,
        Func<FriendFlowService, Task<FlowResponse>> persistent,
        Func<Task<FlowResponse>> fallback) =>
        services.GetService<FriendFlowService>() is { } flow
            ? persistent(flow)
            : fallback();

    private static Task<FlowResponse> PersistentMutationAsync(
        IServiceProvider services,
        Func<FriendFlowService, Task<FlowResponse>> persistent) =>
        services.GetService<FriendFlowService>() is { } flow
            ? persistent(flow)
            : Task.FromException<FlowResponse>(
                new ProtocolException("friend_service_unavailable", "好友服务暂不可用。"));

    private static Task<FlowResponse> PersistentNiceHistoryOrFallbackAsync(
        IServiceProvider services,
        Func<FriendNiceFlowService, Task<FlowResponse>> persistent,
        Func<Task<FlowResponse>> fallback) =>
        services.GetService<FriendNiceFlowService>() is { } flow
            ? persistent(flow)
            : fallback();

    private static Task<FlowResponse> PersistentNiceMutationAsync(
        IServiceProvider services,
        Func<FriendNiceFlowService, Task<FlowResponse>> persistent) =>
        services.GetService<FriendNiceFlowService>() is { } flow
            ? persistent(flow)
            : Task.FromException<FlowResponse>(
                new ProtocolException("friend_nice_service_unavailable", "好友点赞服务暂不可用。"));

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        // The local compatibility server does not restore friend relationships,
        // nice history, or friend-request counters. Re-check the exact session
        // even when a diagnostic process globally relaxes session validation.
        var authorizedPlayer = await RequireAuthorizedSessionAsync(
            request,
            store,
            "friend history",
            cancellationToken);

        // GoodHistoryResponseData contains three non-null fields. Zero-valued
        // strings and an empty collection are the evidence-bounded local
        // projection; no friend ownership or social activity is fabricated.
        return new FlowResponse(
            new JsonObject
            {
                ["nice_num"] = "0",
                ["user_nice_history_list"] = new JsonArray(),
                ["user_friend_info"] = new JsonObject
                {
                    ["friend_num"] = "0",
                    ["friend_request_num"] = "0"
                }
            },
            authorizedPlayer);
    }

    private static async Task<FlowResponse> FriendListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(
            request,
            store,
            "friend list",
            cancellationToken);
        RequireCompatibleBody(
            request.Body,
            player,
            "invalid_friend_list_body");

        return new FlowResponse(
            new JsonObject
            {
                ["friend"] = new JsonArray(),
                ["request"] = new JsonArray(),
                ["requested"] = new JsonArray(),
                ["blacklist"] = new JsonArray()
            },
            player);
    }

    private static async Task<FlowResponse> FriendRecommendedListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(
            request,
            store,
            "friend recommendation",
            cancellationToken);
        RequireCompatibleBody(
            request.Body,
            player,
            "invalid_friend_recommended_list_body");

        return new FlowResponse(
            new JsonObject { ["friend_recommended_list"] = new JsonArray() },
            player);
    }

    private static async Task<FlowResponse> SearchAsync(
        ProtocolRequest request,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(
            request,
            store,
            "friend search",
            cancellationToken);

        RequireCompatibleBody(
            request.Body,
            player,
            "invalid_friend_search_body",
            "friend_code");

        if (request.Body["friend_code"] is not JsonValue friendCodeValue ||
            !friendCodeValue.TryGetValue<string>(out var friendCode) ||
            string.IsNullOrWhiteSpace(friendCode))
        {
            throw new ProtocolException(
                "invalid_friend_search_body",
                "好友搜索请求必须包含一个非空的 friend_code。");
        }

        // FriendSearchResponseData contains one nullable friend_data field.
        // Native FriendView/FriendController explicitly consume a successful
        // response with friend_data == null as the normal "no result" state:
        // the page clears its current result and shows the search-empty message.
        // Do not fabricate another player's profile or turn this into an error
        // callback; the null projection keeps the social page enterable without
        // creating or reading social state.
        return new FlowResponse(
            new JsonObject { ["friend_data"] = null },
            player);
    }

    private static async Task<FlowResponse> FriendMercenaryListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        var player = await RequireAuthorizedSessionAsync(
            request,
            store,
            "friend mercenary list",
            cancellationToken);
        RequireCompatibleBody(
            request.Body,
            player,
            "invalid_friend_mercenary_list_body");

        return new FlowResponse(
            new JsonObject
            {
                ["friend_datas"] = new JsonArray(),
                ["user_mercenary_use_infos"] = new JsonArray(),
                ["expedition_use_mercenaries"] = new JsonArray()
            },
            player);
    }

    private static async Task<PlayerRecord> RequireAuthorizedSessionAsync(
        ProtocolRequest request,
        IPlayerStore store,
        string requestName,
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
        return player ?? throw new ProtocolException(
            "unauthorized",
            $"The {requestName} request session is not valid.");
    }

    private static void RequireCompatibleBody(
        JsonObject body,
        PlayerRecord authorizedPlayer,
        string errorCode,
        params string[] domainKeys)
    {
        if (body.Any(property =>
                property.Key is not "uuid" and not "user_id" &&
                !domainKeys.Contains(property.Key, StringComparer.Ordinal)))
        {
            throw InvalidFriendBody(errorCode);
        }

        var hasUuid = body.TryGetPropertyValue("uuid", out var uuidNode);
        var hasUserId = body.TryGetPropertyValue("user_id", out var userIdNode);
        if (hasUserId && !hasUuid)
        {
            throw InvalidFriendBody(errorCode);
        }

        if (hasUuid &&
            (uuidNode is not JsonValue uuidValue ||
             !uuidValue.TryGetValue<string>(out var uuid) ||
             string.IsNullOrWhiteSpace(uuid) ||
             !string.Equals(uuid, authorizedPlayer.DeviceUuid, StringComparison.Ordinal)))
        {
            throw InvalidFriendBody(errorCode);
        }

        if (hasUserId &&
            (userIdNode is not JsonValue userIdValue ||
             !TryReadPositiveInt32(userIdValue, out var userId) ||
             userId != authorizedPlayer.UserId))
        {
            throw InvalidFriendBody(errorCode);
        }
    }

    private static bool TryReadPositiveInt32(JsonValue value, out int result)
    {
        if (value.TryGetValue<int>(out result))
        {
            return result > 0;
        }

        if (value.TryGetValue<string>(out var text) &&
            int.TryParse(
                text,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out result))
        {
            return result > 0;
        }

        result = default;
        return false;
    }

    private static ProtocolException InvalidFriendBody(string errorCode) =>
        new(errorCode, "好友请求正文中的身份信息无效。");
}
