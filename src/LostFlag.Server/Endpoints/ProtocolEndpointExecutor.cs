using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace LostFlag.Server.Endpoints;

internal static class ProtocolEndpointExecutor
{
    public static async Task<IResult> ExecuteAsync(
        HttpContext context,
        ProtocolKeyMode keyMode,
        ProtocolCodec codec,
        IPlayerStore store,
        Func<ProtocolRequest, CancellationToken, Task<FlowResponse>> handler,
        ILoggerFactory loggerFactory,
        int maxRequestBodyBytes = ProtocolCodec.DefaultMaxRequestBodyBytes,
        bool includeServerTime = true,
        bool usePublishedRuinClock = false)
    {
        var stopwatch = Stopwatch.StartNew();
        var observation = RequestObservation.Get(context);
        observation?.Mark("content_snapshot");
        DateTimeOffset? compatibilityServerTime = null;
        ProtocolRequest? request = null;
        var eventSnapshotAccessor = context.RequestServices
            .GetRequiredService<EventCompatibilitySnapshotAccessor>();
        var contentSnapshotAccessor = context.RequestServices
            .GetRequiredService<ContentReleaseRequestSnapshotAccessor>();
        try
        {
            contentSnapshotAccessor.Current = await context.RequestServices
                .GetRequiredService<ContentReleaseRequestSnapshotResolver>()
                .ResolveAsync(context.RequestAborted);
            observation?.Mark("event_snapshot");
            var snapshot = await context.RequestServices
                .GetRequiredService<EventCompatibilityTimeResolver>()
                .ResolveAsync(context.RequestAborted);
            // The six permanent ruins in the native Master begin in 2021. The
            // event-rotation clock can be in 2020, which makes the client's
            // RuinsDataManager.GetSortedRuinDataList filter every ruin out.
            // Keep only ruin-screen requests on the real Japan clock, including
            // after publication ends so pending exploration can be claimed.
            if (usePublishedRuinClock &&
                context.RequestServices.GetRequiredService<IOptions<GameplayPublicationOptions>>()
                    .Value is { EnforceWindow: true, EnableRuin: true })
                snapshot = snapshot with
                {
                    ServerTime = context.RequestServices.GetRequiredService<TimeProvider>()
                        .GetUtcNow().ToOffset(TimeSpan.FromHours(9))
                };
            eventSnapshotAccessor.Current = snapshot;
            compatibilityServerTime = snapshot.ServerTime;
            observation?.Mark("protocol_decode");
            request = (await codec.DecodeAsync(
                context.Request,
                keyMode,
                store,
                context.RequestAborted,
                maxRequestBodyBytes)) with
            {
                OperationId = ProtocolOperationId.Read(context.Request)
            };
            if (observation is not null)
            {
                observation.UserId = request.Player?.UserId;
                observation.CapturePurchase(request);
            }
            observation?.Mark("account_limit");
            request = NativeMutationOperationId.Normalize(request, context.Request.Path.Value);
            // Resolve the native directory before a handler can commit a
            // mutation. A downstream release read must not turn that committed
            // result into server_error, and omitting this field clears the
            // client's cached play-tab entries.
            JsonArray? openedEventIds = null;
            if (request.Player is not null && !string.IsNullOrWhiteSpace(request.Header.SessionId) &&
                context.RequestServices.GetService<OpenedEventIdsProjectionService>() is { } openedEvents)
                openedEventIds = await openedEvents.BuildAsync(context.RequestAborted);
            var decodeMs = stopwatch.ElapsedMilliseconds;
            observation?.Mark("handler");
            var response = await handler(request, context.RequestAborted);
            // Ruins use the real publication clock while event pages use the
            // historical event clock. Rebase the native refill timestamps with
            // the same response clock whenever crossing either screen boundary.
            if (request.Player is { IsCreated: true } &&
                !string.IsNullOrWhiteSpace(request.Header.SessionId) &&
                (usePublishedRuinClock || context.Request.Path.Value is
                    "/api/event/top" or "/api0000/event/top"))
                await RefreshScreenStaminaAsync(context, response, request.Player, snapshot.ServerTime);
            if(request.Player is { IsCreated:true } noticePlayer && !string.IsNullOrEmpty(request.Header.SessionId)
                && context.Request.Path.Value is { } noticePath
                && (noticePath.EndsWith("/home",StringComparison.Ordinal) || noticePath.EndsWith("/preload",StringComparison.Ordinal)
                    || noticePath.EndsWith("/presentbox/get_inbox_list",StringComparison.Ordinal)))
            {
                var noticeIds=await context.RequestServices.GetRequiredService<IPresentboxStore>().ListUnreadLossNoticeIdsAsync(
                    noticePlayer.UserId,context.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow(),context.RequestAborted);
                var ids=response.Body["information_ids"] as JsonArray;
                if(ids is null) { ids=new JsonArray(); response.Body["information_ids"]=ids; }
                foreach(var noticeId in noticeIds)
                {
                    var id=noticeId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if(!ids.Any(x=>x?.GetValue<string>()==id)) ids.Add(id);
                }
            }
            var handlerMs = stopwatch.ElapsedMilliseconds;
            observation?.Mark("notifications");
            if (request.Player is { IsCreated: true } && !string.IsNullOrWhiteSpace(request.Header.SessionId) &&
                HomeActivityNotificationService.ShouldRefresh(context.Request.Path.Value) &&
                context.RequestServices.GetService<HomeActivityNotificationService>() is { } activityNotifications)
                await activityNotifications.AppendAsync(request.Player.UserId, snapshot.ServerTime,
                    response.Body, context.RequestAborted);
            var notificationsMs = stopwatch.ElapsedMilliseconds;
            observation?.Mark("equipment_usage");
            // The native mirror screens fetch stock_num before building their
            // selectable list. Refresh there and on full account reloads.
            if (request.Player is not null && context.Request.Path.Value is
                "/api/user/preload" or "/api0000/user/preload" or
                "/api/user/home" or "/api0000/user/home" or
                "/api/warehouse/stock_num" or "/api0000/warehouse/stock_num")
                await AddEquipmentUsageAsync(context, request, response.Body);
            var equipmentUsageMs = stopwatch.ElapsedMilliseconds;
            observation?.Mark("opened_events");
            // Native CommonResponseDataBase defaults an omitted opened_event_ids to an
            // empty list, replacing the cached entries used by the bottom play tab.
            if (request.Player is not null && !string.IsNullOrWhiteSpace(request.Header.SessionId)
                && !response.Body.ContainsKey("opened_event_ids"))
                response.Body["opened_event_ids"] = openedEventIds ?? throw new InvalidOperationException(
                    "The native opened-event directory was not prepared before the handler.");
            var openedEventsMs = stopwatch.ElapsedMilliseconds;
            observation?.Mark("protocol_encode");
            Client195PatchCompatibility.Project(request, response.Body);
            var result = Results.Text(
                codec.Encode(request, response, compatibilityServerTime, includeServerTime),
                "application/json");
            if (stopwatch.ElapsedMilliseconds >= 1000)
            {
                loggerFactory.CreateLogger("Protocol")
                    .LogWarning(
                        "Slow {Method} {Path}: {ElapsedMs}ms; UserId={UserId}; TraceId={TraceId}; " +
                        "decode={DecodeMs} handler={HandlerMs} notifications={NotificationsMs} " +
                        "equipment_usage={EquipmentUsageMs} opened_events={OpenedEventsMs} encode={EncodeMs}",
                        context.Request.Method,
                        context.Request.Path.Value,
                        stopwatch.ElapsedMilliseconds,
                        request.Player?.UserId, context.TraceIdentifier, decodeMs, handlerMs - decodeMs,
                        notificationsMs - handlerMs, equipmentUsageMs - notificationsMs,
                        openedEventsMs - equipmentUsageMs, stopwatch.ElapsedMilliseconds - openedEventsMs);
            }
            observation?.Mark("application_result");
            return result;
        }
        catch (ProtocolException exception)
        {
            observation?.Fail("protocol_rejected", exception.Code, exception);
            observation?.Mark("protocol_error");
            // The native gacha onSpecific(4100) callback reloads its own scene.
            // HTTP400 takes the generic title-screen path before this dialog can
            // run; other protocol/authentication failures keep that behavior.
            var reloadGacha = request is { IsEncrypted: true } &&
                exception.Code == NormalGachaAlphaPolicy.InsufficientBalanceErrorCode &&
                context.Request.Path.Value is "/api/gacha/play" or "/api0000/gacha/play";
            var mirrorRejection = request is { IsEncrypted: true, Player: not null } &&
                MirrorBusinessError.IsRecoverable(context.Request.Path.Value, exception.Code);
            var pieceCapacityRejection = request is { IsEncrypted: true, Player: not null } &&
                exception.Code == "specialized_piece_capacity_reached";
            var warehouseRejection = request is { IsEncrypted: true, Player: not null } &&
                (request.ClientVersion >= 216 || exception.Code == "warehouse_retired") &&
                IsWarehouseRejection(context.Request.Path.Value, exception.Code);
            var deckRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/deck/save_decks" or "/api0000/deck/save_decks" or
                    "/api/deck/save_raid_decks" or "/api0000/deck/save_raid_decks" or
                    "/api/deck/save_expedition_decks" or "/api0000/deck/save_expedition_decks" or
                    "/api/deck/save_ruin_decks" or "/api0000/deck/save_ruin_decks" or
                    "/api/deck/save_totalwar_decks" or "/api0000/deck/save_totalwar_decks" or
                    "/api/expedition/accept" or "/api0000/expedition/accept" or
                    "/api/expedition/accept_auto" or "/api0000/expedition/accept_auto") &&
                (exception.Code is "invalid_deck_equipment_slot" or "deck_equipment_without_unit");
            var totalWarRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value?.StartsWith("/api/totalwar/", StringComparison.Ordinal) == true ||
                 context.Request.Path.Value?.StartsWith("/api0000/totalwar/", StringComparison.Ordinal) == true) &&
                (SpecializedGameplayShopPurchaseHistory.NativeStockRejectionCode(exception) is "totalwar_stages_incomplete" or "totalwar_battle_running" or
                    "totalwar_uncommitted_result" or "stamina_not_enough" or "shop_insufficient_point" or
                    "shop_purchase_limit" or "shop_item_not_unlocked" or "shop_asset_limit" ||
                 exception.Code == "totalwar_assessment_not_open" &&
                 context.Request.Path.Value is "/api/totalwar/assess_kaleidoscope" or "/api0000/totalwar/assess_kaleidoscope" ||
                 exception.Code == "specialized_battle_running" &&
                 context.Request.Path.Value is "/api/totalwar/edit_kaleidoscope" or "/api0000/totalwar/edit_kaleidoscope");
            var characterShopRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/totalwar/shop_buy_item" or "/api0000/totalwar/shop_buy_item") &&
                exception.Code is "character_shop_already_owned" or "character_shop_limit" or
                    "character_shop_unavailable" or "character_shop_insufficient_currency";
            var totalWarMessage = exception.Code switch
            {
                "shop_insufficient_point" => "兑换所需货币不足，请减少数量或先获取对应货币。",
                "specialized_battle_running" => "当前封灭战仍在进行，请完成或退出战斗后再修改神镜。",
                "shop_purchase_limit" => "该商品剩余兑换次数不足，请重新打开商店查看。",
                "shop_item_not_unlocked" => "请先兑换完前一档商品，再兑换这一档。",
                "shop_asset_limit" => "持有数量已达上限，请先整理背包再兑换。",
                _ => exception.Message
            };
            var skipRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/quest/battle_skip" or "/api0000/quest/battle_skip") &&
                (exception.Code is "battle_insufficient_stamina" or "battle_skip_ticket_insufficient");
            var mercenaryRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/mercenary/start" or "/api0000/mercenary/start") &&
                exception.Code == "mercenary_equipment_slot_locked";
            var ruinShardShopRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/shop/buy_item" or "/api0000/shop/buy_item") &&
                exception.Code is "ruin_shard_sold_out" or "ruin_shard_insufficient" or "ruin_shard_operation_conflict";
            var mikujiShopRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/shop/buy_item" or "/api0000/shop/buy_item") &&
                request.Body["shop_category"]?.ToString() == "7" &&
                exception.Code is "normal_shop_insufficient_mikuji" or "normal_shop_purchase_limit_reached" or
                    "normal_shop_item_unavailable" or "normal_shop_operation_conflict" or "normal_shop_operation_in_progress";
            var expeditionCapacityRejection = request is { IsEncrypted: true, Player: not null } &&
                (context.Request.Path.Value is "/api/expedition/accept" or "/api0000/expedition/accept" or
                    "/api/expedition/accept_auto" or "/api0000/expedition/accept_auto") &&
                exception.Code == "expedition_capacity_reached";
            var rescueRejection = request is { IsEncrypted: true, Player: not null } &&
                RescueBusinessError.IsRecoverable(context.Request.Path.Value, exception.Code);
            var ruinRescueRejection = rescueRejection &&
                (context.Request.Path.Value is "/api/ruin/battle_start" or "/api0000/ruin/battle_start");
            var rescueInvalidatedRejection = rescueRejection &&
                exception.Code is "rescue_request_missing" or "rescue_request_unavailable";
            var rescueSupportRejection = rescueRejection && exception.Code is "rescue_mercenary_unavailable" or "rescue_mercenary_cooldown";
            var nativeError = reloadGacha ? new JsonObject
            {
                ["code"] = "4100", ["cap"] = exception.Message.StartsWith("通用招募券", StringComparison.Ordinal) ? "招募券不足" : "宝珠不足", ["mes"] = exception.Message,
                ["debug"] = null,
                ["btns"] = new JsonArray(new JsonObject
                {
                    ["cap"] = "确定", ["type"] = "70", ["url"] = string.Empty, ["highlighted"] = "1"
                })
            } : pieceCapacityRejection || mirrorRejection || warehouseRejection || deckRejection || totalWarRejection || skipRejection || mercenaryRejection || characterShopRejection || ruinShardShopRejection || mikujiShopRejection || expeditionCapacityRejection || rescueRejection ? new JsonObject
            {
                ["code"] = "4200", ["cap"] = pieceCapacityRejection ? "碎片仓库已达上限" : warehouseRejection ? "仓库操作未完成" : expeditionCapacityRejection ? "远征数量已达上限" : mikujiShopRejection ? "御签兑换未完成" : ruinShardShopRejection ? "镜片兑换未完成" : characterShopRejection ? "角色兑换未完成" : deckRejection ? "编队未保存" : totalWarRejection ? "封灭操作未完成" : skipRejection ? "扫荡未完成" : mercenaryRejection ? "派兵未保存" : ruinRescueRejection ? "遗迹挑战未开始" : rescueSupportRejection ? "代行助战不可用" : rescueInvalidatedRejection ? "代行委托已失效" : rescueRejection ? "委托发布未完成" : "镜子操作未完成",
                ["mes"] = warehouseRejection ? WarehouseMessage(exception.Code) : deckRejection ?
                    (exception.Code == "invalid_deck_equipment_slot"
                        ? "该角色尚未解锁所选镜子槽位。请先卸下未解锁槽位上的镜子，再保存编队。"
                        : "空编队位置仍装有镜子。请先卸下镜子，再保存编队。") : totalWarRejection ? totalWarMessage : mercenaryRejection ?
                    "所选镜子使用了该角色尚未解锁的槽位，请调整镜子后重新保存。" : rescueInvalidatedRejection ?
                    "这条代行委托已取消或到期，本次操作未完成。请返回代行列表，刷新后重新选择委托。" : exception.Message,
                ["reason"] = exception.Code,
                ["debug"] = null,
                // Native type 50 disposes this request and closes the dialog,
                // without returning to splash or invoking a success callback.
                ["btns"] = new JsonArray(new JsonObject
                {
                    ["cap"] = "确定", ["type"] = "50", ["url"] = string.Empty, ["highlighted"] = "1"
                })
            } : null;
            var errorBody = new JsonObject();
            if (pieceCapacityRejection || warehouseRejection || deckRejection || totalWarRejection || skipRejection || mercenaryRejection || ruinShardShopRejection || mikujiShopRejection || expeditionCapacityRejection || rescueRejection) errorBody["lostflag_error_reason"] = exception.Code;
            if (mirrorRejection)
            {
                errorBody["lostflag_error_reason"] = exception.Code;
                await AddEquipmentUsageAsync(context, request!, errorBody);
                nativeError!["mes"] = MirrorBusinessError.Message(exception, request!.Body, errorBody);
            }
            // body_shape carries property names and JSON value kinds only, never
            // values — it is what tells an invalid_*_body rejection apart from the
            // shape the flow service expected, without logging player data.
            loggerFactory.CreateLogger("Protocol")
                .LogWarning(
                    "Rejected {Method} {Path}: {Code} after {ElapsedMs}ms trace={TraceId} body_shape={BodyShape} rule={ValidationRule}",
                    context.Request.Method,
                    context.Request.Path.Value,
                    exception.Code,
                    stopwatch.ElapsedMilliseconds,
                    context.TraceIdentifier,
                    ProtocolBodyShape.Describe(request?.Body),
                    exception.DiagnosticRule ?? "unspecified");
            return Results.Text(
                codec.EncodeError(exception, request, compatibilityServerTime, includeServerTime, nativeError, errorBody),
                "application/json",
                statusCode: pieceCapacityRejection || reloadGacha || warehouseRejection || mirrorRejection || deckRejection || totalWarRejection || skipRejection || mercenaryRejection || ruinShardShopRejection || mikujiShopRejection || expeditionCapacityRejection || rescueRejection ? StatusCodes.Status200OK :
                    exception.Code == "rate_limited" ? StatusCodes.Status429TooManyRequests : StatusCodes.Status400BadRequest);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            observation?.Fail("protocol_failed", exception: exception);
            // Never log decrypted bodies, sessions, credentials, or exception
            // messages containing player data. The type/route/trace identifies
            // the failed native request without exposing its payload.
            loggerFactory.CreateLogger("Protocol").LogError(
                "Failed {Method} {Path}: {ExceptionType} trace={TraceId}",
                context.Request.Method, context.Request.Path.Value,
                exception.GetType().FullName, context.TraceIdentifier);
            throw;
        }
        finally
        {
            eventSnapshotAccessor.Current = null;
            contentSnapshotAccessor.Current = null;
        }
    }

    private static async Task RefreshScreenStaminaAsync(HttpContext context, FlowResponse response,
        PlayerRecord player, DateTimeOffset responseTime)
    {
        var stamina = await context.RequestServices.GetRequiredService<IPlayerStaminaReader>()
            .GetStaminaAsync(player.UserId, context.RequestAborted);
        var assets = await context.RequestServices.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(player.UserId, context.RequestAborted);
        var current = PlayerProtocolProjection.BuildUserStatus(response.Player ?? player, responseTime, stamina, assets);
        if (response.Body["user_status"] is JsonObject status)
        {
            foreach (var key in new[] { "stamina", "max_stamina", "stamina_last_recovery_time", "stamina_full_recovery_time" })
                status[key] = current[key]!.DeepClone();
        }
        else response.Body["user_status"] = current;
    }

    private static string WarehouseMessage(string code) => code switch
    {
        "warehouse_retired" => "镜子仓库已取消，原仓库镜子已返回背包，不能再存入。",
        "item_exchange_all_refresh" or "treasure_bulk_refresh" => "库存已变化或预览已过期，请重新确认全部数量。",
        "item_exchange_all_capacity" or "inventory_asset_limit" => "库存将超过持有上限，请先整理后恢复本次操作。",
        "warehouse193_disabled" => "一键仓库操作暂未开放。",
        "treasure_bulk_active" => "还有已确认的合开任务，请重新进入封壳页恢复进度。",
        "item_exchange_all_retry" or "treasure_bulk_retry" => "结果暂未确认。请再次点击恢复本次操作，不会重复扣除或重抽。",
        "item_exchange_all_empty" => "没有可兑换的专属御魂。",
        "treasure_bulk_empty" => "没有可开启的封壳。",
        "inventory_insufficient" => "待开封壳数量不足，恢复库存后可继续本次进度。",
        _ => throw new InvalidOperationException("Unexpected warehouse business error.")
    };

    private static bool IsWarehouseRejection(string? path, string code)
    {
        if (code == "warehouse_retired" && path is "/api/warehouse/stock" or "/api0000/warehouse/stock") return true;
        var exchange = path is "/api/item/exchange_all/preview" or "/api0000/item/exchange_all/preview" or
            "/api/item/exchange_all/confirm" or "/api0000/item/exchange_all/confirm" or
            "/api/item/exchange_all/status" or "/api0000/item/exchange_all/status";
        var treasure = path is "/api/treasure/open_all/preview" or "/api0000/treasure/open_all/preview" or
            "/api/treasure/open_all/confirm" or "/api0000/treasure/open_all/confirm" or
            "/api/treasure/open_all/execute" or "/api0000/treasure/open_all/execute" or
            "/api/treasure/open_all/status" or "/api0000/treasure/open_all/status";
        return exchange && code is "item_exchange_all_refresh" or "item_exchange_all_empty" or
                "item_exchange_all_capacity" or "item_exchange_all_retry" ||
            treasure && code is "treasure_bulk_refresh" or "treasure_bulk_empty" or
                "treasure_bulk_active" or "treasure_bulk_retry" or "inventory_asset_limit" or "inventory_insufficient" ||
            (exchange || treasure) && code == "warehouse193_disabled";
    }

    private static async Task AddEquipmentUsageAsync(HttpContext context, ProtocolRequest request, JsonObject body)
    {
        if (request.Player is not { } player || string.IsNullOrWhiteSpace(request.Header.SessionId)) return;
        var reader = context.RequestServices.GetService<PostgresEquipmentUsageReader>();
        if (reader is not null)
            body["lostflag_equipment_usage"] = await reader.ReadAsync(new FriendSession(player.UserId,
                request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid), context.RequestAborted);
    }
}
