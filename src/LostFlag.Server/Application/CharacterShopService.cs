using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed record CharacterShopEventBinding(
    EventReleaseDeployment Deployment, EventShopRevision Revision, Guid? ContentRevisionId);

/// <summary>Character offers extend existing shelves without changing their item economy.</summary>
internal sealed class CharacterShopService(
    IConfiguration configuration, CharacterShopCatalog catalog, AlphaPlayableUnitCatalog units,
    UnitSkillLevelUpCatalog skills, ShopFlowService shops, IPlayerStaminaReader staminaReader,
    CompatibilityClock compatibilityClock, IOptions<LostFlagOptions> options, TimeProvider clock,
    IOptions<GameplayPublicationOptions> publication, RecoveredTotalWarCatalog totalWars, RecoveredRaidCatalog raids,
    PostgresPlayerAssetStore? assets = null)
{
    private const string BuyRoute = "character-shop/buy";
    private const string EntitlementRoute = "character-shop/entitlement";
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ?? string.Empty;
    private readonly TubeJadePolicy tubeJade = new(configuration);

    internal async Task AppendAsync(ProtocolRequest request, JsonObject body, CancellationToken ct, int totalWarId = 0, int raidId = 0)
    {
        if (catalog.Offers.Count == 0 || assets is null) return;
        var player = request.Player ?? throw Error("unauthorized", "请重新登录。");
        var categories = raidId > 0 ? new HashSet<int> { 201 } : totalWarId > 0 ? new HashSet<int> { 301 } : request.Body["shop_categories"]!.AsArray()
            .Select(value => int.Parse(value!.ToString(), CultureInfo.InvariantCulture)).Where(c => c is not (201 or 301)).ToHashSet();
        var now = clock.GetUtcNow();
        var offers = catalog.Offers.Where(o => categories.Contains(o.Category) &&
            (o.Category != TubeJadePolicy.Category || tubeJade.Available(player.UserId, now)) &&
            (o.Category != 301 || o.TotalWarId == totalWarId && TotalWarAvailable(totalWarId, now)) &&
            (o.Category != 201 || o.RaidId == raidId && RaidAvailable(raidId, now))).ToArray();
        var events = new Dictionary<int, CharacterShopEventBinding?>();
        foreach (var group in offers.Where(o => o.Category == 5).Select(o => o.EventGroupId).Distinct())
            events[group] = await shops.ResolveCharacterShopEventAsync(group, ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        var owned = new HashSet<int>();
        var bought = new HashSet<int>();
        await using (var query = new NpgsqlCommand("SELECT unit_id FROM player_units WHERE user_id=@user;", connection))
        {
            query.Parameters.AddWithValue("user", player.UserId);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) owned.Add(reader.GetInt32(0));
        }
        await using (var query = new NpgsqlCommand("SELECT operation_id FROM player_operations WHERE user_id=@user AND route=@route AND state='completed';", connection))
        {
            query.Parameters.AddWithValue("user", player.UserId);
            query.Parameters.AddWithValue("route", EntitlementRoute);
            await using var reader = await query.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
                if (int.TryParse(reader.GetString(0).Replace("offer:", "", StringComparison.Ordinal), out var id)) bought.Add(id);
        }
        var positions = new Dictionary<string, int>();
        foreach (var offer in offers.OrderBy(o => o.SortNo).ThenBy(o => o.Id))
        {
            var binding = offer.Category == 5 ? events[offer.EventGroupId] : null;
            if (offer.Category == 5 && binding is null) continue;
            var scheduled = ScheduledOffer(offer, binding);
            if (!scheduled.AvailableAt(now)) continue;
            var unavailable = owned.Contains(offer.UnitId) || bought.Contains(offer.Id);
            var sectionName = offer.Category == 5 ? "event_shop" : "shop";
            var section = body[sectionName]!.AsObject();
            var position = positions.GetValueOrDefault(sectionName);
            section["items"]!.AsArray().Insert(position, NativeItem(scheduled, unavailable, binding));
            positions[sectionName] = position + 1;
            section["user_limit_items"]!.AsArray().Add(LimitItem(offer, unavailable));
            if (!unavailable) section["enable_item_ids"]!.AsArray().Add(
                (JsonNode?)JsonValue.Create(offer.Id.ToString(CultureInfo.InvariantCulture)));
        }
    }

    internal async Task<FlowResponse> BuyAsync(ProtocolRequest request, CancellationToken ct, bool totalWar = false, bool raid = false)
    {
        if (!request.IsEncrypted || request.Player is not { IsCreated: true })
            throw Error("unauthorized", "请重新登录。");
        if (assets is null) throw Error("character_shop_storage_unavailable", "角色兑换需要持久化存储。");
        var player = request.Player ?? throw Error("unauthorized", "请重新登录。");
        if (totalWar && raid) throw new InvalidOperationException("Ambiguous character shop mode.");
        var id = Number(request.Body, raid ? "raid_shop_item_id" : totalWar ? "totalwar_shop_item_id" : "shop_item_id");
        var category = raid ? 201 : totalWar ? 301 : Number(request.Body, "shop_category");
        var totalWarId = totalWar ? Number(request.Body, "totalwar_id") : 0;
        var raidId = raid ? Number(request.Body, "raid_id") : 0;
        if (!totalWar && !raid && category is 201 or 301)
            throw Error("character_shop_unavailable", "请从对应玩法商店兑换。");
        var quantity = Number(request.Body, "purchase_num");
        if (!CharacterShopCatalog.IsCharacterOfferId(id) || quantity != 1)
            throw Error("invalid_character_shop_quantity", "每次只能兑换一名角色。");
        var operationId = request.OperationId;
        if (request.Body.TryGetPropertyValue("request_id", out var posted) && posted is not null)
        {
            if (posted is not JsonValue value || !value.TryGetValue<string>(out operationId))
                throw Error("operation_id_invalid", "兑换请求编号无效。");
        }
        if (operationId is not null && !PlayerOperationIdPolicy.IsValid(operationId))
            throw Error("operation_id_invalid", "兑换请求编号无效。");
        var session = new FriendSession(player.UserId, request.Header.AccessToken, request.Header.SessionId, player.DeviceUuid);
        var fingerprint = $"character-shop-v1:{category}:{id}:{quantity}" + (raid ? $":raid:{raidId}" : totalWar ? $":totalwar:{totalWarId}" : "");
        var now = clock.GetUtcNow();
        // Read stamina before holding the economy lock, matching the existing shop flow.
        var stamina = await staminaReader.GetStaminaAsync(player.UserId, ct);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, player.UserId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(connection, transaction, session, ct);
        operationId = await PostgresNativeGameplayOperation.ResolveAsync(connection, transaction, session,
            "character-shop", BuyRoute, operationId, fingerprint, now, ct);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, player.UserId,
            BuyRoute, operationId, fingerprint, now, ct);
        if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            var replay = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
            // Like招募, user_units replaces the complete cache, including later acquisitions.
            await RefreshUnitsAsync(connection, transaction, player.UserId, replay, ct);
            if (category == TubeJadePolicy.Category || id == JourneyTokenShop.JourneyOffer)
            {
                var latest = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, player.UserId, ct);
                var currentBalances = await assets.ReadInTransactionAsync(connection, transaction, player.UserId, false, ct);
                replay["user_status"] = PlayerProtocolProjection.BuildUserStatus(latest, compatibilityClock.Now,
                    stamina: stamina, assets: currentBalances, playerRank: options.Value.CompatibilityPlayerRank);
                replay["user_items"] = PlayerProtocolProjection.BuildUserItems(latest, currentBalances, JourneyTokenShop.Changed(id));
                replay["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(currentBalances);
            }
            await transaction.CommitAsync(ct);
            return new(replay, player);
        }
        if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            throw Error("character_shop_request_conflict", "此请求编号已用于其他兑换。");
        var offer = catalog.Find(id);
        if (offer is null || offer.Category != category || offer.TotalWarId != totalWarId || offer.RaidId != raidId)
            throw Error("character_shop_unavailable", "该角色兑换商品未开放。");
        // The request may have waited for a lock; the database clock decides expiry.
        now = await DatabaseNowAsync(connection, transaction, ct);
        if (category == TubeJadePolicy.Category && !tubeJade.Available(player.UserId, now))
            throw Error("character_shop_unavailable", "合缘管玉兑换尚未开放。");
        if (totalWar && !TotalWarAvailable(totalWarId, now))
            throw Error("character_shop_unavailable", "该封灭战兑换尚未开放或已经结束。");
        if (raid && !RaidAvailable(raidId, now))
            throw Error("character_shop_unavailable", "该调伏战兑换尚未开放或已经结束。");
        CharacterShopEventBinding? binding = null;
        if (category == 5)
        {
            binding = await shops.ResolveCharacterShopEventAsync(offer.EventGroupId, ct)
                ?? throw Error("character_shop_unavailable", "该活动兑换尚未开放或已经结束。");
            if (await PostgresEventShopStore.ReadCurrentDeploymentStartForUpdateAsync(connection, transaction,
                    binding.Deployment.DeploymentId, offer.EventGroupId, binding.Revision.RevisionId,
                    binding.ContentRevisionId, ct) is null)
                throw Error("character_shop_unavailable", "该活动兑换已经结束。");
            now = await DatabaseNowAsync(connection, transaction, ct);
        }
        offer = ScheduledOffer(offer, binding);
        if (!offer.AvailableAt(now)) throw Error("character_shop_unavailable", "该角色兑换不在开放时间内。");
        var current = await PostgresPlayerStore.ReadInTransactionAsync(connection, transaction, player.UserId, ct);
        if (current.Units.Any(u => u.UnitId == offer.UnitId))
            throw Error("character_shop_already_owned", "已拥有该角色，无法重复兑换，不会扣除货币。");
        var entitlementId = $"offer:{offer.Id}";
        var entitlement = await PostgresPlayerOperationStore.ClaimAsync(connection, transaction, player.UserId,
            EntitlementRoute, entitlementId, entitlementId, now, ct);
        if (entitlement.Status != PostgresPlayerOperationClaimStatus.Started)
            throw Error("character_shop_limit", "此角色商品每个账号限兑换一次。");
        PlayerEventProgressState? progress = null;
        if (offer.PaymentType == 9102)
        {
            await using var debit = new NpgsqlCommand("""
                UPDATE player_event_progress SET event_point=event_point-@cost,updated_at=@now
                WHERE user_id=@user AND event_group_id=@group AND event_point>=@cost
                RETURNING event_point,total_event_point;
                """, connection, transaction);
            debit.Parameters.AddWithValue("cost", offer.Price);
            debit.Parameters.AddWithValue("now", now);
            debit.Parameters.AddWithValue("user", player.UserId);
            var family = LaunchEventMissionCatalog.ResolveMissionFamily(offer.EventGroupId);
            debit.Parameters.AddWithValue("group", family);
            await using var reader = await debit.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw Error("character_shop_insufficient_currency", "活动积分不足。");
            progress = new(family, reader.GetInt64(0), reader.GetInt64(1));
        }
        else if (totalWar || raid)
        {
            await SpecializedGameplayShopService.SpendAsync(connection, transaction, player.UserId,
                raid ? raidId : totalWarId, raid ? raids.Raid(raidId).EventGroupId : totalWars.TotalWar(totalWarId).EventGroupId,
                offer.PaymentType, 0, offer.Price, now, ct);
            await using var ledger = new NpgsqlCommand("""
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user,@source,'character_shop',@offer,@currency,0,-@cost,@now),
                      (@user,@grant,'character_shop',@offer,2102,@unit,1,@now);
                """, connection, transaction);
            ledger.Parameters.AddWithValue("user", player.UserId);
            ledger.Parameters.AddWithValue("source", BuyRoute + ":" + operationId + ":debit");
            ledger.Parameters.AddWithValue("grant", BuyRoute + ":" + operationId + ":grant");
            ledger.Parameters.AddWithValue("offer", offer.Id);
            ledger.Parameters.AddWithValue("unit", offer.UnitId);
            ledger.Parameters.AddWithValue("cost", offer.Price);
            ledger.Parameters.AddWithValue("currency", offer.PaymentType);
            ledger.Parameters.AddWithValue("now", now);
            await ledger.ExecuteNonQueryAsync(ct);
        }
        else
        {
            var paid = await assets.TransactInTransactionAsync(connection, transaction,
                new(player.UserId, $"character-shop:{Guid.NewGuid():N}", fingerprint, "character_shop", id,
                    [new(offer.PaymentType, offer.PaymentId, -offer.Price)], "{}", now), ct);
            if (paid.Status != PlayerAssetTransactionStatus.Completed)
                throw Error("character_shop_insufficient_currency", "兑换所需的货币或道具不足。");
        }
        await GrantCharacterAsync(connection, transaction, player.UserId, offer.UnitId, now, units, skills, ct);
        var balances = await assets.ReadInTransactionAsync(connection, transaction, player.UserId, false, ct);
        var item = NativeItem(offer, true, binding);
        var response = ShopPurchaseResponseCompatibility.EnsureShopItem(new JsonObject
        {
            ["shop_item"] = category == 5 ? null : item.DeepClone(),
            ["daily_item"] = null, ["event_item"] = category == 5 ? item.DeepClone() : null,
            ["shop_category"] = category.ToString(CultureInfo.InvariantCulture), ["purchase_num"] = "1",
            ["user_limit_items"] = new JsonArray(LimitItem(offer, true)),
            ["user_status"] = PlayerProtocolProjection.BuildUserStatus(current, compatibilityClock.Now,
                stamina: stamina, assets: balances, playerRank: options.Value.CompatibilityPlayerRank),
            ["user_items"] = PlayerProtocolProjection.BuildUserItems(current, balances, JourneyTokenShop.Changed(id)),
            ["user_deposit_amount"] = PlayerProtocolProjection.BuildUserDepositAmount(balances)
        });
        if (progress is not null) response["user_events"] = EventProgressProtocolProjection.BuildUserEvents([progress]);
        if (totalWar)
        {
            response["user_totalwar_status"] = await SpecializedGameplayShopService.ReadStatusAsync(
                connection, transaction, player.UserId, false, totalWarId, ct);
            response["user_events"] = await SpecializedGameplayShopService.ReadEventProgressAsync(
                connection, transaction, player.UserId, totalWars.TotalWar(totalWarId).EventGroupId, ct);
        }
        if (raid)
        {
            response["user_raid_status"] = await SpecializedGameplayShopService.ReadStatusAsync(
                connection, transaction, player.UserId, true, raidId, ct);
            response["user_events"] = await SpecializedGameplayShopService.ReadEventProgressAsync(
                connection, transaction, player.UserId, raids.Raid(raidId).EventGroupId, ct);
        }
        await RefreshUnitsAsync(connection, transaction, player.UserId, response, ct);
        var receipt = response.ToJsonString();
        // The entitlement receipt also freezes the price, target and icon used in this sale.
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, player.UserId,
            EntitlementRoute, entitlementId, entitlementId, receipt, now, ct);
        await PostgresPlayerOperationStore.CompleteAsync(connection, transaction, player.UserId,
            BuyRoute, operationId, fingerprint, receipt, now, ct);
        await transaction.CommitAsync(ct);
        return new(response, current);
    }

    private bool TotalWarAvailable(int id, DateTimeOffset now)
    {
        var p = publication.Value;
        if (!totalWars.TryGetTotalWar(id, out _) || !p.AllowsRequest(GameplayMode.TotalWar, now)) return false;
        return p.EnforceWindow && p.EnableTotalWarMonthlyCalendar
            ? id is >= 1 and <= TotalWarCalendar.PeriodCount && TotalWarCalendar.Window(p, id).IsVisible(now)
            : id == p.TotalWarId;
    }

    private bool RaidAvailable(int id, DateTimeOffset now)
    {
        var p = publication.Value;
        if (!raids.TryGetRaid(id, out _) || !p.AllowsRequest(GameplayMode.Raid, now)) return false;
        return p.EnforceWindow && p.EnableRaidMonthlyCalendar
            ? id is >= 1 and <= RaidCalendar.PeriodCount && RaidCalendar.Window(p, id).IsVisible(now)
            : id == p.RaidId;
    }

    private static async Task<DateTimeOffset> DatabaseNowAsync(NpgsqlConnection c, NpgsqlTransaction t, CancellationToken ct)
    {
        await using var time = new NpgsqlCommand("SELECT clock_timestamp();", c, t);
        return new DateTimeOffset(((DateTime)(await time.ExecuteScalarAsync(ct))!).ToUniversalTime());
    }

    internal static async Task GrantCharacterAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long userId, int unitId, DateTimeOffset now, AlphaPlayableUnitCatalog units, UnitSkillLevelUpCatalog skills, CancellationToken ct)
    {
        if (!units.TryGetUnit(unitId, out var unit) || unit is null)
            throw new InvalidOperationException("The character shop unit catalog is unavailable.");
        await using var insert = new NpgsqlCommand("""
            INSERT INTO player_units(user_id,unit_id,got_at,level,exp,promotion_level,unit_rank,
                skill_max_step,is_view_promotion,synonym_max_hp,synonym_attack)
            VALUES(@user,@unit,@now,1,0,0,@rank,@step,FALSE,0,0);
            """, connection, transaction);
        insert.Parameters.AddWithValue("user", userId);
        insert.Parameters.AddWithValue("unit", unit.UnitId);
        insert.Parameters.AddWithValue("now", now);
        insert.Parameters.AddWithValue("rank", unit.BasicRank);
        insert.Parameters.AddWithValue("step", CompatibilityPlayerDefaults.StarterSkillMaxStep);
        if (await insert.ExecuteNonQueryAsync(ct) != 1) throw new InvalidOperationException("Character grant failed.");
        await PostgresNormalGachaAlphaStore.InsertInitialSkillsAsync(connection, transaction, userId,
            unit, unit.BasicRank, now, skills, ct);
    }

    internal static async Task RefreshUnitsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body, CancellationToken ct)
    {
        var player = await PostgresPlayerStore.ReadInTransactionAsync(c, t, user, ct);
        var skillRows = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct);
        body["user_units"] = PlayerProtocolProjection.BuildUserUnits(player, skillOverrides: skillRows);
    }

    internal JsonObject NativeItem(CharacterShopOffer offer, bool unavailable, CharacterShopEventBinding? binding = null)
    {
        offer = ScheduledOffer(offer, binding);
        var start = offer.StartsAtUtc;
        var end = offer.EndsAtUtc;
        return JourneyTokenShop.Details(new()
        {
        ["id"] = Text(offer.Id), ["shop_item_id"] = Text(offer.Id), ["event_shop_item_id"] = Text(offer.Id),
        ["totalwar_shop_item_id"] = Text(offer.TotalWarId > 0 ? offer.Id : 0),
        ["raid_shop_item_id"] = Text(offer.RaidId > 0 ? offer.Id : 0),
        ["name"] = offer.Name, ["description"] = offer.Description + "\n每账号限兑换一次；已拥有不可兑换。",
        ["description_detail"] = string.Empty, ["sort_no"] = Text(offer.SortNo), ["image_path"] = offer.ImagePath,
        ["shop_category"] = Text(offer.Category), ["use_item_type"] = Text(offer.PaymentType),
        ["use_item_id"] = Text(offer.RaidId > 0 ? raids.Raid(offer.RaidId).EventGroupId : offer.TotalWarId > 0 ? totalWars.TotalWar(offer.TotalWarId).EventGroupId : offer.PaymentId),
        ["use_item_price"] = Text(offer.Price),
        ["use_ordinary_coin"] = offer.PaymentType == 1101 ? Text(offer.Price) : "0",
        ["sale_any_type"] = Text(CharacterShopCatalog.UnitType), ["sale_any_id"] = Text(offer.UnitId), ["sale_any_num"] = "1",
        ["limit_count"] = "1", ["reset_type"] = "0", ["public_period_view_type"] = "0",
        ["period_start_time"] = Period(start), ["period_end_time"] = Period(end),
        ["event_group_id"] = Text(offer.Category == 5 ? LaunchEventMissionCatalog.ResolveMissionFamily(offer.EventGroupId) :
            offer.RaidId > 0 ? raids.Raid(offer.RaidId).EventGroupId : offer.TotalWarId > 0 ? totalWars.TotalWar(offer.TotalWarId).EventGroupId : 0),
        ["bought_count"] = unavailable ? "1" : "0", ["purchase_count"] = unavailable ? "1" : "0",
        ["enable_item"] = unavailable ? "0" : "1", ["sale_type"] = "1",
        ["expired_time"] = string.Empty, ["raid_id"] = Text(offer.RaidId), ["totalwar_id"] = Text(offer.TotalWarId), ["device_type"] = "0",
        ["purchase_type"] = "0", ["product_item_id"] = string.Empty, ["product_item_price"] = "0",
        ["charged_coin"] = "0", ["free_coin"] = "0", ["bonus_any_type"] = "0", ["bonus_any_id"] = "0", ["bonus_any_num"] = "0"
        });
    }

    // PT offers belong to published periods. Planning snapshots must not hide
    // approved characters when a period is rescheduled.
    internal CharacterShopOffer ScheduledOffer(CharacterShopOffer offer, CharacterShopEventBinding? binding = null)
    {
        if (offer.Category == 5 && binding is not null)
            return offer with { StartsAtUtc = binding.Deployment.StartsAtUtc,
                // Listing and receipt projection can schedule the same row twice. Always use the catalog price.
                Price = offer.PaymentType == 9102 && binding.Revision is not null &&
                    offer.EventGroupId == binding.Deployment.EventGroupId
                    ? EventEconomyPolicy.PriceCharacter(catalog.Find(offer.Id)!.Price, binding.Revision.ConfigVersion,
                        offer.EventGroupId, binding.Deployment.StartsAtUtc) : offer.Price,
                EndsAtUtc = EventExchangePolicy.EndsAt(binding.Deployment) };
        var p = publication.Value;
        if (offer.Category == 301 && p.EnforceWindow && p.EnableTotalWarMonthlyCalendar)
        {
            var window = TotalWarCalendar.Window(p, offer.TotalWarId);
            return offer with { StartsAtUtc = window.Start, EndsAtUtc = window.ExchangeEnd };
        }
        if (offer.Category == 201 && p.EnforceWindow && p.EnableRaidMonthlyCalendar)
        {
            var window = RaidCalendar.Window(p, offer.RaidId);
            return offer with { StartsAtUtc = window.Start, EndsAtUtc = window.ExchangeEnd };
        }
        return offer;
    }

    private string Period(DateTimeOffset time) => time.Year is <= 2018 or >= 2037
        ? time.Year <= 2018 ? "2018-01-01 00:00:00" : "2037-12-31 23:59:59"
        : compatibilityClock.Now.Add(time - clock.GetUtcNow()).ToString(ProtocolCodec.ServerTimeFormat, CultureInfo.InvariantCulture);
    private static JsonObject LimitItem(CharacterShopOffer offer, bool unavailable) => new()
    {
        [offer.Category == 5 ? "event_shop_item_id" : "shop_item_id"] = Text(offer.Id),
        ["totalwar_shop_item_id"] = Text(offer.TotalWarId > 0 ? offer.Id : 0),
        ["raid_shop_item_id"] = Text(offer.RaidId > 0 ? offer.Id : 0),
        ["count"] = unavailable ? "1" : "0"
    };
    internal static int Number(JsonObject body, string key) => int.TryParse(body[key]?.ToString(),
        NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value
        : throw Error("invalid_character_shop_body", "兑换请求参数无效。");
    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static ProtocolException Error(string code, string message) => new(code, message);
}
