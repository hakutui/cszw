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
/// The seven player-driven operations on the three ruin-sourced inventories: opening a treasure,
/// the four synonym slot operations on a unit, and activating or upgrading an artifact module.
/// </summary>
/// <remarks>
/// <para>
/// These all sat behind <c>CompatibilityBoundaryEndpoints</c> (or, for the two artifact routes,
/// behind nothing at all — the client got a 404) even though the ruin reward flow has been
/// granting synonyms, treasures and artifact modules for a while. A player could therefore fill
/// the three inventories but never spend anything in them.
/// </para>
/// <para>
/// The transaction shape follows <see cref="PostgresRuinExplorationStore"/> exactly: protocol
/// clock, body whitelist, per-player advisory lock, session authorisation, <c>player_operations</c>
/// idempotency, then the asset ledger and the 0117 state tables inside one transaction. Costs and
/// rewards come from the recovered Master snapshots, never from constants invented here.
/// </para>
/// </remarks>
internal sealed partial class PostgresRuinInventoryMutationStore(
    IConfiguration configuration,
    RecoveredSynonymCatalog synonyms,
    RecoveredTreasureCatalog treasures,
    RecoveredArtifactCatalog artifacts,
    PostgresPlayerAssetStore assets)
{
    /// <summary>AssortmentTypeID.Item — the 二つ名 slot currencies are ordinary items.</summary>
    private const int ItemAssortmentType = 2201;

    /// <summary>AssortmentTypeID.RuinPoint — what activating an artifact module is charged in.</summary>
    private const int RuinPointAssortmentType = 10000;

    /// <summary>
    /// Upper bound on a single <c>/treasure/open</c> call. The client reads its own limit from a
    /// <c>limit_open_treasure_num</c> game setting whose official value is not recoverable, so this
    /// is a server-side sanity cap rather than the official rule: it only has to be high enough
    /// never to reject a legitimate request and low enough to bound one transaction's work.
    /// </summary>
    internal const int MaxTreasureOpenCount = 99;

    internal static readonly IReadOnlyDictionary<string, string> Routes = new Dictionary<string, string>
    {
        ["/treasure/open"] = "treasure_open",
        ["/unit/unlock_synonym_slot"] = "unlock_synonym_slot",
        ["/unit/level_up_synonym_slot"] = "level_up_synonym_slot",
        ["/unit/reroll_synonym_slot"] = "reroll_synonym_slot",
        ["/unit/set_synonyms"] = "set_synonyms",
        ["/artifact/module_activate"] = "artifact_module_activate",
        ["/artifact/module_upgrade"] = "artifact_module_upgrade"
    };

    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<JsonObject> ExecuteAsync(
        FriendSession session,
        PlayerRecord player,
        string route,
        JsonObject body,
        string? operationId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        now = RuinExplorationClock.FromProtocol(now);
        body = ValidateBody(session, route, body);
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, session.UserId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, session, ct);
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(body.ToJsonString())));
        if (route == "treasure_open")
            operationId = await PostgresNativeGameplayOperation.ResolveAsync(c, t, session,
                "treasure", route, operationId, fingerprint, now, ct);
        if (operationId is not null)
        {
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId,
                "inventory/" + route, operationId, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                return JsonNode.Parse(claim.ResponseJson!)!.AsObject();
            }

            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
            {
                throw Error("inventory_operation_conflict", "此操作编号已经使用，请刷新后重试。");
            }
        }

        var response = route switch
        {
            "treasure_open" => await OpenTreasureAsync(c, t, session.UserId, body, now, ct),
            "unlock_synonym_slot" => await UnlockSlotAsync(c, t, session.UserId, player, body, now, ct),
            "level_up_synonym_slot" => await LevelUpSlotAsync(c, t, session.UserId, player, body, now, ct),
            "reroll_synonym_slot" => await RerollSlotAsync(c, t, session.UserId, player, body, now, ct),
            "set_synonyms" => await SetSynonymsAsync(c, t, session.UserId, player, body, now, ct),
            "artifact_module_activate" => await ActivateModuleAsync(c, t, session.UserId, body, now, ct),
            "artifact_module_upgrade" => await UpgradeModuleAsync(c, t, session.UserId, body, now, ct),
            "artifact_module_list" => await ListModulesAsync(c, t, session.UserId, now, ct),
            _ => throw Error("invalid_inventory_route", "该操作暂不可用。")
        };

        if (operationId is not null)
        {
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId, "inventory/" + route,
                operationId, fingerprint, response.ToJsonString(), now, ct);
        }

        await t.CommitAsync(ct);
        return response;
    }

    // ---------------------------------------------------------------- treasure

    private async Task<JsonObject> OpenTreasureAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var treasureId = Number(body, "open_treasure_id");
        var count = Number(body, "open_num");
        if (!treasures.HasTreasure(treasureId))
        {
            throw Error("invalid_treasure", "该宝物不存在。");
        }

        if (count < 1 || count > MaxTreasureOpenCount)
        {
            throw Error("invalid_treasure_num", "开启数量不正确，请重新选择。");
        }

        var definition = treasures.Resolve(treasureId);
        await RequireNoBulkTreasureJobAsync(c, t, user, treasureId, ct);
        var opened = treasures.Open(definition, count);

        // Spending the treasures and granting what they held is one mutation list so that a
        // player who is one short of the requested count is rejected before anything is granted.
        var mutations = new List<PlayerAssetMutation>(opened.Rewards.Count + 1)
        {
            new(PostgresRuinInventoryStore.TreasureAssortmentType, treasureId, -count)
        };
        mutations.AddRange(RuinSynonymRewardPolicy.WithSlotUnlockItems(opened.Rewards));

        var response = BuildTreasureOpenResponse(opened);

        await TransactAsync(c, t, user, "treasure-open", treasureId, mutations, response, now, ct);
        await AppendInventoryAsync(c, t, user, response, now, ct, [treasureId]);
        return response;
    }

    // ------------------------------------------------------------ synonym slot

    private async Task<JsonObject> UnlockSlotAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, PlayerRecord player, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var unitId = Number(body, "unit_id");
        var slot = Number(body, "slot");
        await RequireUnitAsync(c, t, user, unitId, ct);
        if (slot < 1 || slot > synonyms.SlotCount)
        {
            throw Error("invalid_synonym_slot", "该二つ名槽位不存在。");
        }

        var existing = await PostgresUnitSynonymSlotStore.ReadUnitInTransactionAsync(c, t, user, unitId, ct);
        if (existing.Any(entry => entry.Slot == slot))
        {
            throw Error("synonym_slot_already_unlocked", "该槽位已经开启。");
        }

        if (Enumerable.Range(1, slot - 1).Any(previous => !existing.Any(entry => entry.Slot == previous)))
        {
            throw Error("synonym_slot_unlock_order", "请先从左到右开启前面的二つ名槽位。");
        }

        var slotDefinition = synonyms.Slot(slot);
        var parameters = synonyms.DefaultParameters(slot, level: 1);
        var response = new JsonObject();
        await TransactAsync(c, t, user, "synonym-unlock", unitId,
            [new(ItemAssortmentType, SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId,
                -slotDefinition.UnlockCost)],
            response, now, ct);
        await PostgresUnitSynonymSlotStore.UnlockInTransactionAsync(
            c, t, user, unitId, slot, level: 1, parameters.MaxHp, parameters.Attack, now, ct);
        await FinishUnitAsync(c, t, user, unitId, player, response, now, ct);
        return response;
    }

    private async Task<JsonObject> LevelUpSlotAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, PlayerRecord player, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var unitId = Number(body, "unit_id");
        var slot = Number(body, "slot");
        var level = Number(body, "level");
        var current = await RequireSlotAsync(c, t, user, unitId, slot, ct);
        if (level <= current.Level || level > synonyms.MaxSlotLevel)
        {
            throw Error("invalid_synonym_slot_level", "强化等级不正确，请重新选择。");
        }

        await using (var rank = new NpgsqlCommand(
            "SELECT unit_rank FROM player_units WHERE user_id=@user_id AND unit_id=@unit_id;", c, t))
        {
            rank.Parameters.AddWithValue("user_id", user);
            rank.Parameters.AddWithValue("unit_id", unitId);
            if (Convert.ToInt32(await rank.ExecuteScalarAsync(ct), CultureInfo.InvariantCulture) < 5)
            {
                throw Error("synonym_slot_rank_required", "角色觉醒至★5后才可强化二つ名槽位。");
            }
        }

        // The client sends the level it wants to reach, so every step between here and there is
        // charged. slot_levels.cost is the price of reaching that one level; summing keeps a
        // single multi-level request costing exactly what the same steps would cost one at a time.
        var cost = 0L;
        for (var step = current.Level + 1; step <= level; step++)
        {
            cost = checked(cost + synonyms.SlotLevel(step).Cost);
        }

        // Native UpdateLayout spends 誉の験 first, then covers its shortfall with 覚醒御魂 1:1.
        var dedicatedItem = SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId;
        var commonItem = UnitRankUpCatalog.CommonMaterialItemId;
        var balances = await assets.ReadInTransactionAsync(c, t, user, true, ct);
        var dedicatedBalance = balances.Items.FirstOrDefault(item => item.ItemId == dedicatedItem)?.Amount ?? 0;
        var dedicatedCost = Math.Min(cost, dedicatedBalance);
        var commonCost = cost - dedicatedCost;
        var parameters = ScaleParameters(current, synonyms.SlotLevel(level).Strength);
        var response = new JsonObject();
        await TransactAsync(c, t, user, "synonym-levelup", unitId,
            [new(ItemAssortmentType, dedicatedItem, -dedicatedCost),
                new(ItemAssortmentType, commonItem, -commonCost)],
            response, now, ct);
        response["user_items"] = PlayerProtocolProjection.BuildUserItems(
            await assets.ReadInTransactionAsync(c, t, user, false, ct), [dedicatedItem, commonItem]);
        await PostgresUnitSynonymSlotStore.SetParametersInTransactionAsync(
            c, t, user, unitId, slot, level, parameters.MaxHp, parameters.Attack, now, ct);
        await FinishUnitAsync(c, t, user, unitId, player, response, now, ct);
        return response;
    }

    private async Task<JsonObject> RerollSlotAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, PlayerRecord player, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var unitId = Number(body, "unit_id");
        var slot = Number(body, "slot");
        var current = await RequireSlotAsync(c, t, user, unitId, slot, ct);

        // Rerolling redraws the max_hp / attack split at the slot's current level. The recovered
        // slots table points every slot at reroll_lot_table_id 0 and the snapshot's
        // slot_reroll_lots section is empty, so there is no separate lot to draw from.
        var rolled = synonyms.RollParameters(slot, current.Level);
        var response = new JsonObject();
        await TransactAsync(c, t, user, "synonym-reroll", unitId,
            [new(ItemAssortmentType, SynonymSlotGameSettingsProjectionPolicy.SlotRerollItemId,
                -synonyms.Slot(slot).RerollCost)],
            response, now, ct);
        await PostgresUnitSynonymSlotStore.SetParametersInTransactionAsync(
            c, t, user, unitId, slot, current.Level, rolled.MaxHp, rolled.Attack, now, ct);
        await FinishUnitAsync(c, t, user, unitId, player, response, now, ct);
        return response;
    }

    private async Task<JsonObject> SetSynonymsAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, PlayerRecord player, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        var unitId = Number(body, "unit_id");
        await RequireUnitAsync(c, t, user, unitId, ct);
        if (body["synonym_slots"] is not JsonArray requested || requested.Count > synonyms.SlotCount)
        {
            throw Error("invalid_synonym_request", "二つ名装备参数不正确，请重新进入。");
        }

        var unlocked = (await PostgresUnitSynonymSlotStore.ReadUnitInTransactionAsync(c, t, user, unitId, ct))
            .ToDictionary(entry => entry.Slot);
        var balances = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var owned = balances.RuinAssets
            .Where(asset => asset.Amount > 0 && asset.AssortmentType is
                PostgresRuinInventoryStore.SynonymAssortmentType or
                PostgresRuinInventoryStore.SynonymWithSlotAssortmentType)
            .Select(asset => asset.AssetId)
            .ToHashSet();

        var writes = new List<(int Slot, int SynonymId)>(requested.Count);
        var seen = new HashSet<int>();
        foreach (var entry in requested)
        {
            if (entry is not JsonObject row)
            {
                throw Error("invalid_synonym_request", "二つ名装备参数不正确，请重新进入。");
            }

            var slot = Number(row, "slot");
            var synonymId = Number(row, "synonym_id");
            if (slot < 1 || slot > synonyms.SlotCount)
            {
                throw Error("invalid_synonym_request", "该二つ名槽位不存在。");
            }

            if (!seen.Add(slot))
            {
                throw Error("invalid_synonym_request", "同一槽位重复出现，请重新进入。");
            }

            if (!unlocked.ContainsKey(slot))
            {
                // The native selector submits all four slots, including zero
                // placeholders for locked slots. They must not create slot state.
                if (synonymId == 0) continue;
                throw Error("synonym_slot_locked", "该槽位尚未开启。");
            }

            // 0 clears the slot; anything else has to be a real synonym the player holds.
            if (synonymId != 0 && (!synonyms.HasSynonym(synonymId) || !owned.Contains(synonymId)))
            {
                throw Error("synonym_not_owned", "尚未获得该二つ名。");
            }

            writes.Add((slot, synonymId));
        }

        foreach (var (slot, synonymId) in writes)
        {
            await PostgresUnitSynonymSlotStore.SetSynonymInTransactionAsync(
                c, t, user, unitId, slot, synonymId, now, ct);
        }

        var response = new JsonObject();
        await FinishUnitAsync(c, t, user, unitId, player, response, now, ct);
        return response;
    }

    // ------------------------------------------------------------ artifact module

    private async Task<JsonObject> ListModulesAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        DateTimeOffset now, CancellationToken ct)
    {
        var response = new JsonObject();
        await AppendInventoryAsync(c, t, user, response, now, ct);
        response["user_expired_artifact_module_ids"] = new JsonArray();
        return response;
    }

    // The native list has explicit auto-activation and conversion notifications. An
    // inactive depth module cannot use the point-activation button, so earned copies
    // must become active server state. Consume one earned copy, never fabricate stock.
    internal async Task<JsonObject> ReconcileModulesInTransactionAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, DateTimeOffset now, CancellationToken ct)
    {
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        var activated = new JsonArray();
        var sold = new JsonArray();
        var movements = new List<PlayerAssetMutation>();
        long points = 0;
        foreach (var stock in balance.RuinAssets.Where(row => row.AssortmentType ==
            PostgresRuinInventoryStore.ArtifactModuleAssortmentType && row.Amount > 0))
        {
            if (!artifacts.HasModule(stock.AssetId)) continue;
            var definition = artifacts.Resolve(stock.AssetId);
            var level = state.ArtifactModules.GetValueOrDefault(stock.AssetId)?.CurrentLevel ?? 0;
            var beforeLevel = level;
            var remaining = stock.Amount;
            if (level == 0)
            {
                remaining--;
                level = 1;
            }
            while (level < definition.MaxLevel)
            {
                var required = artifacts.UpgradeCost(definition, level + 1);
                if (remaining < required) break;
                remaining -= required;
                level++;
            }
            if (level != beforeLevel)
            {
                await SetModuleLevelAsync(c, t, user, stock.AssetId, level, now, ct);
                activated.Add(new JsonObject
                {
                    ["artifact_module_id"] = Text(stock.AssetId), ["before_stock_num"] = Text(stock.Amount),
                    ["before_level"] = Text(beforeLevel), ["after_level"] = Text(level),
                    ["after_stock_num"] = Text(level >= definition.MaxLevel ? 0 : remaining)
                });
            }
            if (level >= definition.MaxLevel && remaining > 0)
            {
                // The recovered Master uses 2037-12-31 as its permanent sentinel.
                // Classify the original module, independent of our extended event clock.
                var limited = definition.Row["period_end_time"]?.ToString() is { Length: > 0 } end
                    && end != "2037-12-31 23:59:59";
                if (!limited) points = checked(points + remaining * definition.ExchangePoint);
                sold.Add(new JsonObject { ["artifact_module_id"] = Text(stock.AssetId), ["num"] = Text(remaining) });
                remaining = 0;
            }
            if (remaining != stock.Amount)
                movements.Add(new(PostgresRuinInventoryStore.ArtifactModuleAssortmentType, stock.AssetId, remaining - stock.Amount));
        }
        var currentPoints = balance.RuinAssets.Where(row => row.AssortmentType == RuinPointAssortmentType).Sum(row => row.Amount);
        if (points > int.MaxValue - currentPoints)
            throw Error("inventory_asset_limit", "探索数据已达上限，请使用后再转换模块。");
        if (points > 0) movements.Add(new(RuinPointAssortmentType, 0, points));
        var response = new JsonObject
        {
            ["auto_upgrade_info"] = activated,
            ["auto_sold_info"] = new JsonObject
            {
                ["sold_artifact_modules"] = sold,
                ["sold_amounts"] = points == 0 ? new JsonArray() : RewardRows([new(RuinPointAssortmentType, 0, points)])
            }
        };
        if (movements.Count > 0)
            await TransactAsync(c, t, user, "artifact-auto", 0, movements, response, now, ct);
        return response;
    }

    internal static void ApplyModuleRewardFlags(JsonObject response, JsonObject changes)
    {
        var activated = changes["auto_upgrade_info"]!.AsArray()
            .Where(row => row!["before_level"]?.ToString() == "0")
            .Select(row => row!["artifact_module_id"]!.ToString()).ToHashSet(StringComparer.Ordinal);
        var converted = changes["auto_sold_info"]!["sold_artifact_modules"]!.AsArray()
            .Select(row => row!["artifact_module_id"]!.ToString()).ToHashSet(StringComparer.Ordinal);
        foreach (var key in new[] { "rewards", "drops", "first_achieve_rewards" })
        {
            if (response[key] is not JsonArray rows) continue;
            foreach (var row in rows.OfType<JsonObject>().Where(row => row["any_type"]?.ToString() == "10101"))
            {
                if (activated.Contains(row["any_id"]!.ToString())) row["is_activated_now"] = "1";
                if (converted.Contains(row["any_id"]!.ToString())) row["is_level_max"] = "1";
            }
        }
    }

    private async Task<JsonObject> ActivateModuleAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        long moduleId = Number(body, "artifact_module_id");
        if (!artifacts.HasModule(moduleId))
        {
            throw Error("invalid_artifact_module", "该神器模块不存在。");
        }

        var definition = artifacts.Resolve(moduleId);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        if (state.ArtifactModules.TryGetValue(moduleId, out var owned) && owned.CurrentLevel > 0)
        {
            throw Error("artifact_module_already_active", "该神器模块已经启用。");
        }

        var response = new JsonObject();
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var hasCopy = balance.RuinAssets.Any(row => row.AssortmentType ==
            PostgresRuinInventoryStore.ArtifactModuleAssortmentType && row.AssetId == moduleId && row.Amount > 0);
        if (!hasCopy && definition.DisableRuinPointUsage)
            throw Error("artifact_module_activation_unavailable", "该神器模块需要同名模块，不能使用遗迹点启用。");
        await TransactAsync(c, t, user, "artifact-activate", moduleId,
            hasCopy ? [new(PostgresRuinInventoryStore.ArtifactModuleAssortmentType, moduleId, -1)]
                : [new(RuinPointAssortmentType, 0, -definition.ActivateUsePoint)],
            response, now, ct);

        await SetModuleLevelAsync(c, t, user, moduleId, level: 1, now, ct);
        await AppendInventoryAsync(c, t, user, response, now, ct);
        return response;
    }

    private async Task<JsonObject> UpgradeModuleAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject body,
        DateTimeOffset now, CancellationToken ct)
    {
        long moduleId = Number(body, "artifact_module_id");
        var afterLevel = Number(body, "after_level");
        if (!artifacts.HasModule(moduleId))
        {
            throw Error("invalid_artifact_module", "该神器模块不存在。");
        }

        var definition = artifacts.Resolve(moduleId);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        if (!state.ArtifactModules.TryGetValue(moduleId, out var owned) || owned.CurrentLevel < 1)
        {
            throw Error("artifact_module_not_active", "请先启用该神器模块。");
        }

        if (afterLevel <= owned.CurrentLevel || afterLevel > definition.MaxLevel)
        {
            throw Error("invalid_artifact_module_level", "强化等级不正确，请重新选择。");
        }

        // need_module_num is the count of duplicate modules a level costs, so reaching a level
        // several steps away costs the sum of the steps in between.
        var cost = 0L;
        for (var step = owned.CurrentLevel + 1; step <= afterLevel; step++)
        {
            cost = checked(cost + artifacts.UpgradeCost(definition, step));
        }

        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var stock = balance.RuinAssets.Where(asset =>
            asset.AssortmentType == PostgresRuinInventoryStore.ArtifactModuleAssortmentType
            && asset.AssetId == moduleId).Sum(asset => asset.Amount);
        var copies = Math.Min(stock, cost);
        var missing = cost - copies;
        if (definition.DisableRuinPointUsage && missing > 0)
        {
            throw Error("inventory_insufficient", "所需模块数量不足，该模块不能使用遗迹点补足。");
        }

        var response = new JsonObject();
        // Native CanLevelupModule prices only missing copies at the rarity's exchange_point.
        await TransactAsync(c, t, user, "artifact-upgrade", moduleId,
            [new(PostgresRuinInventoryStore.ArtifactModuleAssortmentType, moduleId, -copies),
             new(RuinPointAssortmentType, 0, -checked(missing * definition.ExchangePoint))],
            response, now, ct);

        await SetModuleLevelAsync(c, t, user, moduleId, afterLevel, now, ct);
        await AppendInventoryAsync(c, t, user, response, now, ct);
        return response;
    }

    private static async Task SetModuleLevelAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, long moduleId, int level,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand(
            // GREATEST keeps the table's updated_at >= got_at check satisfied even when the
            // compatibility clock steps backwards across an event window change.
            "INSERT INTO player_artifact_modules(user_id,artifact_module_id,current_level,got_at,updated_at) " +
            "VALUES(@u,@id,@level,@now,@now) " +
            "ON CONFLICT(user_id,artifact_module_id) DO UPDATE " +
            "SET current_level=EXCLUDED.current_level, " +
            "updated_at=GREATEST(EXCLUDED.updated_at,player_artifact_modules.got_at);",
            c,
            t);
        command.Parameters.AddWithValue("u", user);
        command.Parameters.AddWithValue("id", moduleId);
        command.Parameters.AddWithValue("level", level);
        command.Parameters.AddWithValue("now", now);
        await command.ExecuteNonQueryAsync(ct);
    }

    // ------------------------------------------------------------------ shared

    /// <summary>
    /// Applies one operation's asset movements and records anything it granted in the 0117 state
    /// tables.
    /// </summary>
    /// <remarks>
    /// The ledger key carries a fresh GUID, matching what the ruin claim path does. The ledger's
    /// own replay detection keys off it, and a player is allowed to run the same request twice on
    /// purpose — opening the same treasure again, rerolling the same slot again — so a key derived
    /// from the request would make the second attempt a silent no-op that charges nothing and
    /// grants nothing. Genuine idempotency is the caller's <c>operationId</c> claim above.
    /// </remarks>
    private async Task TransactAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, string kind, long sourceId,
        IReadOnlyList<PlayerAssetMutation> mutations, JsonObject response,
        DateTimeOffset now, CancellationToken ct)
    {
        var combined = mutations
            .GroupBy(mutation => (mutation.AssortmentType, mutation.AssetId))
            .Select(group => new PlayerAssetMutation(
                group.Key.AssortmentType,
                group.Key.AssetId,
                checked(group.Sum(mutation => mutation.Delta))))
            .Where(mutation => mutation.Delta != 0)
            .ToArray();
        if (combined.Length == 0)
        {
            return;
        }

        var key = $"{kind}:{Guid.NewGuid():N}";
        var index = 0;
        foreach (var chunk in combined.Chunk(20))
        {
            var part = key + ":" + index++;
            PlayerAssetTransactionResult result;
            try
            {
                result = await assets.TransactInTransactionAsync(c, t,
                    new(user, part, part, kind, sourceId, chunk, response.ToJsonString(), now), ct);
            }
            catch (OverflowException)
            {
                throw Error("inventory_asset_limit", "背包已满或数量超出上限，请整理后重试。");
            }
            if (result.Status == PlayerAssetTransactionStatus.InsufficientBalance)
            {
                throw Error("inventory_insufficient", "所需材料不足，请确认后重试。");
            }

            if (result.Status != PlayerAssetTransactionStatus.Completed)
            {
                throw Error("inventory_asset_limit", "背包已满或数量超出上限，请整理后重试。");
            }
        }

        await PostgresRuinInventoryStore.RecordGrantsAsync(c, t, user, combined, now, ct);
        response["user_items"] = PlayerProtocolProjection.BuildUserItems(
            await assets.ReadInTransactionAsync(c, t, user, false, ct),
            combined.Where(mutation => mutation.AssortmentType == ItemAssortmentType)
                .Select(mutation => mutation.AssetId));
    }

    /// <summary>Appends the three inventory fields every one of these responses carries.</summary>
    private async Task AppendInventoryAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, JsonObject response,
        DateTimeOffset now, CancellationToken ct, IEnumerable<long>? changedTreasureIds = null)
    {
        var changes = await ReconcileModulesInTransactionAsync(c, t, user, now, ct);
        ApplyModuleRewardFlags(response, changes);
        response["auto_upgrade_info"] = changes["auto_upgrade_info"]!.DeepClone();
        response["auto_sold_info"] = changes["auto_sold_info"]!.DeepClone();
        var balance = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        response["user_items"] ??= PlayerProtocolProjection.BuildUserItems(balance);
        response["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(balance, state, now);
        response["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(balance, changedTreasureIds);
        response["user_artifact_modules"] =
            RuinInventoryProtocolProjection.BuildUserArtifactModules(balance, state);
        response["user_ruin_status"] =
            await PostgresRuinInventoryStore.BuildStatusAsync(c, t, user, balance, ct);
    }

    /// <summary>
    /// Syncs the unit's aggregate parameters, then appends the inventory fields and a refreshed
    /// <c>user_units</c> so the client redraws the slots it just changed.
    /// </summary>
    private async Task FinishUnitAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int unitId, PlayerRecord player,
        JsonObject response, DateTimeOffset now, CancellationToken ct)
    {
        await PostgresUnitSynonymSlotStore.SyncAggregateInTransactionAsync(c, t, user, unitId, ct);
        var slotsByUnit = await PostgresUnitSynonymSlotStore.ReadInTransactionAsync(c, t, user, ct);
        var units = player.Units
            .Select(unit => slotsByUnit.TryGetValue(unit.UnitId, out var slots)
                ? unit with
                {
                    SynonymSlots = slots,
                    SynonymMaxHp = slots.Sum(entry => entry.MaxHp),
                    SynonymAttack = slots.Sum(entry => entry.Attack)
                }
                : unit)
            .ToArray();
        // user_units replaces each client unit, including its skill list. Read the complete
        // authoritative list in this transaction so a slot edit cannot clear learned skills.
        var skills = await PostgresBattleSettlementStore.ReadUnitSkillsAsync(c, t, user, false, ct);
        response["user_units"] = PlayerProtocolProjection.BuildUserUnits(
            player with { Units = units }, skillOverrides: skills);
        await AppendInventoryAsync(c, t, user, response, now, ct);
    }

    private static async Task RequireUnitAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int unitId, CancellationToken ct)
    {
        if (!await PostgresUnitSynonymSlotStore.OwnsUnitInTransactionAsync(c, t, user, unitId, ct))
        {
            throw Error("unit_not_owned", "尚未获得该角色。");
        }
    }

    private static async Task<PlayerUnitSynonymSlot> RequireSlotAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, int unitId, int slot, CancellationToken ct)
    {
        await RequireUnitAsync(c, t, user, unitId, ct);
        var slots = await PostgresUnitSynonymSlotStore.ReadUnitInTransactionAsync(c, t, user, unitId, ct);
        return slots.FirstOrDefault(entry => entry.Slot == slot)
            ?? throw Error("synonym_slot_locked", "该槽位尚未开启。");
    }

    /// <summary>
    /// Restretches a slot's parameters onto a new level's strength, keeping the split the slot
    /// already had.
    /// </summary>
    /// <remarks>
    /// Levelling up must not silently redraw the split — that is what the reroll route is for, and
    /// a redraw here would throw away whatever the player paid to reroll. Holding the ratio leaves
    /// a never-rerolled slot exactly on its default 8000/2000 split, so the two paths agree.
    /// </remarks>
    internal static SynonymSlotParameters ScaleParameters(PlayerUnitSynonymSlot current, int strength)
    {
        var total = current.MaxHp + current.Attack;
        if (total <= 0)
        {
            return new(strength, 0);
        }

        var maxHp = (int)((long)current.MaxHp * strength / total);
        return new(maxHp, strength - maxHp);
    }

    internal static JsonObject BuildTreasureOpenResponse(TreasureOpenResult opened) => new()
    {
        ["reward_treasure_element_ids"] = new JsonArray(
            opened.ElementIds.Select(id => (JsonNode?)Text(id)).ToArray()),
        ["rewards"] = new JsonArray(opened.ElementRewards.Select(reward =>
        {
            var row = RewardRow(reward.Grant);
            row["treasure_element_id"] = Text(reward.ElementId);
            row["assortment_group_id"] = Text(reward.AssortmentGroupId);
            row["assortment_id"] = Text(reward.AssortmentId);
            row["original_uq"] = Text(reward.OriginalUq);
            return (JsonNode?)row;
        }).ToArray()),
        ["converted_items"] = new JsonArray()
    };

    private static JsonArray RewardRows(IReadOnlyList<PlayerAssetMutation> grants) =>
        new(grants.Select(grant => (JsonNode?)RewardRow(grant)).ToArray());

    private static JsonObject RewardRow(PlayerAssetMutation grant) => new()
    {
        ["is_exchanged_to_item"] = "0",
        ["is_exchanged_from_unit"] = "0",
        ["any_type"] = Text(grant.AssortmentType),
        ["any_id"] = Text(grant.AssetId),
        ["any_num"] = Text(grant.Delta),
        ["added_num"] = Text(grant.Delta),
        ["posted_num"] = "0",
        ["discarded_num"] = "0",
        ["is_skipped"] = "0",
        ["is_first_time"] = "0",
        ["uq"] = "0",
        ["original_uq"] = "0",
        ["is_activated_now"] = "0",
        ["is_level_max"] = "0",
        ["is_hidden"] = "0",
        ["treasure_element_id"] = "0",
        ["assortment_group_id"] = "0",
        ["assortment_id"] = "0"
    };

    private static string Text(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads native numeric fields and the string spellings retained for older callers.
    /// </summary>
    private static int Number(JsonObject body, string key) => body[key] switch
    {
        JsonValue value when value.TryGetValue<int>(out var number) => number,
        JsonValue value when value.TryGetValue<string>(out var text) &&
            int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) => parsed,
        _ => throw Error("invalid_inventory_request", "参数格式不正确，请重新进入。")
    };

    private static ProtocolException Error(string code, string message) => new(code, message);

    /// <summary>
    /// Rejects a body that does not carry exactly this route's fields, and returns it in a stable
    /// key order so the idempotency fingerprint does not depend on how the client ordered them.
    /// </summary>
    internal static JsonObject ValidateBody(FriendSession session, string route, JsonObject request)
    {
        var body = request.DeepClone().AsObject();
        if ((body.TryGetPropertyValue("user_id", out var user) && user?.ToString() != Text(session.UserId)) ||
            (body.TryGetPropertyValue("uuid", out var uuid) && uuid?.ToString() != session.DeviceUuid))
        {
            throw Error("unauthorized", "请求与当前登录账号不一致。");
        }

        body.Remove("user_id");
        body.Remove("uuid");
        if (route == "artifact_module_upgrade" && body.ContainsKey("level"))
        {
            if (body.ContainsKey("after_level") && Number(body, "level") != Number(body, "after_level"))
                throw Error("invalid_inventory_request", "强化目标等级不一致，请重新选择。");
            body["after_level"] ??= body["level"]?.DeepClone();
            body.Remove("level");
        }
        if (route == "set_synonyms" && body.ContainsKey("synonyms"))
        {
            if (body.ContainsKey("synonym_slots") && !JsonNode.DeepEquals(body["synonyms"], body["synonym_slots"]))
                throw Error("invalid_inventory_request", "二つ名装备参数不一致，请重新选择。");
            body["synonym_slots"] ??= body["synonyms"]?.DeepClone();
            body.Remove("synonyms");
        }
        string[] required = route switch
        {
            "treasure_open" => ["open_treasure_id", "open_num"],
            "unlock_synonym_slot" => ["unit_id", "slot"],
            "level_up_synonym_slot" => ["unit_id", "slot", "level"],
            "reroll_synonym_slot" => ["unit_id", "slot"],
            "set_synonyms" => ["unit_id", "synonym_slots"],
            "artifact_module_activate" => ["artifact_module_id"],
            "artifact_module_upgrade" => ["artifact_module_id", "after_level"],
            "artifact_module_list" => [],
            _ => throw Error("invalid_inventory_route", "该操作暂不可用。")
        };
        if (required.Any(key => !body.ContainsKey(key)) ||
            body.Any(property => !required.Contains(property.Key)))
        {
            throw Error("invalid_inventory_request", "参数格式不正确，请重新进入。");
        }

        return new JsonObject(body
            .OrderBy(property => property.Key, StringComparer.Ordinal)
            .Select(property => KeyValuePair.Create(property.Key, property.Value?.DeepClone())));
    }
}
