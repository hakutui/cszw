using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;

namespace LostFlag.Server.Endpoints;

public static class SpecializedGameplayEndpoints
{
    public static IEndpointRouteBuilder MapLostFlagSpecializedGameplayEndpoints(this IEndpointRouteBuilder endpoints, string prefix)
    {
        var routes = new[]
        {
            ("raid/top", "raid_top"),
            ("raidboss/battle_start", "raid_battle_start"),
            ("raidboss/battle_finish", "raid_battle_finish"),
            ("raidboss/battle_retire", "raid_battle_retire"),
            ("raidboss/battle_skip", "raid_battle_skip"),
            ("raid/shop_list", "raid_shop_list"),
            ("raid/shop_buy_item", "raid_shop_buy_item"),
            ("raid/edit_kaleidoscope", "raid_edit_kaleidoscope"),
            ("raid/assess_kaleidoscope", "raid_assess_kaleidoscope"),
            ("raid/dispose_raid_pieces", "raid_dispose_raid_pieces"),
            ("raid/lock_raid_pieces", "raid_lock_raid_pieces"),
            ("raid/jackpot_result_checked", "raid_jackpot_result_checked"),
            ("raid/max_level_ranking_list", "raid_max_level_ranking_list"),
            ("raid/max_level_ranking_detail", "raid_max_level_ranking_detail"),
            ("raid/win_count_ranking_list", "raid_win_count_ranking_list"),
            ("raid/win_count_ranking_detail", "raid_win_count_ranking_detail"),
            ("totalwar/top", "totalwar_top"),
            ("totalwar/battle_start", "totalwar_battle_start"),
            ("totalwar/battle_finish", "totalwar_battle_finish"),
            ("totalwar/battle_return", "totalwar_battle_return"),
            ("totalwar/commit_score", "totalwar_commit_score"),
            ("totalwar/commit_score_skip", "totalwar_commit_score_skip")
            ,("totalwar/shop_list", "totalwar_shop_list")
            ,("totalwar/shop_buy_item", "totalwar_shop_buy_item")
            ,("totalwar/edit_kaleidoscope", "totalwar_edit_kaleidoscope")
            ,("totalwar/assess_kaleidoscope", "totalwar_assess_kaleidoscope")
            ,("totalwar/dispose_totalwar_pieces", "totalwar_dispose_totalwar_pieces")
            ,("totalwar/bulk_dispose_preview", "totalwar_bulk_dispose_preview")
            ,("totalwar/bulk_dispose", "totalwar_bulk_dispose")
            ,("totalwar/lock_totalwar_pieces", "totalwar_lock_totalwar_pieces")
            ,("totalwar/jackpot_result_checked", "totalwar_jackpot_result_checked")
            ,("totalwar/high_score_ranking_list", "totalwar_high_score_ranking_list")
            ,("totalwar/high_score_ranking_detail", "totalwar_high_score_ranking_detail")
            ,("totalwar/total_score_ranking_list", "totalwar_total_score_ranking_list")
            ,("totalwar/total_score_ranking_detail", "totalwar_total_score_ranking_detail")
        };
        foreach (var (path, route) in routes)
            endpoints.MapPost(prefix + "/" + path, (HttpContext context, ProtocolCodec codec, IPlayerStore store, SpecializedGameplayFlowService flow, ILoggerFactory loggerFactory) =>
                ProtocolEndpointExecutor.ExecuteAsync(context, ProtocolKeyMode.Session, codec, store, async (request, ct) =>
                {
                    if (!request.IsEncrypted || request.Player is not { IsCreated: true } player) throw new ProtocolException("unauthorized", "请先登录后操作玩法。");
                    if (route is "totalwar_shop_buy_item" or "raid_shop_buy_item" &&
                        int.TryParse(request.Body[route == "raid_shop_buy_item" ? "raid_shop_item_id" : "totalwar_shop_item_id"]?.ToString(), out var itemId) &&
                        CharacterShopCatalog.IsCharacterOfferId(itemId) &&
                        !(route == "raid_shop_buy_item" && context.RequestServices.GetRequiredService<SpecializedGameplayShopCatalog>().TryGet(itemId, out _)))
                        return await context.RequestServices.GetRequiredService<CharacterShopService>()
                            .BuyAsync(request, ct, totalWar: route == "totalwar_shop_buy_item", raid: route == "raid_shop_buy_item");
                    // Raid gates new mutations after durable receipt lookup in the flow.
                    if (route is "totalwar_battle_start" or "totalwar_shop_buy_item")
                        GameplayPublicationGuard.RequireNewAction(context.RequestServices,
                            route.StartsWith("raid_", StringComparison.Ordinal) ? GameplayMode.Raid : GameplayMode.TotalWar);
                    var now = context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow();
                    var body = await flow.ExecuteAsync(new(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid), route, request.Body, request.OperationId, now, ct);
                    if (route == "totalwar_shop_list")
                        await context.RequestServices.GetRequiredService<CharacterShopService>().AppendAsync(
                            request, body, ct, CharacterShopService.Number(request.Body, "totalwar_id"));
                    if (route == "raid_shop_list")
                        await context.RequestServices.GetRequiredService<CharacterShopService>().AppendAsync(
                            request, body, ct, raidId: CharacterShopService.Number(request.Body, "raid_id"));
                    return new FlowResponse(body, player);
                }, loggerFactory));
        return endpoints;
    }
}
