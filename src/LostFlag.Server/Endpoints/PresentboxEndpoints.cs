using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class PresentboxEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagPresentboxEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/presentbox/get_inbox_list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                PresentboxFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ListAsync,
                    loggerFactory));

        group.MapPost(
            "/presentbox/receive",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                PresentboxFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ReceiveAsync,
                    loggerFactory));

        return endpoints;
    }
}
