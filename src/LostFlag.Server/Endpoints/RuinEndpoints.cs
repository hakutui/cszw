using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class RuinEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagRuinEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/ruin/top",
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
                        TopAsync(request, store, context.RequestServices.GetService<PostgresSpecializedDeckStore>(),
                            context.RequestServices.GetService<PostgresRuinExplorationStore>(),
                            context.RequestServices.GetRequiredService<EventCompatibilitySnapshotAccessor>(), cancellationToken),
                    loggerFactory,
                    usePublishedRuinClock: true));

        foreach (var route in new[] { "battle_start", "battle_finish", "exploration_start", "exploration_finish", "exploration_get_reward", "use_item" })
            group.MapPost("/ruin/" + route,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                        async (request, ct) =>
                        {
                            if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
                                throw new ProtocolException("unauthorized", "请先登录后操作遗迹。");
                            // exploration_start resumes a battle already won; the publication
                            // deadline must not strand that pending result.
                            if (route == "battle_start")
                                GameplayPublicationGuard.RequireNewAction(context.RequestServices, GameplayMode.Ruin);
                            var ruins = context.RequestServices.GetService<PostgresRuinExplorationStore>()
                                ?? throw new ProtocolException("ruin_unavailable", "遗迹玩法尚未开放。");
                            var body = await ruins.ExecuteAsync(
                                new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
                                route, request.Body, request.OperationId,
                                Clock(context.RequestServices.GetRequiredService<EventCompatibilitySnapshotAccessor>()), ct);
                            return new FlowResponse(body, player);
                        }, loggerFactory, usePublishedRuinClock: true));

        return endpoints;
    }

    private static async Task<FlowResponse> TopAsync(
        ProtocolRequest request,
        IPlayerStore store,
        PostgresSpecializedDeckStore? decks,
        PostgresRuinExplorationStore? ruins,
        EventCompatibilitySnapshotAccessor clock,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "请先登录后查看遗迹。");
        }

        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 0)
        {
            throw new ProtocolException(
                "invalid_ruin_top_body",
                "遗迹目录请求格式不正确，请重新进入。");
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
                "登录已失效，请重新登录。");
        }

        var savedDecks = decks is null ? null : await decks.ReadAsync(player.UserId, cancellationToken);
        if (ruins is not null)
        {
            var body = await ruins.ExecuteAsync(new(player.UserId, request.Header.AccessToken,
                request.Header.SessionId, player.DeviceUuid), "top", request.Body, null, Clock(clock), cancellationToken);
            body["user_ruin_decks"] = savedDecks is null ? new JsonArray() : RuinDeckFlowService.BuildGroups(savedDecks.RuinDecks);
            return new FlowResponse(body, player);
        }
        // Deck edits are durable; exploration/battle publication is a separate work slice.
        return new FlowResponse(
            new JsonObject
            {
                ["ruins"] = new JsonArray(),
                ["user_ruin_status"] = new JsonObject
                {
                    ["total_ruin_point"] = "0",
                    ["ruin_point"] = "0"
                },
                ["running_user_ruins"] = new JsonArray(),
                ["user_ruin_decks"] = savedDecks is null ? new JsonArray()
                    : RuinDeckFlowService.BuildGroups(savedDecks.RuinDecks),
                ["max_user_ruin_levels"] = new JsonArray(),
                ["is_battle_finished"] = "0",
                ["battle_finished_ruin_id"] = "0",
                ["battle_finished_ruin_level"] = "0",
                ["battle_finished_deck"] = new JsonArray(),
                ["finished_ruin_ids"] = new JsonArray(),
                ["user_rescue_requests"] = new JsonArray()
            },
            player);
    }

    private static DateTimeOffset Clock(EventCompatibilitySnapshotAccessor accessor) => accessor.Current?.ServerTime
        ?? throw new InvalidOperationException("Ruin operations require the authenticated protocol clock.");
}
