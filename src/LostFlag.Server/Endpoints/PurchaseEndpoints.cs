using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class PurchaseEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagPurchaseEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/purchase/list",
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
                    (request, cancellationToken) => ListAsync(
                        request,
                        cancellationToken),
                    loggerFactory));

        return endpoints;
    }

    private static Task<FlowResponse> ListAsync(
        ProtocolRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Player is null ||
            string.IsNullOrWhiteSpace(request.Header.SessionId) ||
            !string.Equals(
                request.Header.SessionId,
                request.Player.SessionId,
                StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "unauthorized",
                "A valid login session is required.");
        }

        var items = new JsonArray();

        return Task.FromResult(new FlowResponse(
            new JsonObject
            {
                ["purchase"] = new JsonObject
                {
                    ["items"] = items,
                    ["user_limit_items"] = new JsonArray(),
                    ["enable_item_ids"] = new JsonArray()
                }
            },
            request.Player));
    }
}
