using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed class SpecializedGameplayShopService(
    IConfiguration configuration,
    RecoveredRaidCatalog raidCatalog,
    RecoveredTotalWarCatalog totalWarCatalog,
    SpecializedGameplayShopCatalog catalog,
    EquipmentCatalogService equipmentCatalog,
    EquipmentProgressionCatalog equipmentProgression,
    EquipmentProtocolProjection equipmentProjection,
    AlphaPlayableUnitCatalog units,
    UnitSkillLevelUpCatalog skills,
    IOptions<GameplayPublicationOptions> publication,
    TimeProvider clock,
    PostgresPlayerAssetStore? assets = null)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;

    public async Task<JsonObject> ExecuteAsync(FriendSession session, string route, JsonObject body,
        string? operationId, DateTimeOffset now, CancellationToken ct)
    {
        var isRaid = route is "raid_shop_list" or "raid_shop_buy_item";
        var isRescue = route is "rescue_shop_list" or "rescue_shop_buy_item";
        var isExpedition = route is "expedition_shop_list" or "expedition_shop_buy_item";
        var isMirror = route is "permanent_mirror_shop_list" or "permanent_mirror_shop_buy_item";
        var mirrorCategory = isMirror ? Number(body, "shop_category") : 0;
        if (isMirror && mirrorCategory is not (1 or 7 or 8))
            throw Error("invalid_specialized_shop_body", "镜子兑换商店分类无效。");
        if (isMirror && mirrorCategory == 8 && !new TubeJadePolicy(configuration).Available(session.UserId, clock.GetUtcNow()))
            throw Error("shop_item_not_available", "合缘管玉兑换尚未开放。");
        var isTotalWar = route is "totalwar_shop_list" or "totalwar_shop_buy_item";
        var isPermanent = isRescue || isExpedition || isMirror;
        var buying = route is "raid_shop_buy_item" or "totalwar_shop_buy_item" or "rescue_shop_buy_item" or "expedition_shop_buy_item" or "permanent_mirror_shop_buy_item";
        if (!isRaid && !isPermanent && !isTotalWar)
            throw Error("invalid_specialized_shop_route", "Invalid specialized shop route.");
        if (assets is null)
            throw Error("specialized_shop_storage_unavailable", "Gameplay shops require PostgreSQL storage.");

        var eventId = isPermanent ? 0 : Number(body, isRaid ? "raid_id" : "totalwar_id");
        var options = publication.Value;
        var calendar = !isRaid && !isPermanent && options.EnforceWindow && options.EnableTotalWarMonthlyCalendar;
        var raidCalendar = isRaid && options.EnforceWindow && options.EnableRaidMonthlyCalendar;
        var selectedId = isPermanent ? 0 : isRaid
            ? SpecializedGameplayPublicationResolver.CurrentRaidId(options, now, raidCatalog.RaidIds)
            : SpecializedGameplayPublicationResolver.CurrentTotalWarId(options, now, totalWarCatalog.ChronologicalTotalWarIds);
        if (!isPermanent && ((calendar ? eventId is < 1 or > 5 : raidCalendar ? eventId is < 1 or > RaidCalendar.PeriodCount : eventId != selectedId) || !(isRaid
                ? raidCatalog.TryGetRaid(eventId, out _)
                : totalWarCatalog.TryGetTotalWar(eventId, out _))))
            throw Error("specialized_shop_not_published", "This event shop is not published.");

        var groupId = isPermanent ? 0 : isRaid ? raidCatalog.Raid(eventId).EventGroupId
            : totalWarCatalog.TotalWar(eventId).EventGroupId;
        var shopItemId = buying ? Number(body, isPermanent ? "shop_item_id" : isRaid ? "raid_shop_item_id" : "totalwar_shop_item_id") : 0;
        var purchaseNum = buying ? Number(body, "purchase_num") : 0;
        if (isRescue && buying && Number(body, "shop_category") != SpecializedGameplayShopCatalog.RescuePointCategory)
            throw Error("invalid_specialized_shop_body", "The Rescue shop category is invalid.");
        if (isExpedition && buying && Number(body, "shop_category") != SpecializedGameplayShopCatalog.ExpeditionCategory)
            throw Error("invalid_specialized_shop_body", "The expedition shop category is invalid.");
        if (buying && (isTotalWar || isRaid) &&
            body.TryGetPropertyValue("request_id", out var requestId) && requestId is not null)
        {
            if (requestId is not JsonValue value || !value.TryGetValue<string>(out var id) ||
                !PlayerOperationIdPolicy.IsValid(id))
                throw Error("operation_id_invalid", "The shop request ID is invalid.");
            operationId = id;
        }
        if (buying && operationId is not null && (string.IsNullOrWhiteSpace(operationId) || operationId.Length > 128 ||
                operationId.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or ':' or '-'))))
            throw Error("missing_operation_id", "A valid shop operation ID is required.");

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, session.UserId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(connection, transaction, session, ct);

        // Share the existing permanent-commerce journal. Its projection trigger
        // recognizes this route and offer IDs uniquely identify each shop's stock.
        var operationRoute = "specialized/" + (isMirror
            ? route.Replace("permanent_mirror_shop", "expedition_shop", StringComparison.Ordinal)
            : route);
        var fingerprint = SpecializedGameplayShopPurchaseHistory.Fingerprint(eventId, shopItemId, purchaseNum);
        if (buying)
        {
            operationId = await PostgresNativeGameplayOperation.ResolveAsync(connection, transaction,
                session, isExpedition ? "expedition-shop" : isRescue ? "rescue" : isRaid ? "raid" : "totalwar", route,
                operationId, fingerprint, now, ct);
            var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction,
                session.UserId, operationRoute, operationId!, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                var replay = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
                await ShopPurchaseResponseCompatibility.RefreshStaminaAsync(replay, connection, transaction, session.UserId, now, ct);
                if (isRescue)
                    RescueFlowService.ProjectProfile(replay, await RescueFlowService.ReadProfileAsync(connection, transaction, session.UserId, ct));
                await transaction.CommitAsync(ct);
                return replay;
            }
            if (claim.Status == PostgresPlayerOperationClaimStatus.Failed)
            {
                var failure = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
                throw Error(claim.ErrorCode!, failure["mes"]!.GetValue<string>());
            }
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error(claim.Status == PostgresPlayerOperationClaimStatus.Conflict
                    ? "shop_request_conflict" : "shop_operation_in_progress", "The shop operation cannot be reused.");
        }

        // Stock repair belongs to the account, so preserve it even when a new
        // purchase is rejected and its mutation savepoint is rolled back.
        if (isTotalWar)
            await SpecializedGameplayShopPurchaseHistory.RestoreAsync(connection, transaction, session.UserId, catalog, ct);
        if (buying) await transaction.SaveAsync("shop_mutation", ct);
        try
        {
            var executionNow = clock.GetUtcNow();
            if (!isExpedition && !isMirror && !options.AllowsRequest(isRescue ? GameplayMode.Rescue : isRaid ? GameplayMode.Raid : GameplayMode.TotalWar, executionNow))
            {
                // The native shop requests several categories together. A closed Rescue
                // shelf must not reject the ordinary/daily shops in the same response.
                if (isRescue && !buying)
                {
                    var closed = BuildList([], new Dictionary<int, int>());
                    RescueFlowService.ProjectProfile(closed, await RescueFlowService.ReadProfileAsync(connection, transaction, session.UserId, ct));
                    await transaction.CommitAsync(ct);
                    return closed;
                }
                throw Error("gameplay_not_published", "This gameplay shop is currently closed.");
            }
            if (calendar)
            {
                now = executionNow;
                if (!TotalWarCalendar.Window(options, eventId).IsVisible(now))
                    throw Error("specialized_shop_not_published", "This event shop is not published.");
            }
            if (raidCalendar)
            {
                now = executionNow;
                if (!RaidCalendar.Window(options, eventId).IsVisible(now))
                    throw Error("specialized_shop_not_published", "This event shop is not published.");
            }
            if (isExpedition) now = executionNow;
            var offers = isMirror ? catalog.Offers.Where(o => o.ShopCategory == mirrorCategory && o.EquipmentId == 31050 && o.RewardType == 2501).ToArray()
                : isExpedition ? catalog.ForExpedition() : isRescue ? catalog.ForRescue() : isRaid ? catalog.ForRaid(eventId) : catalog.ForTotalWar(eventId);
            var windowStart = calendar ? TotalWarCalendar.Window(options, eventId).Start : options.StartsAtUtc;
            var windowEnd = calendar ? TotalWarCalendar.Window(options, eventId).BattleEnd : options.EndsAtUtc;
            var half = windowStart + TimeSpan.FromTicks((windowEnd - windowStart).Ticks / 2);
            var inSecondHalf = !isPermanent && !isRaid && (!options.EnforceWindow || now >= half);
            if (!inSecondHalf) offers = offers.Where(o => !o.SecondHalfOnly).ToArray();
            var resetIds = isExpedition ? offers.Where(o => o.ResetType == 1).Select(o => o.ShopItemId).ToArray()
                : inSecondHalf ? offers.Where(o => o.ResetInSecondHalf).Select(o => o.ShopItemId).ToArray() : [];
            var purchases = await ReadPurchasesAsync(connection, transaction, session.UserId,
                operationRoute.Replace("_list", "_buy_item", StringComparison.Ordinal), eventId, resetIds,
                isExpedition ? ExpeditionShopCatalog.DayStart(now) : half, ct,
                isRaid ? offers.Where(o => catalog.TryGet(o.ShopItemId, out var origin) && origin.RaidId != eventId)
                    .Select(o => o.ShopItemId).ToArray() : []);
            if (!buying)
            {
                var displayPurchases = new Dictionary<int, int>(purchases);
                if (offers.Any(o => o.RewardType == CharacterShopCatalog.UnitType))
                {
                    var current = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, session.UserId, ct);
                    foreach (var character in offers.Where(o => o.RewardType == CharacterShopCatalog.UnitType &&
                                 current.Units.Any(u => u.UnitId == o.EquipmentId)))
                        displayPurchases[character.ShopItemId] = character.Limit;
                }
                var result = BuildList(offers, displayPurchases);
                if (isRescue)
                    RescueFlowService.ProjectProfile(result, await RescueFlowService.ReadProfileAsync(connection, transaction, session.UserId, ct));
                if (!isPermanent)
                {
                    result[isRaid ? "user_raid_status" : "user_totalwar_status"] =
                        await ReadStatusAsync(connection, transaction, session.UserId, isRaid, eventId, ct);
                    result["user_events"] = await ReadEventProgressAsync(connection, transaction, session.UserId, groupId, ct);
                }
                await transaction.CommitAsync(ct);
                return result;
            }

            var offer = offers.SingleOrDefault(item => item.ShopItemId == shopItemId)
                ?? throw Error("shop_item_not_available", "The item does not belong to this published event shop.");
            if (isMirror && offer.ShopCategory != mirrorCategory)
                throw Error("shop_item_not_available", "商品不属于当前商店。");
            var alreadyPurchased = purchases.GetValueOrDefault(shopItemId);
            if (offer.RewardType == CharacterShopCatalog.UnitType)
            {
                var current = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, session.UserId, ct);
                if (current.Units.Any(u => u.UnitId == offer.EquipmentId))
                    throw Error("character_shop_already_owned", "已拥有该角色，无法重复兑换，不会扣除货币。");
                if (!units.TryGetUnit(offer.EquipmentId, out _))
                    throw Error("shop_reward_unavailable", "The exchange character is unavailable.");
            }
            if (!IsUnlocked(offer, offers, purchases))
                throw Error("shop_item_not_unlocked", "Exchange the preceding price tier first.");
            if (offer.Limit > 0 && purchaseNum > offer.Limit - alreadyPurchased)
                throw Error("shop_purchase_limit", "The shop purchase limit has been reached.");
            if (purchaseNum > int.MaxValue - alreadyPurchased)
                throw Error("shop_purchase_limit", "The native shop purchase count cannot accept this exchange.");
            var assetGrant = PlayerAssetPolicy.IsSupported(offer.RewardType, offer.EquipmentId);
            // Stackable grants perform one asset transaction regardless of quantity.
            // Unique equipment and pieces still require one insert per instance.
            if (!assetGrant && purchaseNum > 100)
                throw Error("invalid_specialized_shop_body", "At most 100 unique equipment or pieces are allowed per request.");
            if (offer.RewardType == 11012)
                await SpecializedGameplayFlowService.EnsureKaleidoscopeNotAssessedAsync(connection, transaction,
                    session.UserId, "totalwar", eventId, ct);
            var nativeItem = NativeItem(offer, checked(alreadyPurchased + purchaseNum));
            var cost = checked(offer.Price * purchaseNum);
            await SpendAsync(connection, transaction, session.UserId, eventId, groupId,
                offer.CurrencyType, offer.PaymentItemId, cost, now, ct);

            var equipments = new List<PlayerEquipmentRecord>();
            var pieces = new JsonArray();
            if (offer.RewardType == CharacterShopCatalog.UnitType)
                await CharacterShopService.GrantCharacterAsync(connection, transaction, session.UserId,
                    offer.EquipmentId, now, units, skills, ct);
            else if (assetGrant)
            {
                var key = "specialized-shop-grant:" + Convert.ToHexString(SHA256.HashData(
                    Encoding.UTF8.GetBytes(operationRoute + ":" + operationId)));
                var result = await assets.TransactInTransactionAsync(connection, transaction,
                    new(session.UserId, key, fingerprint, "specialized_shop", shopItemId,
                        [new(offer.RewardType, offer.EquipmentId, checked((long)offer.RewardAmount * purchaseNum))], "{}", now), ct);
                if (result.Status != PlayerAssetTransactionStatus.Completed)
                    throw Error("shop_asset_limit", "The inventory cannot accept this exchange.");
                if (offer.RewardType is PostgresRuinInventoryStore.ArtifactModuleAssortmentType or PostgresRuinInventoryStore.TreasureAssortmentType)
                    await PostgresRuinInventoryStore.RecordGrantsAsync(connection, transaction, session.UserId,
                        [new(offer.RewardType, offer.EquipmentId, checked((long)offer.RewardAmount * purchaseNum))], now, ct);
            }
            else if (offer.RewardType == 11012)
            {
                for (var i = 0; i < purchaseNum; i++)
                {
                    var piece = totalWarCatalog.CreatePiece(offer.EquipmentId, RandomNumberGenerator.GetInt32,
                        publication.Value.UseCompatiblePieceProfiles ? raidCatalog : null);
                    if (piece.TotalWarId != eventId)
                        throw Error("shop_item_not_available", "The piece belongs to another event.");
                    var auth = await SpecializedGameplayFlowService.InsertPieceAsync(connection, transaction,
                        "player_totalwar_pieces", "totalwar_id", "totalwar_piece_element_id", "totalwar_piece_effect_id",
                        session.UserId, eventId, piece.ElementId, piece.Rarity, piece.Cost, piece.EffectId,
                        piece.EffectSize, piece.EffectValue, now, ct);
                    pieces.Add(SpecializedGameplayFlowService.PieceJson(auth, eventId, piece.ElementId,
                        piece.Rarity, piece.Cost, piece.EffectId, piece.EffectSize, piece.EffectValue, "totalwar"));
                }
            }
            else if (offer.RewardType == 2501)
            {
                var grant = ResolveEquipmentGrant(offer.EquipmentId);
                for (var i = 0; i < purchaseNum; i++)
                {
                var equipment = await PostgresPlayerEquipmentStore.InsertAsync(connection, transaction,
                    session.UserId, offer.EquipmentId, now, ct);
                await using var update = new NpgsqlCommand("""
                    UPDATE player_equipments SET level=@level,exp=@exp,extended_count=@extended
                    WHERE user_id=@user AND auth_id=@auth;
                    """, connection, transaction);
                update.Parameters.AddWithValue("level", grant.Level);
                update.Parameters.AddWithValue("exp", grant.Exp);
                update.Parameters.AddWithValue("extended", grant.ExtendedCount);
                update.Parameters.AddWithValue("user", session.UserId);
                update.Parameters.AddWithValue("auth", equipment.AuthId);
                await update.ExecuteNonQueryAsync(ct);
                equipments.Add(equipment with { Level = grant.Level, Exp = grant.Exp, ExtendedCount = grant.ExtendedCount });
                }
            }
            else throw Error("shop_reward_unavailable", "The exchange reward is unavailable.");

            var afterCount = checked(alreadyPurchased + purchaseNum);
            var response = new JsonObject
            {
                ["shop_item"] = nativeItem,
                ["daily_item"] = null,
                ["event_item"] = null,
                ["shop_category"] = offer.ShopCategory.ToString(CultureInfo.InvariantCulture),
                ["purchase_num"] = purchaseNum.ToString(CultureInfo.InvariantCulture),
                ["user_limit_items"] = new JsonArray(LimitItem(offer, afterCount)),
                ["user_equipments"] = equipmentProjection.Build(equipments)
            };
            var balances = await assets.ReadInTransactionAsync(connection, transaction, session.UserId, false, ct);
            response["user_items"] = PlayerProtocolProjection.BuildUserItems(balances);
            if (isMirror) response["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(balances);
            response["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(balances.GrowthEquipments
                .Select(item => new PlayerGrowthEquipmentRecord(checked((int)item.EquipmentId), item.Amount)).ToArray());
            if (offer.RewardType == PostgresRuinInventoryStore.TreasureAssortmentType)
                response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(balances);
            if (offer.RewardType == PostgresRuinInventoryStore.ArtifactModuleAssortmentType)
                response["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(balances,
                    await PostgresRuinInventoryStore.ReadInTransactionAsync(connection, transaction, session.UserId, ct));
            if (pieces.Count > 0) response["user_totalwar_pieces"] = pieces;
            var player = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, session.UserId, ct);
            if (player is not null) response["user_status"] = PlayerProtocolProjection.BuildUserStatus(player, now, assets: balances);
            if (offer.RewardType == CharacterShopCatalog.UnitType)
                await CharacterShopService.RefreshUnitsAsync(connection, transaction, session.UserId, response, ct);
            await ShopPurchaseResponseCompatibility.RefreshStaminaAsync(response, connection, transaction, session.UserId, now, ct);
            if (isRescue)
                RescueFlowService.ProjectProfile(response, await RescueFlowService.ReadProfileAsync(connection, transaction, session.UserId, ct));
            else if (!isPermanent)
            {
                response[isRaid ? "user_raid_status" : "user_totalwar_status"] =
                    await ReadStatusAsync(connection, transaction, session.UserId, isRaid, eventId, ct);
                response["user_events"] = await ReadEventProgressAsync(connection, transaction, session.UserId, groupId, ct);
            }
            await AuditAsync(connection, transaction, session.UserId, operationRoute, operationId!, offer, cost, purchaseNum, assetGrant, now, ct);
            await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, session.UserId,
                operationRoute, operationId!, fingerprint, response.ToJsonString(), now, ct);
            await transaction.CommitAsync(ct);
            return response;
        }
        catch (ProtocolException exception) when (buying)
        {
            await transaction.RollbackAsync("shop_mutation", ct);
            var failure = new JsonObject { ["code"] = exception.Code, ["mes"] = exception.Message };
            await PostgresPlayerOperationStore.FailAsync(connection, transaction, session.UserId,
                operationRoute, operationId!, fingerprint, failure.ToJsonString(), exception.Code, now, ct);
            await transaction.CommitAsync(ct);
            throw;
        }
    }

    private JsonObject BuildList(IReadOnlyList<SpecializedGameplayShopOffer> offers, IReadOnlyDictionary<int, int> purchases) => new()
    {
        ["shop"] = new JsonObject
        {
            ["items"] = new JsonArray(offers.Where(offer => IsUnlocked(offer, offers, purchases))
                .Select(offer => (JsonNode)NativeItem(offer, purchases.GetValueOrDefault(offer.ShopItemId))).ToArray()),
            ["user_limit_items"] = new JsonArray(offers.Select(offer => (JsonNode)LimitItem(offer, purchases.GetValueOrDefault(offer.ShopItemId))).ToArray()),
            ["enable_item_ids"] = new JsonArray(offers.Where(offer => IsUnlocked(offer, offers, purchases) &&
                    (offer.Limit == 0 || purchases.GetValueOrDefault(offer.ShopItemId) < offer.Limit))
                .Select(offer => (JsonNode)offer.ShopItemId.ToString(CultureInfo.InvariantCulture)).ToArray())
        },
        ["daily_shop"] = EmptySection(),
        ["event_shop"] = EmptySection()
    };

    private JsonObject NativeItem(SpecializedGameplayShopOffer offer, int purchasedCount)
    {
        var eventGroupId = offer.TotalWarId is { } totalwarId ? totalWarCatalog.TotalWar(totalwarId).EventGroupId
            : offer.RaidId is { } raidId ? raidCatalog.Raid(raidId).EventGroupId : 0;
        var description = offer.EquipmentId == 31050
            ? "兑换获得成为我的道标。每账号在本商店永久限兑换1面，不随每日或活动重置。"
            : offer.ShopCategory == SpecializedGameplayShopCatalog.ExpeditionCategory
            ? ExpeditionShopCatalog.Description(offer) : null;
        if (offer.RewardType == CharacterShopCatalog.UnitType)
        {
            var item = offer.ToNativeItem(purchasedCount, description:
                $"兑换获得{offer.Label}。每账号永久限兑换一次，不随每日或活动重置；已拥有不可兑换。", eventGroupId: eventGroupId);
            item["shop_item_id"] = offer.ShopItemId.ToString(CultureInfo.InvariantCulture);
            item["description_detail"] = string.Empty;
            item["bought_count"] = purchasedCount.ToString(CultureInfo.InvariantCulture);
            item["enable_item"] = purchasedCount >= offer.Limit ? "0" : "1";
            return item;
        }
        if (offer.RewardType != 2501) return offer.ToNativeItem(purchasedCount, description: description, eventGroupId: eventGroupId);
        var equipment = equipmentCatalog.GetProjection().Items.SingleOrDefault(item => item.Id == offer.EquipmentId)
            ?? throw Error("shop_equipment_unavailable", "The shop equipment Master is unavailable.");
        return offer.ToNativeItem(purchasedCount, offer.EquipmentId == 31050 ? offer.Label : equipment.Name,
            description is null ? equipment.Description : description + "\n" + equipment.Description,
            ShopImagePathPolicy.ForWire(equipment.ImagePath, 2501), eventGroupId);
    }

    private static bool IsUnlocked(SpecializedGameplayShopOffer offer, IReadOnlyList<SpecializedGameplayShopOffer> offers,
        IReadOnlyDictionary<int, int> purchases) => !offer.RequiresItemId.HasValue ||
        purchases.GetValueOrDefault(offer.RequiresItemId.Value) >= offers.Single(item => item.ShopItemId == offer.RequiresItemId).Limit;

    internal static JsonObject LimitItem(SpecializedGameplayShopOffer offer, int count) => new()
    {
        ["shop_item_id"] = offer.ShopItemId.ToString(CultureInfo.InvariantCulture),
        ["minigame_shop_item_id"] = "0",
        ["raid_shop_item_id"] = offer.RaidId.HasValue ? offer.ShopItemId.ToString(CultureInfo.InvariantCulture) : "0",
        ["totalwar_shop_item_id"] = offer.TotalWarId.HasValue ? offer.ShopItemId.ToString(CultureInfo.InvariantCulture) : "0",
        ["count"] = count.ToString(CultureInfo.InvariantCulture)
    };

    private static JsonObject EmptySection() => new()
    {
        ["items"] = new JsonArray(), ["user_limit_items"] = new JsonArray(), ["enable_item_ids"] = new JsonArray()
    };

    internal (int Level, int Exp, int ExtendedCount) ResolveEquipmentGrant(int equipmentId)
    {
        var definition = equipmentProgression.Equipments.SingleOrDefault(item => item.EquipmentId == equipmentId)
            ?? throw Error("shop_equipment_unavailable", "The shop equipment progression Master is unavailable.");
        if (definition.Rarity is not (2 or 3))
            throw Error("shop_equipment_unavailable", "The recovered shop mirror has an unsupported rarity.");
        // Preserve existing gold-mirror grants; silver mirrors use their native maximum (40).
        var level = definition.Rarity == 3 ? 50 : 40;
        var step = equipmentProgression.ExtendSteps.FirstOrDefault(item => item.Rarity == definition.Rarity &&
            item.LevelLimit == level && item.SkillLevel1 == 2 && item.SkillLevel2 == (definition.Rarity == 3 ? 2 : 1))
            ?? throw Error("shop_equipment_unavailable", "The recovered shop mirror has no supported progression state.");
        return (level, equipmentProgression.Levels.Single(item => item.Level == level).CumulativeExp, step.ExtendedCount);
    }

    internal static async Task<Dictionary<int, int>> ReadPurchasesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, string route, int eventId, int[] resetIds,
        DateTimeOffset resetAt, CancellationToken ct, int[]? inheritedIds = null)
    {
        // Account stock facts survive replay-payload expiry. Only the partial
        // UTC day at a reset boundary needs the indexed structured lines.
        await using var command = new NpgsqlCommand("""
            SELECT shop_item_id, SUM(CASE WHEN shop_item_id=ANY(@reset_ids)
                THEN commerce_shop_count_window(user_id,route,kind,event_key,shop_item_id,@reset_at,NULL)
                ELSE purchase_count END)::integer
            FROM commerce_shop_purchase_totals
            WHERE user_id=@user AND route=@route AND kind='specialized'
              AND (event_key=@event OR shop_item_id=ANY(@inherited_ids))
            GROUP BY shop_item_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("event", eventId.ToString(CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("reset_ids", resetIds);
        command.Parameters.AddWithValue("reset_at", resetAt);
        command.Parameters.AddWithValue("inherited_ids", inheritedIds ?? []);
        var result = new Dictionary<int, int>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) result.Add(reader.GetInt32(0), reader.GetInt32(1));
        return result;
    }

    internal static async Task SpendAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long userId, int eventId, int groupId, int currency, int paymentItemId, long cost, DateTimeOffset now, CancellationToken ct)
    {
        if (currency == SpecializedGameplayShopCatalog.RescuePointAssortmentType)
        {
            // Preserve a profile-only balance when the canonical asset row has
            // not yet been created. An existing asset row is authoritative.
            await using var seed = new NpgsqlCommand("""
                INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
                SELECT user_id,1040,0,rescue_point,@now FROM player_rescue_profiles WHERE user_id=@user
                ON CONFLICT(user_id,assortment_type,asset_id) DO NOTHING;
                """, connection, transaction);
            seed.Parameters.AddWithValue("user", userId);
            seed.Parameters.AddWithValue("now", now);
            await seed.ExecuteNonQueryAsync(ct);
        }
        var sql = currency switch
        {
            SpecializedGameplayShopCatalog.RaidEventPointAssortmentType or SpecializedGameplayShopCatalog.TotalWarEventPointAssortmentType => """
                UPDATE player_event_progress SET event_point=event_point-@cost,updated_at=@now
                WHERE user_id=@user AND event_group_id=@id AND event_point>=@cost;
                """,
            SpecializedGameplayShopCatalog.RaidPointAssortmentType => """
                UPDATE player_raid_statuses SET raid_point=raid_point-@cost,updated_at=@now
                WHERE user_id=@user AND raid_id=@id AND raid_point>=@cost;
                """,
            SpecializedGameplayShopCatalog.TotalWarPointAssortmentType => """
                UPDATE player_totalwar_statuses SET totalwar_point=totalwar_point-@cost,updated_at=@now
                WHERE user_id=@user AND totalwar_id=@id AND totalwar_point>=@cost;
                """,
            SpecializedGameplayShopCatalog.TotalWarAnotherPointAssortmentType => """
                UPDATE player_totalwar_statuses SET another_point=another_point-@cost,updated_at=@now
                WHERE user_id=@user AND totalwar_id=@id AND another_point>=@cost;
                """,
            SpecializedGameplayShopCatalog.RescuePointAssortmentType => """
                UPDATE player_asset_balances SET amount=amount-@cost,updated_at=@now
                WHERE user_id=@user AND assortment_type=1040 AND asset_id=0 AND amount>=@cost;
                """,
            PlayerAssetPolicy.ConquestPointAssortmentType or 2201 or 1101 or 9000 or 1050 => """
                UPDATE player_asset_balances SET amount=amount-@cost,updated_at=@now
                WHERE user_id=@user AND assortment_type=@currency AND asset_id=@payment AND amount>=@cost;
                """,
            _ => throw Error("shop_currency_unavailable", "The shop currency is unsupported.")
        };
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("id", currency is SpecializedGameplayShopCatalog.RaidEventPointAssortmentType or
            SpecializedGameplayShopCatalog.TotalWarEventPointAssortmentType ? groupId : eventId);
        command.Parameters.AddWithValue("cost", cost);
        command.Parameters.AddWithValue("currency", currency);
        command.Parameters.AddWithValue("payment", paymentItemId);
        command.Parameters.AddWithValue("now", now);
        if (await command.ExecuteNonQueryAsync(ct) != 1)
            throw Error("shop_insufficient_point", "The shop point balance is insufficient.");
        if (currency == SpecializedGameplayShopCatalog.RescuePointAssortmentType)
        {
            await using var sync = new NpgsqlCommand("""
                INSERT INTO player_rescue_profiles(user_id,rescue_point,updated_at)
                SELECT user_id,amount,@now FROM player_asset_balances
                WHERE user_id=@user AND assortment_type=1040 AND asset_id=0
                ON CONFLICT(user_id) DO UPDATE SET rescue_point=EXCLUDED.rescue_point,updated_at=EXCLUDED.updated_at;
                """, connection, transaction);
            sync.Parameters.AddWithValue("user", userId);
            sync.Parameters.AddWithValue("now", now);
            await sync.ExecuteNonQueryAsync(ct);
        }
    }

    internal static async Task<JsonObject> ReadStatusAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, bool isRaid, int eventId, CancellationToken ct)
    {
        var keys = isRaid
            ? new[] { "status", "raid_point", "total_raid_point" }
            : new[] { "status", "checked_event_phase", "total_totalwar_point", "totalwar_point", "total_another_point", "another_point", "total_score_36_25", "total_score_24_13", "total_score_12_1" };
        await using var command = new NpgsqlCommand($"SELECT {string.Join(',', keys)} FROM {(isRaid ? "player_raid_statuses" : "player_totalwar_statuses")} WHERE user_id=@user AND {(isRaid ? "raid_id" : "totalwar_id")}=@id;", connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("id", eventId);
        var result = new JsonObject { [isRaid ? "raid_id" : "totalwar_id"] = eventId.ToString(CultureInfo.InvariantCulture) };
        await using var reader = await command.ExecuteReaderAsync(ct);
        var found = await reader.ReadAsync(ct);
        for (var i = 0; i < keys.Length; i++)
            result[keys[i]] = found ? Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) : "0";
        if (!isRaid)
        {
            result["total_score"] = new JsonObject
            {
                ["chunk_36_25"] = result["total_score_36_25"]!.DeepClone(),
                ["chunk_24_13"] = result["total_score_24_13"]!.DeepClone(),
                ["chunk_12_1"] = result["total_score_12_1"]!.DeepClone()
            };
            result.Remove("total_score_36_25"); result.Remove("total_score_24_13"); result.Remove("total_score_12_1");
        }
        return result;
    }

    internal static async Task<JsonArray> ReadEventProgressAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long userId, int groupId, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("SELECT event_point,total_event_point FROM player_event_progress WHERE user_id=@user AND event_group_id=@group;", connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("group", groupId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var found = await reader.ReadAsync(ct);
        return new JsonArray(new JsonObject
        {
            ["event_group_id"] = groupId.ToString(CultureInfo.InvariantCulture),
            ["status"] = EventProgressProtocolProjection.ActiveCompatibilityStatus,
            ["event_point"] = (found ? reader.GetInt64(0) : 0).ToString(CultureInfo.InvariantCulture),
            ["total_event_point"] = (found ? reader.GetInt64(1) : 0).ToString(CultureInfo.InvariantCulture)
        });
    }

    private static async Task AuditAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long userId, string route, string operationId, SpecializedGameplayShopOffer offer, long cost,
        int purchaseNum, bool grantRecorded, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            VALUES(@user,@debit,'specialized_shop',@item,@currency,@payment,-@cost,@now);
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT @user,@grant,'specialized_shop',@item,@type,@equipment,@num,@now WHERE NOT @recorded;
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        command.Parameters.AddWithValue("debit", route + ":" + operationId + ":debit");
        command.Parameters.AddWithValue("grant", route + ":" + operationId + ":grant");
        command.Parameters.AddWithValue("item", offer.ShopItemId);
        command.Parameters.AddWithValue("currency", offer.CurrencyType);
        command.Parameters.AddWithValue("payment", offer.PaymentItemId);
        command.Parameters.AddWithValue("equipment", offer.EquipmentId);
        command.Parameters.AddWithValue("type", offer.RewardType);
        command.Parameters.AddWithValue("recorded", grantRecorded);
        command.Parameters.AddWithValue("cost", cost);
        command.Parameters.AddWithValue("num", purchaseNum);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    internal static int Number(JsonObject body, string key)
    {
        var value = body[key];
        if (value is JsonValue scalar && ((scalar.TryGetValue<int>(out var number) && number > 0) ||
                scalar.TryGetValue<string>(out var text) && int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0))
            return number;
        throw Error("invalid_specialized_shop_body", $"A positive {key} is required.");
    }

    private static ProtocolException Error(string code, string message) => new(code, message);
}
