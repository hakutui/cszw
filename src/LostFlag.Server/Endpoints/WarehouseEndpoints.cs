using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class WarehouseEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagWarehouseEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/warehouse/stock_num",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                WarehouseFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.StockNumAsync,
                    loggerFactory));

        group.MapPost(
            "/warehouse/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                WarehouseFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ListAsync,
                    loggerFactory));

        group.MapPost(
            "/warehouse/stock",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                WarehouseFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.StockAsync,
                    loggerFactory));

        group.MapPost(
            "/warehouse/take_out",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                WarehouseFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.TakeOutAsync,
                    loggerFactory));

        return endpoints;
    }
}
