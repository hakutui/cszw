using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class ArtifactEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagArtifactEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/artifact/module_list",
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
                        context.RequestServices.GetService<PostgresRuinInventoryMutationStore>(),
                        context.RequestServices.GetRequiredService<EventCompatibilitySnapshotAccessor>(),
                        cancellationToken),
                    loggerFactory,
                    usePublishedRuinClock: true));

        return endpoints;
    }

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        IPlayerAssetReader assetReader,
        PostgresRuinInventoryStore? inventory,
        PostgresRuinInventoryMutationStore? mutations,
        EventCompatibilitySnapshotAccessor clock,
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
                "invalid_artifact_module_list_body",
                "The artifact module list request body must be empty.");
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
                "The artifact module list request session is not valid.");
        }

        if (mutations is not null && player.IsCreated)
        {
            var body = await mutations.ExecuteAsync(
                new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid),
                player, "artifact_module_list", request.Body, request.OperationId,
                clock.Current?.ServerTime ?? throw new InvalidOperationException("Artifact reconciliation requires protocol time."),
                cancellationToken);
            return new FlowResponse(body, player);
        }
        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        var state = inventory is null
            ? PlayerRuinInventoryState.Empty
            : await inventory.ReadAsync(player.UserId, cancellationToken);

        // auto_sold_info and auto_upgrade_info report what the server disposed of on the player's
        // behalf while they were away, and user_expired_artifact_module_ids the ones that timed
        // out. None of that applies here; the owned modules travel in the common
        // user_artifact_modules field.
        return new FlowResponse(
            new JsonObject
            {
                ["auto_sold_info"] = new JsonObject
                {
                    ["sold_artifact_modules"] = new JsonArray(),
                    ["sold_amounts"] = new JsonArray()
                },
                ["auto_upgrade_info"] = new JsonArray(),
                ["user_expired_artifact_module_ids"] = new JsonArray(),
                ["user_artifact_modules"] =
                    RuinInventoryProtocolProjection.BuildUserArtifactModules(assets, state)
            },
            player);
    }
}
