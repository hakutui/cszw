using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class ItemEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagItemEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/item/sale",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                ItemFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.SellAsync,
                    loggerFactory));

        group.MapPost(
            "/item/exchange",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                ItemFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ExchangeAsync,
                    loggerFactory));

        foreach (var action in new[] { "preview", "confirm", "status" })
        {
            group.MapPost("/item/exchange_all/" + action,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store, ItemFlowService flow, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                        action switch
                        {
                            "preview" => flow.ExchangeAllPreviewAsync,
                            "confirm" => flow.ExchangeAllConfirmAsync,
                            _ => flow.ExchangeAllStatusAsync
                        }, loggerFactory));
        }
        return endpoints;
    }
}
