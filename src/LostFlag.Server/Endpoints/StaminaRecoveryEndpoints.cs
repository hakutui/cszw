using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class StaminaRecoveryEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagStaminaRecoveryEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/user/stamina_recover_item",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StaminaRecoveryFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.RecoverAsync,
                    loggerFactory));

        group.MapPost(
            "/user/stamina_recover",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StaminaRecoveryFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.RecoverMixedAsync,
                    loggerFactory));

        group.MapPost(
            "/user/stamina_recover_precious_coin",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                StaminaRecoveryFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.RecoverPreciousCoinAsync,
                    loggerFactory));

        return endpoints;
    }
}
