using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class HomeSettingEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagHomeSettingEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        endpoints.MapGroup(prefix)
            .MapPost(
                "/user/home_setting",
                (
                    HttpContext context,
                    ProtocolCodec codec,
                    IPlayerStore store,
                    HomeSettingFlowService flow,
                    ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(
                        context,
                        ProtocolKeyMode.Session,
                        codec,
                        store,
                        flow.SaveAsync,
                        loggerFactory));

        return endpoints;
    }
}
