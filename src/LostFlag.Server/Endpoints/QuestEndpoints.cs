using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class QuestEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagQuestEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);

        group.MapPost(
            "/quest/battle_start",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                QuestBattleStartFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.StartAsync,
                    loggerFactory));

        group.MapPost(
            "/quest/battle_finish",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                QuestBattleFinishFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.FinishAsync,
                    loggerFactory));

        group.MapPost(
            "/quest/battle_skip",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                QuestBattleSkipFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.SkipAsync,
                    loggerFactory));

        group.MapPost(
            "/quest/stage_clear_organization_list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                QuestStageClearOrganizationListFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ListAsync,
                    loggerFactory));

        group.MapPost(
            "/training/training_start",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                TrainingFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.StartAsync,
                    loggerFactory));

        group.MapPost(
            "/training/training_finish",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                TrainingFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.FinishAsync,
                    loggerFactory));

        group.MapPost(
            "/training/battle_skip",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                TrainingFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.SkipAsync,
                    loggerFactory));

        group.MapPost(
            "/training/limit_recovery",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                TrainingFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.RecoverLimitAsync,
                    loggerFactory));

        group.MapPost(
            "/training/stage_clear_organization_list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                QuestStageClearOrganizationListFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ListTrainingAsync,
                    loggerFactory));

        return endpoints;
    }
}
