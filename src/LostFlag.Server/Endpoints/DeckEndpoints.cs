using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class DeckEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagDeckEndpoints(
        this IEndpointRouteBuilder endpoints,
        string prefix)
    {
        var group = endpoints.MapGroup(prefix);
        group.MapPost("/deck/save_ruin_decks",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                    (request, cancellationToken) =>
                    {
                        var flow = context.RequestServices.GetService<RuinDeckFlowService>()
                            ?? throw new ProtocolException("ruin_deck_unavailable", "当前服务尚未启用持久化遗迹编队。");
                        return flow.SaveAsync(request, cancellationToken);
                    }, loggerFactory, usePublishedRuinClock: true));
        foreach (var mode in new[] { SpecializedDeckMode.Raid, SpecializedDeckMode.TotalWar })
        {
            var path = mode == SpecializedDeckMode.Raid ? "/deck/save_raid_decks" : "/deck/save_totalwar_decks";
            group.MapPost(path,
                (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                    ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                        (request, cancellationToken) =>
                        {
                            var flow = context.RequestServices.GetService<SpecializedDeckFlowService>()
                                ?? throw new ProtocolException("specialized_deck_unavailable", "当前服务尚未启用持久化专用编队。");
                            return mode == SpecializedDeckMode.Raid
                                ? flow.SaveRaidAsync(request, cancellationToken)
                                : flow.SaveTotalWarAsync(request, cancellationToken);
                        }, loggerFactory));
        }
        group.MapPost("/deck/save_expedition_decks",
            (HttpContext context, ProtocolCodec codec, IPlayerStore store, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store,
                    (request, cancellationToken) =>
                    {
                        var flow = context.RequestServices.GetService<ExpeditionDeckFlowService>()
                            ?? throw new ProtocolException("expedition_deck_unavailable", "当前服务尚未启用持久化远征编队。");
                        return flow.SaveAsync(request, cancellationToken);
                    }, loggerFactory));
        group.MapPost(
            "/deck/save_decks",
            (
                HttpContext context,
                ProtocolCodec codec,
                IPlayerStore store,
                DeckFlowService flow,
                ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(
                    context,
                    ProtocolKeyMode.Session,
                    codec,
                    store,
                    flow.SaveDecksAsync,
                    loggerFactory));
        return endpoints;
    }
}
