using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class GachaEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagGachaEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/gacha/top",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                GachaFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.TopAsync,
                    loggerFactory));

        group.MapPost(
            "/gacha/play",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                GachaFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.PlayAsync,
                    loggerFactory));

        group.MapPost(
            "/gacha/prize_list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                GachaFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.PrizeListAsync,
                    loggerFactory));

        return endpoints;
    }
}
