using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class MissionEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagMissionEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapPost("/mission/character_list",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, MissionFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store, flow.CharacterListAsync, loggerFactory));
        group.MapPost("/mission/character_reward_gain",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, MissionFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store, flow.CharacterRewardGainAsync, loggerFactory));

        group.MapPost(
            "/mission/list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                MissionFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ListAsync,
                    loggerFactory));

        group.MapPost(
            "/mission/unit_mission_list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                MissionFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.UnitListAsync,
                    loggerFactory));

        group.MapPost(
            "/mission/reward_gain",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                MissionFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.RewardGainAsync,
                    loggerFactory));

        return endpoints;
    }
}
