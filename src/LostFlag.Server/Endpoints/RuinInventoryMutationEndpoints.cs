using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

/// <summary>
/// The seven routes that let a player spend what the ruins granted them: opening a treasure, the
/// four synonym slot operations, and activating or upgrading an artifact module.
/// </summary>
/// <remarks>
/// Five of these used to answer from <see cref="CompatibilityBoundaryEndpoints"/> and the two
/// artifact routes were never mapped at all, so the client got a transport 404 for them.
/// </remarks>
public static class RuinInventoryMutationEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagRuinInventoryMutationEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        foreach (var (path, route) in PostgresRuinInventoryMutationStore.Routes)
        {
            group.MapPost(
                path,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        async (request, ct) =>
                        {
                            if (!request.IsEncrypted || request.Player is not { IsCreated: true } player)
                            {
                                throw new ProtocolException("unauthorized", "请先登录后操作。");
                            }

                            var inventory = context.RequestServices
                                    .GetService<PostgresRuinInventoryMutationStore>()
                                ?? throw new ProtocolException("ruin_unavailable", "遗迹玩法尚未开放。");
                            var body = await inventory.ExecuteAsync(
                                new(player.UserId, request.Header.AccessToken, request.Header.SessionId,
                                    player.DeviceUuid),
                                player,
                                route,
                                request.Body,
                                request.OperationId,
                                Clock(context.RequestServices
                                    .GetRequiredService<EventCompatibilitySnapshotAccessor>()),
                                ct);
                            return new FlowResponse(body, player);
                        },
                        loggerFactory,
                        usePublishedRuinClock: true));
        }

        return endpoints;
    }

    private static DateTimeOffset Clock(EventCompatibilitySnapshotAccessor accessor) =>
        accessor.Current?.ServerTime
        ?? throw new InvalidOperationException("Inventory operations require the authenticated protocol clock.");
}
