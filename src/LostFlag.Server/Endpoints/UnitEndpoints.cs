using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class UnitEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagUnitEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapPost(
            "/unit/skill_level_up",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitSkillLevelUpFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.LevelUpAsync,
                    loggerFactory));

        group.MapPost(
            "/unit/use_exp_items",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitExpItemUseFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.UseExpItemsAsync,
                    loggerFactory));

        group.MapPost(
            "/unit/rank_up",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitRankUpFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.RankUpAsync,
                    loggerFactory));

        group.MapPost(
            "/unit/exchange_rank_up_material",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitRankUpFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ExchangeRankUpMaterialAsync,
                    loggerFactory));

        group.MapPost(
            "/unit/promotion",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitPromotionFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.PromoteAsync,
                    loggerFactory));

        group.MapPost(
            "/unit/voice_list",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitVoiceListFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ListAsync,
                    loggerFactory));

        group.MapPost(
            "/unit/view_change",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                UnitViewChangeFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.ChangeAsync,
                    loggerFactory));
        return endpoints;
    }
}
