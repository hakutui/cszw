using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static partial class TreasureEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagTreasureEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/treasure/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IPlayerAssetReader assetReader,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    (request, cancellationToken) => ListAsync(
                        request,
                        store,
                        assetReader,
                        context.RequestServices.GetService<PostgresRuinInventoryStore>(),
                        cancellationToken),
                    loggerFactory));

        MapBulk(group);
        return endpoints;
    }

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        IPlayerAssetReader assetReader,
        PostgresRuinInventoryStore? inventory,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null || string.IsNullOrWhiteSpace(request.Header.SessionId))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        if (ProtocolBodyGuard.DomainKeyCount(request.Body) != 0)
        {
            throw new ProtocolException(
                "invalid_treasure_list_body",
                "The treasure list request body must be empty.");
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
                "The treasure list request session is not valid.");
        }

        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        var state = inventory is null
            ? PlayerRuinInventoryState.Empty
            : await inventory.ReadAsync(player.UserId, cancellationToken);

        // expired_user_treasures stays empty: the client's TreasureListResponseData only carries
        // treasures that ran out of time, while the owned stock travels in the common
        // user_treasures field.
        return new FlowResponse(
            new JsonObject
            {
                ["expired_user_treasures"] = new JsonArray(),
                // The native client merges entries by ID; omission does not clear stale stock.
                ["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(assets, state.Treasures.Keys)
            },
            player);
    }
}
