using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class EquipmentEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagEquipmentEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        endpoints.MapGroup(prefix).MapPost(
            "/equipment/enhance",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                EquipmentFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.EnhanceAsync,
                    loggerFactory));
        endpoints.MapGroup(prefix).MapPost(
            "/equipment/extend",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                EquipmentFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ExtendAsync,
                    loggerFactory));
        endpoints.MapGroup(prefix).MapPost(
            "/equipment/lock",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                EquipmentFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.SetLockAsync,
                    loggerFactory));
        endpoints.MapGroup(prefix).MapPost(
            "/equipment/sale",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                EquipmentFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.SellAsync,
                    loggerFactory));
        endpoints.MapGroup(prefix).MapPost(
            "/equipment/bulk_sale_preview",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store,
                EquipmentFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec,
                    store, flow.BulkSalePreviewAsync, loggerFactory));
        endpoints.MapGroup(prefix).MapPost(
            "/equipment/bulk_sale",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store,
                EquipmentFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec,
                    store, flow.BulkSellAsync, loggerFactory));
        return endpoints;
    }
}
