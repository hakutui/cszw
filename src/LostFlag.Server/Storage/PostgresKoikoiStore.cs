using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

/// <summary>
/// Koi-Koi (花札) flow. The whole match — dealing, yaku scoring, the AI, the
/// koikoi/shoubu decision — runs on the client from the Master packages; the
/// server owns the two xorshift128 seeds it deals from, the minigame point
/// ledger, the customisation settings and the tutorial cursor.
///
/// Settlement deliberately does NOT replay the hand. The AI and the scoring
/// tables live client-side, so a faithful replay would mean porting the entire
/// game; instead final possessions are bounded and checked for conservation.
/// Daily eligibility is frozen at entry; the last paid match settles in full.
/// </summary>
internal sealed class PostgresKoikoiStore(
    IConfiguration configuration,
    KoikoiMasterCatalog catalog,
    KoikoiShopCatalog shop,
    PostgresPlayerAssetStore assets,
    TimeProvider? clock = null)
{
    /// <summary>Highest 文 total a single match may report before it is rejected.</summary>
    private const int MaxReportedPoint = 9_999;

    /// <summary>API checkpoints are 0/1/2, not the local 0..6000 cursor.</summary>
    private const int MaxTutorialCheckpoint = 2;

    /// <summary>KoikoiTutorialManager.SUB_TUTORIAL_TYPE_KOIKOI.</summary>
    private const int KoikoiTutorialType = 1;

    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    private sealed record Status(
        int TutorialStatus,
        long DailyStock,
        long BackgroundId,
        long CardFrontId,
        long CardBackId,
        long BgmId,
        bool IsBgmChange);

    private sealed record Match(Guid Id, int UnitId, int Difficulty, bool IsFirst,
        int EconomyVersion, int PointRate, long EntryFee, bool IsPractice);

    public async Task<JsonObject> ExecuteAsync(
        FriendSession session,
        string route,
        JsonObject body,
        string? operationId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        now = FromProtocol(now);
        body = ValidateBody(session, route, body);
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, session.UserId, ct);
        // Shop inventory follows real Beijing business time, independent of the
        // compatibility game clock. Sample after the player lock is acquired.
        var shopNow = route is "shop_list" or "shop_buy_item"
            ? (clock ?? TimeProvider.System).GetUtcNow().ToUniversalTime() : now;
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        var mutating = route is "start" or "finish" or "fixed_win_skip" or "setting" or "checkpoint"
            or "retire" or "shop_buy_item";
        if (operationId is not null && mutating)
        {
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId,
                "koikoi/" + route, operationId, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
                return JsonNode.Parse(claim.ResponseJson!)!.AsObject();
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error("koikoi_operation_conflict", "此操作编号已经使用，请刷新后重试。");
        }

        // Every route seeds the account on first touch, so the four customisation
        // ids are never 0 and the mat never renders blank.
        await EnsureAccountAsync(c, t, session.UserId, now,
            requireFreshAllowance: route is "start" or "fixed_win_skip", ct);
        var response = route switch
        {
            "top" => new JsonObject(),
            "setting" => await SettingAsync(c, t, session.UserId, body, now, ct),
            "start" => await StartAsync(c, t, session, body, now, ct),
            "finish" => await FinishAsync(c, t, session.UserId, body, now, ct),
            "fixed_win_skip" => await FixedWinSkipAsync(c, t, session.UserId, body, now, ct),
            "checkpoint" => await CheckPointAsync(c, t, session.UserId, body, now, ct),
            "retire" => await RetireAsync(c, t, session.UserId, now, ct),
            "shop_list" => await ShopListAsync(c, t, session.UserId, shopNow, ct),
            "shop_buy_item" => await ShopBuyItemAsync(c, t, session.UserId, body, shopNow, ct),
            _ => throw Error("invalid_koikoi_route", "花札操作暂不可用。")
        };

        // CommonResponseDataBase increments. The client merges these into its own
        // caches on every response, so they are appended after the route ran.
        foreach (var field in await CommonAsync(c, t, session.UserId, now, ct))
            response[field.Key] = field.Value?.DeepClone();
        if (route == "shop_buy_item")
            response["user_items"] = PlayerProtocolProjection.BuildUserItems(
                await assets.ReadInTransactionAsync(c, t, session.UserId, false, ct));
        if (operationId is not null && mutating)
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId, "koikoi/" + route,
                operationId, fingerprint, response.ToJsonString(), now, ct);
        await t.CommitAsync(ct);
        return response;
    }

    private async Task<JsonObject> StartAsync(NpgsqlConnection c, NpgsqlTransaction t,
        FriendSession session, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var unitId = checked((int)Number(body, "minigame_koikoi_unit_id"));
        var difficulty = checked((int)Number(body, "difficulty"));
        var isSkip = Number(body, "is_skip") != 0;
        // The compatibility clock preserves the protocol/event epoch. Opponent
        // publication dates belong to the actual restored catalogue calendar.
        if (!catalog.IsPlayable(unitId, difficulty, (clock ?? TimeProvider.System).GetUtcNow()))
            throw Error("koikoi_unit_unavailable", "此对手或难度尚未开放。");
        catalog.TryGetUnit(unitId, out var unit);

        // Settle a previously abandoned paid match before testing the next cap.
        await RetireAsync(c, t, session.UserId, now, ct);
        var matchId = Guid.NewGuid();
        var rate = KoikoiGameSettingsProjectionPolicy.GetPointRate(difficulty, unit!.IsDuelist);
        var status = await ReadStatusAsync(c, t, session.UserId, ct);
        var practice = status.DailyStock >= KoikoiGameSettingsProjectionPolicy.MaxDailyAmountMinigamePoint;
        var entryFee = practice ? 0 : checked((long)KoikoiGameSettingsProjectionPolicy.InitPoint * rate);
        var costs = new List<PlayerAssetMutation>();
        if (entryFee > 0)
            costs.Add(new(KoikoiMasterCatalog.MinigamePointAssortmentType, 0, -entryFee));
        if (isSkip)
            costs.Add(new(KoikoiMasterCatalog.ItemAssortmentType,
                OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId,
                -KoikoiGameSettingsProjectionPolicy.ConsumeSkipItemNum));
        await ApplyAssetsAsync(c, t, session.UserId, $"koikoi-entry:{matchId:N}", unitId, costs, now, ct);

        if (catalog.TryGetVoiceItemId(unitId, out var voiceItem))
        {
            var balance = await assets.ReadInTransactionAsync(c, t, session.UserId, false, ct);
            if (!balance.Items.Any(item => item.ItemId == voiceItem && item.Amount > 0))
            {
                var key = $"koikoi-voice:{unitId}:v1";
                var grant = await assets.TransactInTransactionAsync(c, t,
                    new(session.UserId, key, key, "koikoi_voice", unitId,
                        [new PlayerAssetMutation(KoikoiMasterCatalog.ItemAssortmentType, voiceItem, 1)], "{}", now), ct);
                if (grant.Status is not (PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed))
                    throw Error("koikoi_voice_unlock", "花札语音解锁失败，请重新开局。");
            }
        }

        var faced = await ScalarAsync(c, t,
            "SELECT 1 FROM player_koikoi_matches WHERE user_id=@u AND minigame_koikoi_unit_id=@unit LIMIT 1;",
            ct, ("u", session.UserId), ("unit", unitId)) is not null;
        var deal = NewSeed();
        var ai = NewSeed();
        var isFirst = RandomNumberGenerator.GetInt32(0, 2) == 1;
        await SqlAsync(c, t,
            "INSERT INTO player_koikoi_matches(match_id,user_id,session_id,minigame_koikoi_unit_id,difficulty," +
            "is_skip,is_first,deal_seed_x,deal_seed_y,deal_seed_z,deal_seed_w," +
            "ai_seed_x,ai_seed_y,ai_seed_z,ai_seed_w,started_at,economy_version,point_rate,entry_fee,is_practice) " +
            "VALUES(@id,@u,@session,@unit,@difficulty,@skip,@first,@dx,@dy,@dz,@dw,@ax,@ay,@az,@aw,@now,2,@rate,@fee,@practice);", ct,
            ("id", matchId), ("u", session.UserId), ("session", session.SessionId), ("unit", unitId),
            ("difficulty", difficulty), ("skip", isSkip), ("first", isFirst),
            ("rate", rate), ("fee", entryFee), ("practice", practice),
            ("dx", deal[0]), ("dy", deal[1]), ("dz", deal[2]), ("dw", deal[3]),
            ("ax", ai[0]), ("ay", ai[1]), ("az", ai[2]), ("aw", ai[3]), ("now", now));

        return new JsonObject
        {
            ["user_koikoi_manager"] = new JsonObject
            {
                ["minigame_koikoi_unit_id"] = Text(unitId),
                ["difficulty"] = Text(difficulty),
                // KoikoiGame.State.StartGame — the match the client is about to run.
                ["status"] = "1",
                ["is_first"] = isFirst ? "1" : "0",
                ["deal_seed"] = Seed(deal),
                ["ai_seed"] = Seed(ai)
            },
            // Lines unlock the first time an opponent is faced; repeating the
            // match must not re-fire the unlock popup.
            ["unlocked_unit_message_ids"] = faced
                ? new JsonArray()
                : new JsonArray(catalog.GetUnlockedUnitMessageIds(unitId)
                    .Select(id => (JsonNode?)JsonValue.Create(Text(id))).ToArray())
        };
    }

    private async Task<JsonObject> FinishAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        if (body["result"] is not JsonObject result)
            throw Error("invalid_koikoi_request", "花札结算参数格式不正确。");
        var rounds = body["round_logs"] as JsonArray;
        var pointUser = Number(result, "point_user");
        var pointRival = Number(result, "point_rival");
        if (pointUser is < 0 or > MaxReportedPoint || pointRival is < -MaxReportedPoint or > MaxReportedPoint)
            throw Error("invalid_koikoi_result", "花札结算点数超出合理范围。");

        var match = await ReadActiveMatchAsync(c, t, user, ct)
            ?? throw Error("koikoi_match_missing", "没有待结算的对局，请重新开局。");
        long granted;
        int? winningPoint = null;
        if (match.EconomyVersion == 1)
        {
            if (pointRival < 0)
                throw Error("invalid_koikoi_result", "旧对局结算点数超出合理范围。");
            catalog.TryGetUnit(match.UnitId, out var unit);
            var reward = LegacyPayout(pointUser - pointRival, unit);
            granted = await GrantPointsAsync(c, t, user, $"koikoi-finish:{match.Id:N}", match.UnitId, reward, now, ct);
        }
        else
        {
            var score = KoikoiSettlementRule.Resolve(pointUser, pointRival);
            winningPoint = score.WinningPoint;
            granted = match.IsPractice ? 0 : checked(score.RewardPoint * match.PointRate);
            await ApplyAssetsAsync(c, t, user, $"koikoi-finish:{match.Id:N}", match.UnitId,
                granted == 0 ? [] : [new(KoikoiMasterCatalog.MinigamePointAssortmentType, 0, granted)], now, ct);
            if (!match.IsPractice)
                await ChangeDailyStockAsync(c, t, user, granted - match.EntryFee, now, ct);
        }
        var missionYakuIds = ReadMissionYakuIds(rounds);
        await SqlAsync(c, t,
            "UPDATE player_koikoi_matches SET completed_at=@now,outcome='finished',point_user=@pu,point_rival=@pr," +
            "granted_minigame_point=@granted,round_logs_json=@logs,mission_yaku_ids=@yaku_ids," +
            "winning_point=@winning_point WHERE match_id=@id;", ct,
            ("now", now), ("pu", checked((int)pointUser)), ("pr", checked((int)pointRival)),
            ("granted", granted), ("logs", rounds?.ToJsonString() ?? "[]"),
            ("yaku_ids", missionYakuIds), ("winning_point", (object?)winningPoint ?? DBNull.Value), ("id", match.Id));
        return new JsonObject { ["koikoi_point"] = Text(granted) };
    }

    private static int[] ReadMissionYakuIds(JsonNode? roundLogsNode)
    {
        if (roundLogsNode is not JsonArray rounds) return [];

        var yakuIds = new SortedSet<int>();
        foreach (var roundNode in rounds)
        {
            if (roundNode is not JsonObject round ||
                round["is_user_first"] is not JsonValue isUserFirstValue ||
                !isUserFirstValue.TryGetValue<int>(out var isUserFirst) ||
                round["logs"] is not JsonArray turns)
                continue;

            var playerKey = isUserFirst == 1 ? "first_player" : "latter_player";
            foreach (var turnNode in turns)
            {
                if (turnNode is not JsonObject turn ||
                    turn[playerKey] is not JsonObject player ||
                    player["enabled_hands"] is not JsonArray hands)
                    continue;

                foreach (var handNode in hands)
                {
                    if (handNode is JsonObject hand &&
                        hand["hand_id"] is JsonValue handIdValue &&
                        handIdValue.TryGetValue<int>(out var handId) &&
                        handId > 0)
                        yakuIds.Add(handId);
                }
            }
        }

        return yakuIds.ToArray();
    }

    private async Task<JsonObject> FixedWinSkipAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var unitId = checked((int)Number(body, "minigame_koikoi_unit_id"));
        var skipNum = Number(body, "skip_num");
        if (skipNum < 1 || skipNum > KoikoiGameSettingsProjectionPolicy.LimitSkipNum)
            throw Error("invalid_koikoi_skip_num", "跳过局数超出上限。");
        if (!catalog.TryGetUnit(unitId, out var unit) ||
            !unit!.IsOpen((clock ?? TimeProvider.System).GetUtcNow()))
            throw Error("koikoi_unit_unavailable", "此对手尚未开放。");

        // The skip batch settles on its own; an unfinished interactive match is
        // discarded first so the two cannot both claim the same day's cap.
        await RetireAsync(c, t, user, now, ct);
        var status = await ReadStatusAsync(c, t, user, ct);
        var room = Math.Max(0, KoikoiGameSettingsProjectionPolicy.MaxDailyAmountMinigamePoint - status.DailyStock);
        var reward = KoikoiGameSettingsProjectionPolicy.FixedWinSkipRewardPoint;
        if (skipNum > (room + reward - 1) / reward)
            throw Error("koikoi_skip_limit", "跳过局数超过今日可获得木札的局数。");
        var granted = checked(skipNum * reward);
        await ApplyAssetsAsync(c, t, user, $"koikoi-skip:{Guid.NewGuid():N}", unitId,
            [new(KoikoiMasterCatalog.ItemAssortmentType, OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId,
                -checked(skipNum * KoikoiGameSettingsProjectionPolicy.ConsumeSkipItemNum)),
             new(KoikoiMasterCatalog.MinigamePointAssortmentType, 0, granted)], now, ct);
        await ChangeDailyStockAsync(c, t, user, granted, now, ct);
        await SqlAsync(c, t,
            "INSERT INTO player_koikoi_fixed_win_skip_counts " +
            "(user_id,minigame_koikoi_unit_id,win_count,updated_at) " +
            "VALUES(@user,@unit,@count,@now) " +
            "ON CONFLICT(user_id,minigame_koikoi_unit_id) DO UPDATE SET " +
            "win_count=player_koikoi_fixed_win_skip_counts.win_count+EXCLUDED.win_count," +
            "updated_at=EXCLUDED.updated_at;",
            ct, ("user", user), ("unit", unitId), ("count", checked((long)skipNum)), ("now", now));
        return new JsonObject { ["get_minigame_point"] = Text(granted) };
    }

    private async Task<JsonObject> SettingAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var isBgmChange = Number(body, "is_bgm_change") != 0;
        if (body["item_ids"] is not JsonArray itemIds)
            throw Error("invalid_koikoi_request", "花札设置参数格式不正确。");
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var owned = balance.Items.Where(item => item.Amount > 0).Select(item => item.ItemId).ToHashSet();
        var chosen = new Dictionary<int, long>();
        await AddHomeMediaEntitlementsAsync(c, t, user, owned, ct);
        foreach (var node in itemIds)
        {
            var itemId = node is JsonValue value && value.TryGetValue<long>(out var parsed) ? parsed
                : throw Error("invalid_koikoi_request", "花札设置参数格式不正确。");
            var category = catalog.GetItemCategory(itemId);
            if (category == 0 || !owned.Contains(itemId))
                throw Error("koikoi_item_unowned", "所选花札道具尚未获得。");
            // Character voices are owned like any other item but have no slot in
            // user_koikoi_status, so they are accepted and left unrecorded.
            if (category == KoikoiMasterCatalog.VoiceCategory) continue;
            if (!chosen.TryAdd(category, itemId))
                throw Error("invalid_koikoi_request", "同一类花札道具只能选择一件。");
        }

        var status = await ReadStatusAsync(c, t, user, ct);
        await SqlAsync(c, t,
            "UPDATE player_koikoi_status SET background_id=@bg,card_front_pattern_id=@cf," +
            "card_back_pattern_id=@cb,bgm_id=@bgm,is_bgm_change=@change,updated_at=@now WHERE user_id=@u;", ct,
            ("bg", chosen.GetValueOrDefault(KoikoiMasterCatalog.BackgroundCategory, status.BackgroundId)),
            ("cf", chosen.GetValueOrDefault(KoikoiMasterCatalog.CardFrontCategory, status.CardFrontId)),
            ("cb", chosen.GetValueOrDefault(KoikoiMasterCatalog.CardBackCategory, status.CardBackId)),
            ("bgm", chosen.GetValueOrDefault(KoikoiMasterCatalog.BgmCategory, status.BgmId)),
            ("change", isBgmChange), ("now", now), ("u", user));
        return new JsonObject();
    }

    private async Task<JsonObject> CheckPointAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var tutorialType = Number(body, "tutorial_type");
        var checkpoint = Number(body, "checkpoint");
        if (tutorialType != KoikoiTutorialType || checkpoint is < 0 or > MaxTutorialCheckpoint)
            throw Error("invalid_koikoi_checkpoint", "花札引导进度参数不正确。");
        // The cursor only advances; a replayed or out-of-order checkpoint must
        // never walk the tutorial backwards.
        await SqlAsync(c, t,
            "UPDATE player_koikoi_status SET koikoi_tutorial_status=GREATEST(koikoi_tutorial_status,@cp)," +
            "updated_at=@now WHERE user_id=@u;", ct,
            ("cp", checked((int)checkpoint)), ("now", now), ("u", user));
        return new JsonObject();
    }

    private async Task<JsonObject> RetireAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct)
    {
        var match = await ReadActiveMatchAsync(c, t, user, ct);
        if (match is { EconomyVersion: 2, IsPractice: false })
            await ChangeDailyStockAsync(c, t, user, -match.EntryFee, now, ct);
        await SqlAsync(c, t,
            "UPDATE player_koikoi_matches SET completed_at=@now,outcome='retired',granted_minigame_point=0 " +
            "WHERE user_id=@u AND completed_at IS NULL;", ct, ("now", now), ("u", user));
        return new JsonObject();
    }

    /// <summary>
    /// The 木札 counter includes permanent customisations and approved periodic goods.
    /// </summary>
    private async Task<JsonObject> ShopListAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct)
    {
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var owned = balance.Items.Where(item => item.Amount > 0).Select(item => item.ItemId).ToHashSet();
        var items = new JsonArray();
        var limits = new JsonArray();
        var enabled = new JsonArray();
        foreach (var offer in shop.AllOffers)
        {
            var purchased = offer.Period == KoikoiShopPeriod.Permanent
                ? owned.Contains(offer.GrantedItemId) ? offer.PlayerLimit : 0
                : await ReadShopPurchasedAsync(c, t, user, offer, now, ct);
            items.Add(BuildShopItem(offer));
            limits.Add(BuildShopLimit(offer, purchased));
            if (purchased < offer.PlayerLimit) enabled.Add(JsonValue.Create(Text(offer.ItemId)));
        }

        return new JsonObject
        {
            ["shop"] = new JsonObject
            {
                ["items"] = items,
                ["user_limit_items"] = limits,
                ["enable_item_ids"] = enabled
            },
            ["daily_shop"] = EmptySection(),
            ["event_shop"] = EmptySection()
        };
    }

    private async Task<JsonObject> ShopBuyItemAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var itemId = Number(body, "item_id");
        var itemNum = Number(body, "item_num");
        if (!shop.TryGetOffer(itemId, out var offer))
            throw Error("koikoi_shop_item_unavailable", "该花札道具不在木札交换所内。");
        if (itemNum < 1 || itemNum > offer.PlayerLimit)
            throw Error("invalid_koikoi_shop_num", "兑换数量超出该商品限购数量。");

        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var purchased = offer.Period == KoikoiShopPeriod.Permanent
            ? balance.Items.Any(item => item.ItemId == offer.GrantedItemId && item.Amount > 0) ? offer.PlayerLimit : 0
            : await ReadShopPurchasedAsync(c, t, user, offer, now, ct);
        if (offer.Period == KoikoiShopPeriod.Permanent && purchased > 0)
            throw Error("koikoi_shop_item_owned", "该花札道具已经拥有。");
        if (itemNum > offer.PlayerLimit - purchased)
            throw Error("koikoi_shop_limit_reached", "该商品本期可兑换数量不足。");
        var cost = checked(offer.Price * itemNum);
        if (balance.MinigamePoint < cost)
            throw Error("koikoi_shop_point_shortage", "木札不足，无法兑换。");

        // Keep historical permanent receipts stable. Recurring receipts include
        // the period and prior purchased count, which is read under the player
        // asset lock shared by the debit, reward, and operation receipt.
        var key = offer.Period == KoikoiShopPeriod.Permanent
            ? $"koikoi-shop:{KoikoiShopCatalog.RevisionId}:{user}:{offer.ItemId}"
            : KoikoiRecurringShopCatalog.PurchaseKey(user, offer,
                KoikoiRecurringShopCatalog.PeriodStart(offer.Period, now), purchased);
        var result = await assets.TransactInTransactionAsync(c, t,
            new(user, key, key, "koikoi_shop", offer.ItemId,
            [
                new PlayerAssetMutation(
                    KoikoiMasterCatalog.MinigamePointAssortmentType, 0, -cost),
                new PlayerAssetMutation(
                    KoikoiMasterCatalog.ItemAssortmentType, offer.GrantedItemId, checked(offer.RewardCount * itemNum))
            ], "{}", now), ct);
        if (result.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            throw Error("koikoi_shop_point_shortage", "木札不足，无法兑换。");
        if (result.Status is not (PlayerAssetTransactionStatus.Completed
            or PlayerAssetTransactionStatus.Replayed))
            throw Error("koikoi_shop_exchange_failed", "花札兑换失败，请稍后重试。");

        return new JsonObject
        {
            ["shop_item"] = BuildShopItem(offer),
            ["daily_item"] = null,
            ["event_item"] = null,
            ["shop_category"] = Text(offer.Category)
        };
    }

    /// <summary>
    /// Mirrors the normal shop's projection. The three period-free fields it
    /// omits (sale_type, raid_id, totalwar_id) are left out here for the same
    /// reason: the client reads them as strings and tolerates their absence,
    /// while no honest Koi-Koi value exists for any of them.
    /// </summary>
    private static JsonObject BuildShopItem(KoikoiShopOffer offer) => new()
    {
        ["id"] = Text(offer.ItemId),
        ["shop_item_id"] = Text(offer.ItemId),
        ["name"] = offer.Name,
        ["description"] = offer.Description,
        ["shop_category"] = Text(offer.Category),
        ["sort_no"] = Text(offer.SortNo),
        // A size-less Item sprite name resolves to nothing and renders a white
        // block; an empty path makes the cell derive its icon from sale_any_*.
        ["image_path"] = string.Empty,
        ["use_item_type"] = Text(KoikoiMasterCatalog.MinigamePointAssortmentType),
        ["use_item_id"] = "0",
        ["use_item_price"] = Text(offer.Price),
        ["sale_any_type"] = Text(KoikoiMasterCatalog.ItemAssortmentType),
        ["sale_any_id"] = Text(offer.GrantedItemId),
        ["sale_any_num"] = Text(offer.RewardCount),
        ["limit_count"] = Text(offer.PlayerLimit),
        ["reset_type"] = Text(offer.ResetType),
        ["public_period_view_type"] = "0",
        ["period_start_time"] = offer.PeriodStartTime,
        ["period_end_time"] = offer.PeriodEndTime
    };

    /// <summary>
    /// UserShopLimitItem carries four parallel id fields and resolves item_id by
    /// shop family, so the mini-game shelf has to answer on
    /// <c>minigame_shop_item_id</c>. The generic field carries the same value so
    /// either resolution order lands on the right offer.
    /// </summary>
    private static JsonObject BuildShopLimit(KoikoiShopOffer offer, long purchased) => new()
    {
        ["shop_item_id"] = Text(offer.ItemId),
        ["minigame_shop_item_id"] = Text(offer.ItemId),
        ["count"] = Text(purchased)
    };

    private static async Task<long> ReadShopPurchasedAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, KoikoiShopOffer offer, DateTimeOffset now, CancellationToken ct)
    {
        var start = KoikoiRecurringShopCatalog.PeriodStart(offer.Period, now);
        await using var command = Command(c, t, """
            SELECT COALESCE(SUM(delta), 0)::bigint FROM player_asset_ledger
            WHERE user_id=@user AND source_kind='koikoi_shop' AND source_id=@offer
              AND assortment_type=@type AND asset_id=@reward
              AND created_at>=@start AND created_at<@end AND delta>0;
            """, ("user", user), ("offer", offer.ItemId),
            ("type", KoikoiMasterCatalog.ItemAssortmentType), ("reward", offer.GrantedItemId),
            ("start", start.ToUniversalTime()),
            ("end", KoikoiRecurringShopCatalog.PeriodEnd(offer.Period, start).ToUniversalTime()));
        return (long)(await command.ExecuteScalarAsync(ct))! / offer.RewardCount;
    }

    private static JsonObject EmptySection() => new()
    {
        ["items"] = new JsonArray(),
        ["user_limit_items"] = new JsonArray(),
        ["enable_item_ids"] = new JsonArray()
    };

    /// <summary>
    /// Preserves the previously deployed local v1 terms for existing matches.
    /// </summary>
    private static long LegacyPayout(long differential, KoikoiMasterUnit? unit)
    {
        if (differential <= 0) return 0;
        return checked(differential * (unit is { IsDuelist: true } ? 2 : 1));
    }

    private async Task ApplyAssetsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        string key, int unitId, IReadOnlyList<PlayerAssetMutation> changes, DateTimeOffset now, CancellationToken ct)
    {
        if (changes.Count == 0) return;
        var result = await assets.TransactInTransactionAsync(c, t,
            new(user, key, key, "koikoi", unitId, changes, "{}", now), ct);
        if (result.Status is not (PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed))
            throw Error("koikoi_insufficient_assets", "木札或跳过券不足，请确认后重试。");
    }

    private static Task ChangeDailyStockAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, long delta, DateTimeOffset now, CancellationToken ct) => SqlAsync(c, t,
        "UPDATE player_koikoi_status SET daily_stock_minigame_point=daily_stock_minigame_point+@delta," +
        "updated_at=@now WHERE user_id=@u;", ct, ("delta", delta), ("now", now), ("u", user));

    private async Task<long> GrantPointsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        string key, int unitId, long reward, DateTimeOffset now, CancellationToken ct)
    {
        var status = await ReadStatusAsync(c, t, user, ct);
        var room = Math.Max(0,
            KoikoiGameSettingsProjectionPolicy.MaxDailyAmountMinigamePoint - status.DailyStock);
        var granted = Math.Min(Math.Max(0, reward), room);
        if (granted == 0) return 0;
        var mutation = new PlayerAssetMutation(
            KoikoiMasterCatalog.MinigamePointAssortmentType, 0, granted);
        var result = await assets.TransactInTransactionAsync(c, t,
            new(user, key, key, "koikoi", unitId, [mutation], "{}", now), ct);
        // Replayed means this exact payout already landed, daily stock included —
        // report the same number without counting it against the cap twice.
        if (result.Status == PlayerAssetTransactionStatus.Replayed) return granted;
        if (result.Status != PlayerAssetTransactionStatus.Completed)
            throw Error("koikoi_point_limit", "花札点数超出上限，请稍后重试。");
        await SqlAsync(c, t,
            "UPDATE player_koikoi_status SET daily_stock_minigame_point=daily_stock_minigame_point+@granted," +
            "updated_at=@now WHERE user_id=@u;", ct, ("granted", granted), ("now", now), ("u", user));
        return granted;
    }

    private async Task EnsureAccountAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, bool requireFreshAllowance, CancellationToken ct)
    {
        var businessDate = GameBusinessCalendar.GetBusinessDate(now);
        await using var insert = Command(c, t,
            "INSERT INTO player_koikoi_status(user_id,koikoi_tutorial_status,daily_stock_minigame_point," +
            "daily_stock_business_date,background_id,card_front_pattern_id,card_back_pattern_id,bgm_id," +
            "is_bgm_change,created_at,updated_at) VALUES(@u,0,0,@date,@bg,@cf,@cb,@bgm,FALSE,@now,@now) " +
            "ON CONFLICT(user_id) DO NOTHING;",
            ("u", user), ("date", businessDate), ("now", now),
            ("bg", catalog.DefaultBackgroundId), ("cf", catalog.DefaultCardFrontId),
            ("cb", catalog.DefaultCardBackId), ("bgm", catalog.DefaultBgmId));
        if (await insert.ExecuteNonQueryAsync(ct) == 1)
        {
            // Master hands the starter set out at tutorial completion; granting it
            // on first entry instead keeps the four slot ids resolvable from the
            // very first response.
            var key = $"koikoi-default:{user}";
            var grants = catalog.DefaultItems
                .Select(grant => new PlayerAssetMutation(grant.AssortmentType, grant.AssetId, grant.Amount))
                .ToArray();
            var result = await assets.TransactInTransactionAsync(c, t,
                new(user, key, key, "koikoi", catalog.DefaultAssortmentGroupId, grants, "{}", now), ct);
            if (result.Status is not (PlayerAssetTransactionStatus.Completed or PlayerAssetTransactionStatus.Replayed))
                throw Error("koikoi_default_items", "花札初始道具发放失败，请重新进入。");
        }

        // Native start snapshots the cached allowance before receiving this
        // response. Refuse the first stale-day entry instead of charging a paid
        // match while the client still presents yesterday's practice mode.
        // A fresh top/read response resets and publishes today's allowance.
        if (requireFreshAllowance && await ScalarAsync(c, t,
                "SELECT 1 FROM player_koikoi_status WHERE user_id=@u AND daily_stock_business_date<>@date;",
                ct, ("u", user), ("date", businessDate)) is not null)
            throw Error("koikoi_allowance_refresh_required", "日期已更新，请重新进入花札，刷新今日木札额度后再开局。");

        // Daily stock is a calendar counter, not a rolling window: it resets at
        // the shared JST 05:00 business-day boundary.
        await SqlAsync(c, t,
            "UPDATE player_koikoi_status SET daily_stock_minigame_point=0,daily_stock_business_date=@date," +
            "updated_at=@now WHERE user_id=@u AND daily_stock_business_date<>@date;", ct,
            ("date", businessDate), ("now", now), ("u", user));
    }

    private async Task<JsonObject> CommonAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct)
    {
        var status = await ReadStatusAsync(c, t, user, ct);
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var owned = balance.Items.Where(item => item.Amount > 0).Select(item => item.ItemId).ToHashSet();
        // These buckets replace the client's shared media lists. Include home
        // grants as well as purchased items so entering Koi-Koi preserves them.
        await AddHomeMediaEntitlementsAsync(c, t, user, owned, ct);
        return new JsonObject
        {
            // IsGetHanafudaCharacterVoice checks category170/effect_id in the
            // generic item cache before KoikoiCharacter enables playback.
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(balance,
                [OrdinaryBattleSkipGameSettingsProjectionPolicy.SkipTicketItemId]),
            // UserData.UpdateUserSubTutorial restores the tutorial manager from
            // this shared response field. user_koikoi_status alone does not.
            ["user_sub_tutorial"] = new JsonObject
            {
                ["tutorial_type"] = Text(KoikoiTutorialType),
                ["checkpoint"] = Text(status.TutorialStatus),
                // Historical Koi-Koi state does not record a completion time.
                ["finished_time"] = ""
            },
            ["user_koikoi_status"] = new JsonObject
            {
                // Stored value is signed net earnings (legacy column); native status
                // expects remaining quota, and treats zero as practice mode.
                ["daily_stock_minigame_point"] = Text(Math.Max(0,
                    KoikoiGameSettingsProjectionPolicy.MaxDailyAmountMinigamePoint - status.DailyStock)),
                ["koikoi_tutorial_status"] = Text(status.TutorialStatus),
                ["background_id"] = Text(status.BackgroundId),
                ["card_front_pattern_id"] = Text(status.CardFrontId),
                ["card_back_pattern_id"] = Text(status.CardBackId),
                ["bgm_id"] = Text(status.BgmId),
                ["is_bgm_change"] = status.IsBgmChange ? "1" : "0"
            },
            ["user_item_list"] = new JsonObject
            {
                ["background"] = Owned(catalog.Backgrounds, owned),
                ["card_front"] = Owned(catalog.CardFronts, owned),
                ["card_back"] = Owned(catalog.CardBacks, owned),
                ["bgm"] = Owned(catalog.Bgms, owned)
            },
            ["user_minigame_koikoi_unit_list"] = new JsonArray(catalog.GetOpenUnitIds((clock ?? TimeProvider.System).GetUtcNow())
                .Select(id => (JsonNode?)new JsonObject { ["minigame_koikoi_unit_id"] = Text(id) })
                .ToArray()),
            ["user_minigame_status"] = new JsonObject
            {
                ["minigame_point"] = Text(balance.MinigamePoint)
            }
        };
    }

    /// <summary>
    /// The four <c>user_item_list</c> buckets the mini-game top screen reads
    /// before any other response has populated the generic item inventory.
    /// </summary>
    public async Task<JsonObject> ProjectAsync(long user, DateTimeOffset now, CancellationToken ct)
    {
        now = FromProtocol(now);
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, user, ct);
        await EnsureAccountAsync(c, t, user, now, requireFreshAllowance: false, ct);
        var projection = await CommonAsync(c, t, user, now, ct);
        await t.CommitAsync(ct);
        return projection;
    }

    public static IReadOnlyList<string> ProjectedFields { get; } =
    [
        "user_items",
        "user_sub_tutorial",
        "user_koikoi_status",
        "user_item_list",
        "user_minigame_koikoi_unit_list",
        "user_minigame_status"
    ];

    private static JsonArray Owned(IReadOnlyList<long> published, HashSet<long> owned) =>
        new(published.Where(owned.Contains)
            .Select(id => (JsonNode?)JsonValue.Create(Text(id))).ToArray());

    private static async Task AddHomeMediaEntitlementsAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, HashSet<long> owned,
        CancellationToken ct)
    {
        await using var query = Command(c, t,
            "SELECT item_id FROM player_home_background_entitlements WHERE user_id=@u " +
            "UNION SELECT item_id FROM player_home_bgm_entitlements WHERE user_id=@u;",
            ("u", user));
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            owned.Add(reader.GetInt32(0));
    }

    private static async Task<Match?> ReadActiveMatchAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, CancellationToken ct)
    {
        await using var query = Command(c, t,
            "SELECT match_id,minigame_koikoi_unit_id,difficulty,is_first,economy_version,point_rate,entry_fee,is_practice " +
            "FROM player_koikoi_matches " +
            "WHERE user_id=@u AND completed_at IS NULL ORDER BY match_sequence DESC LIMIT 1;", ("u", user));
        await using var r = await query.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct)
            ? new Match(r.GetGuid(0), r.GetInt32(1), r.GetInt32(2), r.GetBoolean(3),
                r.GetInt32(4), r.GetInt32(5), r.GetInt64(6), r.GetBoolean(7))
            : null;
    }

    private static async Task<Status> ReadStatusAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, CancellationToken ct)
    {
        await using var query = Command(c, t,
            "SELECT koikoi_tutorial_status,daily_stock_minigame_point,background_id," +
            "card_front_pattern_id,card_back_pattern_id,bgm_id,is_bgm_change " +
            "FROM player_koikoi_status WHERE user_id=@u;", ("u", user));
        await using var r = await query.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct))
            throw Error("koikoi_unavailable", "花札数据尚未初始化，请重新进入。");
        return new Status(r.GetInt32(0), r.GetInt64(1), r.GetInt64(2), r.GetInt64(3),
            r.GetInt64(4), r.GetInt64(5), r.GetBoolean(6));
    }

    private static JsonObject Seed(IReadOnlyList<int> seed) => new()
    {
        ["x"] = Text(seed[0]), ["y"] = Text(seed[1]),
        ["z"] = Text(seed[2]), ["w"] = Text(seed[3])
    };

    // xorshift128 cannot be seeded all-zero, and the client parses the four
    // words as signed 32-bit, so each stays inside the positive Int32 range.
    private static int[] NewSeed() =>
    [
        RandomNumberGenerator.GetInt32(1, int.MaxValue),
        RandomNumberGenerator.GetInt32(1, int.MaxValue),
        RandomNumberGenerator.GetInt32(1, int.MaxValue),
        RandomNumberGenerator.GetInt32(1, int.MaxValue)
    ];

    // The native header carries an offsetless Japan-time string even on profiles
    // whose configured DateTimeOffset uses +00. Match that displayed clock so the
    // daily reset lands on the same boundary every other flow uses.
    private static DateTimeOffset FromProtocol(DateTimeOffset serverTime) =>
        new DateTimeOffset(serverTime.DateTime, TimeSpan.FromHours(9)).ToUniversalTime();

    private static NpgsqlCommand Command(NpgsqlConnection c, NpgsqlTransaction t, string sql,
        params (string Name, object Value)[] values)
    {
        var command = new NpgsqlCommand(sql, c, t);
        foreach (var (name, value) in values) command.Parameters.AddWithValue(name, value);
        return command;
    }

    private static async Task SqlAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql,
        CancellationToken ct, params (string Name, object Value)[] values)
    { await using var cmd = Command(c, t, sql, values); await cmd.ExecuteNonQueryAsync(ct); }

    private static async Task<object?> ScalarAsync(NpgsqlConnection c, NpgsqlTransaction t, string sql,
        CancellationToken ct, params (string Name, object Value)[] values)
    { await using var cmd = Command(c, t, sql, values); return await cmd.ExecuteScalarAsync(ct); }

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static long Number(JsonObject body, string key)
    {
        if (body[key] is not JsonValue value)
            throw Error("invalid_koikoi_request", "花札参数格式不正确，请重新进入。");
        if (value.TryGetValue<long>(out var number)) return number;
        if (value.TryGetValue<bool>(out var flag)) return flag ? 1 : 0;
        if (value.TryGetValue<string>(out var text) &&
            long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        throw Error("invalid_koikoi_request", "花札参数格式不正确，请重新进入。");
    }

    private static ProtocolException Error(string code, string message) => new(code, message);

    private static JsonObject ValidateBody(FriendSession session, string route, JsonObject request)
    {
        var body = request.DeepClone().AsObject();
        if (body.TryGetPropertyValue("user_id", out var user) && user?.ToString() != Text(session.UserId) ||
            body.TryGetPropertyValue("uuid", out var uuid) && uuid?.ToString() != session.DeviceUuid)
            throw Error("unauthorized", "花札请求与当前登录账号不一致。");
        body.Remove("user_id");
        body.Remove("uuid");
        if (route is "shop_list" or "shop_buy_item")
        {
            if (!ProtocolBodyGuard.HasValidHanafudaType(body))
                throw Error("invalid_koikoi_request", "花札参数格式不正确，请重新进入。");
            // The optional discriminator must not change a purchase replay key.
            body.Remove("minigame_type");
        }
        // The top screen posts an opaque context blob and retire posts nothing
        // the server reads; preserve those native request shapes.
        if (route is "top" or "retire") return new JsonObject();
        // WebApiHelper passes the opponent as a camelCase argument, so the wire
        // name is inferred rather than attested; accept the short form too.
        if (body.TryGetPropertyValue("unit_id", out var unitId) &&
            !body.ContainsKey("minigame_koikoi_unit_id"))
        {
            body.Remove("unit_id");
            body["minigame_koikoi_unit_id"] = unitId?.DeepClone();
        }

        // Native MiniGameShopBuyItem sends minigame_shop_item_id/purchase_num.
        // Keep the older aliases, but leave duplicate aliases for strict rejection.
        if (body.TryGetPropertyValue("minigame_shop_item_id", out var nativeShopItemId) && !body.ContainsKey("item_id"))
        {
            body.Remove("minigame_shop_item_id");
            body["item_id"] = nativeShopItemId?.DeepClone();
        }

        if (body.TryGetPropertyValue("shop_item_id", out var shopItemId) && !body.ContainsKey("item_id"))
        {
            body.Remove("shop_item_id");
            body["item_id"] = shopItemId?.DeepClone();
        }

        if (body.TryGetPropertyValue("purchase_num", out var purchaseNum) && !body.ContainsKey("item_num"))
        {
            body.Remove("purchase_num");
            body["item_num"] = purchaseNum?.DeepClone();
        }

        string[] required = route switch
        {
            "top" or "retire" or "shop_list" => [],
            "setting" => ["item_ids", "is_bgm_change"],
            "start" => ["minigame_koikoi_unit_id", "difficulty", "is_skip"],
            // Client round logs are mission-only metadata; malformed or absent
            // logs must not block the already-bounded currency settlement.
            "finish" => ["result"],
            "fixed_win_skip" => ["minigame_koikoi_unit_id", "skip_num"],
            "checkpoint" => ["tutorial_type", "checkpoint"],
            "shop_buy_item" => ["item_id", "item_num"],
            _ => throw Error("invalid_koikoi_route", "花札操作暂不可用。")
        };
        string[] allowed = route == "finish" ? ["result", "round_logs", "hand_card_list"] : required;
        if (required.Any(key => !body.ContainsKey(key)) ||
            body.Any(property => !allowed.Contains(property.Key)))
            throw Error("invalid_koikoi_request", "花札参数格式不正确，请重新进入。");
        // Stable field order: identity is already checked and must not change an
        // operation's replay key.
        return new JsonObject(body.OrderBy(property => property.Key, StringComparer.Ordinal)
            .Select(property => KeyValuePair.Create(property.Key, property.Value?.DeepClone())));
    }
}
