using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class EventEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagEventEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/event/top",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                EventTopFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.TopAsync,
                    loggerFactory));

        return endpoints;
    }
}
