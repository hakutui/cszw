using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class SynonymEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagSynonymEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/synonym/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                IPlayerAssetReader assetReader,
                CompatibilityClock clock,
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
                        clock,
                        cancellationToken),
                    loggerFactory));

        return endpoints;
    }

    private static async Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        IPlayerStore store,
        IPlayerAssetReader assetReader,
        PostgresRuinInventoryStore? inventory,
        CompatibilityClock clock,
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
                "invalid_synonym_list_body",
                "The synonym list request body must be empty.");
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
                "The synonym list request session is not valid.");
        }

        var assets = await assetReader.GetAssetsAsync(player.UserId, cancellationToken);
        var state = inventory is null
            ? PlayerRuinInventoryState.Empty
            : await inventory.ReadAsync(player.UserId, cancellationToken);

        return new FlowResponse(
            new JsonObject
            {
                ["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(
                    assets,
                    state,
                    clock.Now)
            },
            player);
    }
}
