using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed partial class SpecializedGameplayFlowService
{
    private static bool IsPieceRoute(string route) => route is
        "raid_edit_kaleidoscope" or "raid_assess_kaleidoscope" or "raid_dispose_raid_pieces" or
        "raid_lock_raid_pieces" or "raid_jackpot_result_checked" or
        "raid_max_level_ranking_list" or "raid_max_level_ranking_detail" or
        "raid_win_count_ranking_list" or "raid_win_count_ranking_detail" or
        "totalwar_edit_kaleidoscope" or "totalwar_assess_kaleidoscope" or
        "totalwar_dispose_totalwar_pieces" or "totalwar_lock_totalwar_pieces" or
        "totalwar_bulk_dispose_preview" or "totalwar_bulk_dispose" or
        "totalwar_jackpot_result_checked" or "totalwar_high_score_ranking_list" or
        "totalwar_high_score_ranking_detail" or "totalwar_total_score_ranking_list" or
        "totalwar_total_score_ranking_detail";

    private async Task<JsonObject> ExecutePieceAsync(FriendSession session, string route, JsonObject body,
        string? operationId, DateTimeOffset now, CancellationToken ct)
    {
        var mode = route.StartsWith("raid_", StringComparison.Ordinal) ? "raid" : "totalwar";
        var id = Number(body, mode + "_id");
        var publication = Publication();
        var calendar = publication.EnforceWindow && (mode == "totalwar"
            ? publication.EnableTotalWarMonthlyCalendar : publication.EnableRaidMonthlyCalendar);
        void RequireWindow()
        {
            RequirePublishedId(mode, id, now, allowGrace: true);
            if (mode == "raid" && publication.EnforceWindow && publication.EnableRaidMonthlyCalendar &&
                route == "raid_assess_kaleidoscope" && !RaidCalendar.Window(publication, id).IsGrace(now))
                throw Error("raid_assessment_not_open", "本期调伏战结束后且昇华期限内才能昇华。");
            if (calendar && route == "totalwar_assess_kaleidoscope" && !TotalWarCalendar.Window(publication, id).IsGrace(now))
            {
                var window = TotalWarCalendar.Window(publication, id);
                var opens = window.BattleEnd.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                var closes = window.ExchangeEnd.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
                throw Error("totalwar_assessment_not_open",
                    $"本期封灭战尚未结束，暂不能升华。升华开放时间：{opens}至{closes}（北京时间）。本次未消耗跡形或改变神镜。");
            }
        }
        if (mode == "raid") raidCatalog.Raid(id); else totalWarCatalog.TotalWar(id);
        var ranking = route.Contains("_ranking_", StringComparison.Ordinal);
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ranking ? System.Data.IsolationLevel.RepeatableRead : System.Data.IsolationLevel.ReadCommitted, ct);
        if (!ranking) await PostgresPlayerAssetLock.AcquireAsync(c, t, session.UserId, ct);
        if (ranking) await PostgresExpeditionDeckStore.AuthorizeReadOnlyAsync(c, t, session, ct);
        else await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, session, ct);
        if (calendar)
        {
            now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        }
        var bulkConfirm = route == "totalwar_bulk_dispose";
        // A frozen confirmation has a durable identity even after a reconnect,
        // a transport operation-id change, or the native cursor replay window.
        var bulkToken = bulkConfirm ? RequireBulkPieceToken(body) : null;
        if (bulkConfirm) operationId = "bulk:" + bulkToken;
        // Refreshing a preview must observe fresh ownership/protection rather
        // than reusing the native transport's 15-second inventory snapshot.
        if (route == "totalwar_bulk_dispose_preview")
            operationId ??= "preview:" + Guid.NewGuid().ToString("N");
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            bulkConfirm ? $"totalwar-bulk-dispose-v1:{id}:{bulkToken}" : body.ToJsonString())));
        if (!ranking)
        {
            operationId = await PostgresNativeGameplayOperation.ResolveAsync(c, t, session,
                mode, route, operationId, fingerprint, now, ct);
            var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId,
                "specialized/" + route, operationId, fingerprint, now, ct);
            if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            {
                var replay = JsonNode.Parse(claim.ResponseJson!)!.AsObject();
                if (route == "totalwar_edit_kaleidoscope")
                {
                    // The native common-response consumer applies this before
                    // the save callback. Never replay a historical cache snapshot.
                    replay.Remove("updated_user_data");
                    if (id == CurrentTotalWarId(now))
                    {
                        var pieces = await ReadOwnedPiecesAsync(c, t, session.UserId, mode, id, ct);
                        replay["updated_user_data"] = new JsonObject
                        {
                            ["user_totalwar_kaleidoscope"] = await ReadKaleidoscopeAsync(c, t,
                                session.UserId, mode, id, ct, pieces),
                            ["user_totalwar_pieces"] = pieces
                        };
                    }
                }
                if (bulkConfirm)
                {
                    // Native transport applies updated_user_data before the
                    // client callback can react to replayed. Keep only safe
                    // unique-auth tombstones, never the old point balance.
                    replay["updated_user_data"]?.AsObject().Remove("user_totalwar_status");
                    replay["replayed"] = true;
                }
                await t.CommitAsync(ct);
                return replay;
            }
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started)
                throw Error("specialized_operation_conflict", "此操作编号已经使用，请刷新后重试。");
        }

        // A completed receipt survives the period; only a new mutation is gated.
        RequireWindow();
        if (!ranking && mode == "raid")
            await RecoverExpiredRaidAsync(c, t, session.UserId, now, ct);
        JsonObject response;
        if (ranking)
            response = await ReadPieceRankingAsync(c, t, session.UserId, mode, id, route, body, ct);
        else if (route == "totalwar_bulk_dispose_preview")
            response = await PreviewBulkPiecesAsync(c, t, session.UserId, id, now, ct);
        else if (bulkConfirm)
            response = await ConfirmBulkPiecesAsync(c, t, session.UserId, id, bulkToken!, operationId!, now, ct);
        else if (route.EndsWith("_assess_kaleidoscope", StringComparison.Ordinal))
            response = await AssessKaleidoscopeAsync(c, t, session.UserId, mode, id, operationId!, now, ct);
        else if (route.EndsWith("_jackpot_result_checked", StringComparison.Ordinal))
            response = await JackpotResultCheckedAsync(c, t, session.UserId, mode, id, body, now, ct);
        else if (route.EndsWith("_edit_kaleidoscope", StringComparison.Ordinal))
            response = await EditKaleidoscopeAsync(c, t, session.UserId, mode, id, body, now, ct);
        else
            response = await ChangePiecesAsync(c, t, session.UserId, mode, id, route, body, operationId!, now, ct);
        if (!ranking)
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId,
                "specialized/" + route, operationId!, fingerprint, response.ToJsonString(), now, ct);
        await t.CommitAsync(ct);
        return response;
    }

    internal static long[] PieceAuthIds(JsonObject body, string key, int maximumCount = 1000)
    {
        if (body[key] is not JsonArray array || array.Count > maximumCount)
            throw Error("invalid_specialized_pieces", "结晶编号列表格式不正确。");
        var result = new long[array.Count];
        for (var i = 0; i < array.Count; i++)
        {
            var number = LongNumber(new JsonObject { ["id"] = array[i]?.DeepClone() }, "id");
            if (number is < 1 or > int.MaxValue)
                throw Error("invalid_specialized_pieces", "结晶编号超出范围。");
            result[i] = number;
        }
        if (result.Distinct().Count() != result.Length)
            throw Error("invalid_specialized_pieces", "结晶编号不能重复。");
        return result;
    }

    private static async Task EnsurePieceBattleIdleAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, CancellationToken ct)
    {
        var table = mode == "raid" ? "player_raid_boss_battles" : "player_totalwar_battles";
        if (await ScalarAsync(c, t, $"SELECT EXISTS(SELECT 1 FROM {table} WHERE user_id=@user AND completed_at IS NULL);",
                ct, ("user", user)) is true)
            throw Error("specialized_battle_running", "请先完成当前战斗再修改结晶。");
    }

    private static async Task<JsonArray> ReadOwnedPiecesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"""
            SELECT auth_id,status,is_locked,is_in_kaleidoscope,{mode}_piece_element_id,rarity,cost,
                   {mode}_piece_effect_id,effect_size,effect_value,assessment_score
            FROM player_{mode}_pieces WHERE user_id=@user AND {mode}_id=@id AND disposed_at IS NULL
            ORDER BY auth_id FOR UPDATE;
            """, c, t);
        Bind(command, ("user", user), ("id", id));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new JsonArray();
        while (await reader.ReadAsync(ct))
        {
            result.Add(new JsonObject
            {
                ["auth_id"] = PieceText(reader.GetInt64(0)), [mode + "_id"] = PieceText(id),
                ["status"] = "1", ["is_locked"] = reader.GetBoolean(2) ? "1" : "0",
                ["is_in_kaleidoscope"] = reader.GetBoolean(3) ? "1" : "0",
                [mode + "_piece_element_id"] = PieceText(reader.GetInt32(4)), ["rarity"] = PieceText(reader.GetInt32(5)),
                ["cost"] = PieceText(reader.GetInt32(6)), [mode + "_piece_effect_id"] = PieceText(reader.GetInt32(7)),
                ["effect_size"] = PieceText(reader.GetInt64(8)), ["effect_value"] = PieceText(reader.GetInt64(9)),
                ["assessment_score"] = PieceText(reader.GetInt32(5))
            });
        }
        return result;
    }

    private async Task<JsonObject> EditKaleidoscopeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, JsonObject body, DateTimeOffset now, CancellationToken ct)
    {
        var selected = PieceAuthIds(body, "piece_auth_ids");
        await EnsurePieceBattleIdleAsync(c, t, user, mode, ct);
        await EnsureKaleidoscopeNotAssessedAsync(c, t, user, mode, id, ct);
        var pieces = await ReadOwnedPiecesAsync(c, t, user, mode, id, ct);
        var owned = pieces.Select(node => node!.AsObject()).ToDictionary(row => LongNumber(row, "auth_id"));
        if (selected.Any(auth => !owned.ContainsKey(auth)))
            throw Error("specialized_piece_not_owned", "只能装备当前活动中已持有的结晶。");
        var maxCost = Convert.ToInt32(await ScalarAsync(c, t,
            $"SELECT max_cost FROM player_{mode}_kaleidoscopes WHERE user_id=@user AND {mode}_id=@id FOR UPDATE;",
            ct, ("user", user), ("id", id)) ?? 0, CultureInfo.InvariantCulture);
        var selectedRows = selected.Select(auth => owned[auth]).ToArray();
        if (mode == "raid") maxCost = RaidKaleidoscopeCapacity(id, selectedRows);
        else maxCost = TotalWarKaleidoscopeCapacity(id, selectedRows);
        if (selected.Length > 0 && maxCost == 0)
            throw Error("kaleidoscope_capacity_not_recovered", "万华镜初始容量规则尚未恢复，暂不能装备结晶。");
        var cost = selectedRows.Sum(row => (long)Number(row, "cost"));
        if (cost > maxCost)
            throw Error("kaleidoscope_cost_exceeded", "结晶总容量超过万华镜上限。");
        var projected = ProjectKaleidoscope(mode, id, maxCost, selectedRows);
        await ExecuteAsync(c, t, $"""
            UPDATE player_{mode}_pieces SET is_in_kaleidoscope=auth_id=ANY(@ids),updated_at=@now
            WHERE user_id=@user AND {mode}_id=@id AND disposed_at IS NULL;
            INSERT INTO player_{mode}_kaleidoscopes(user_id,{mode}_id,max_cost,cost,assessment_score,created_at,updated_at)
            VALUES(@user,@id,@max,@cost,@score,@now,@now)
            ON CONFLICT(user_id,{mode}_id) DO UPDATE SET max_cost=EXCLUDED.max_cost,cost=EXCLUDED.cost,
                assessment_score=EXCLUDED.assessment_score,updated_at=EXCLUDED.updated_at;
            """, ct, ("user", user), ("id", id), ("ids", selected), ("now", now), ("max", maxCost),
            ("cost", checked((int)cost)), ("score", Number(projected, "assessment_score")));
        if (mode == "totalwar")
        {
            // Keep the native bare save DTO and update the shared cache used
            // by the overview; its success callback ignores the bare DTO.
            projected["updated_user_data"] = new JsonObject
            {
                ["user_totalwar_kaleidoscope"] = projected.DeepClone(),
                ["user_totalwar_pieces"] = await ReadOwnedPiecesAsync(c, t, user, mode, id, ct)
            };
            return projected;
        }
        return new JsonObject
        {
            ["user_raid_kaleidoscope"] = projected,
            ["user_raid_pieces"] = await ReadOwnedPiecesAsync(c, t, user, mode, id, ct)
        };
    }

    // Called under the player asset lock, including preview and sublimation.
    private static Task<object?> PieceSaleBalanceAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, CancellationToken ct) =>
        mode == "raid"
            ? ScalarAsync(c, t, "SELECT amount FROM player_asset_balances WHERE user_id=@user AND assortment_type=1101 AND asset_id=0;",
                ct, ("user", user))
            : ScalarAsync(c, t, "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user AND totalwar_id=@id;",
                ct, ("user", user), ("id", id));

    private static long PieceSaleCredit(string mode, object? balance, long gross) =>
        PlayerAssetPolicy.SaleCredit(Convert.ToInt64(balance, CultureInfo.InvariantCulture), gross, mode == "raid"
            ? NativeHoldingCapGameSettingsProjectionPolicy.MaxNumOrdinaryCoin
            : NativeHoldingCapGameSettingsProjectionPolicy.MaxNumPointCurrency);

    private async Task<JsonObject> ChangePiecesAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, string route, JsonObject body, string operationId,
        DateTimeOffset now, CancellationToken ct, int maximumDisposeCount = 1000)
    {
        var dispose = route.Contains("_dispose_", StringComparison.Ordinal);
        var pieces = await ReadOwnedPiecesAsync(c, t, user, mode, id, ct);
        // Native save sends the full inventory partition, not a lock delta.
        // Keep disposal batches bounded, but allow a lock snapshot of every owned piece.
        var maximumCount = dispose ? maximumDisposeCount : Math.Max(1000, pieces.Count);
        var locked = PieceAuthIds(body, dispose ? "auth_ids" : "lock_auth_ids", maximumCount);
        long[] unlocked = dispose ? [] : PieceAuthIds(body, "unlock_auth_ids", maximumCount);
        if (locked.Intersect(unlocked).Any())
            throw Error("invalid_specialized_pieces", "同一结晶不能同时锁定和解锁。");
        if (dispose) await EnsurePieceBattleIdleAsync(c, t, user, mode, ct);
        var owned = pieces.Select(node => node!.AsObject()).ToDictionary(row => LongNumber(row, "auth_id"));
        if (locked.Concat(unlocked).Any(auth => !owned.ContainsKey(auth)))
            throw Error("specialized_piece_not_owned", "只能修改当前活动中已持有的结晶。");
        if (dispose && locked.Any(auth => owned[auth]["is_locked"]!.GetValue<string>() == "1" ||
                owned[auth]["is_in_kaleidoscope"]!.GetValue<string>() == "1"))
            throw Error("specialized_piece_protected", "锁定或已装备的结晶不能分解。");
        var balance = dispose ? await PieceSaleBalanceAsync(c, t, user, mode, id, ct) : null;
        var gross = !dispose ? 0 : mode == "totalwar"
            ? locked.Sum(auth => (long)TotalWarPieceSaleValue(Number(owned[auth], "rarity")))
            : locked.Sum(auth => (long)RaidPieceSaleValue(Number(owned[auth], "rarity")));
        var reward = PieceSaleCredit(mode, balance, gross);
        var mutation = dispose ? "status=0,disposed_at=@now" : "status=1,is_locked=auth_id=ANY(@locked)";
        await ExecuteAsync(c, t, $"""
            UPDATE player_{mode}_pieces SET {mutation},updated_at=@now
            WHERE user_id=@user AND {mode}_id=@id AND disposed_at IS NULL
              AND (auth_id=ANY(@locked) OR auth_id=ANY(@unlocked));
            """, ct, ("user", user), ("id", id), ("locked", locked), ("unlocked", unlocked), ("now", now));
        var changed = new JsonArray();
        foreach (var auth in locked.Concat(unlocked))
        {
            var row = owned[auth].DeepClone().AsObject();
            if (dispose) row["status"] = "0";
            else row["is_locked"] = locked.Contains(auth) ? "1" : "0";
            changed.Add(row);
        }
        if (mode == "raid")
        {
            if (reward > 0)
                await CreditRaidPieceCoinsAsync(c, t, user, id,
                    $"specialized/raid_dispose_raid_pieces:{operationId}", "specialized-raid-piece", reward, now, ct);
            var raid = new JsonObject { ["user_raid_pieces"] = changed };
            if (gross > reward) raid["sale_discarded"] = PieceText(gross - reward);
            return raid;
        }

        if (reward > 0)
        {
            var sourceKey = $"specialized/totalwar_dispose_totalwar_pieces:{operationId}";
            await ExecuteAsync(c, t, """
                INSERT INTO player_totalwar_statuses(user_id,totalwar_id,total_another_point,another_point,created_at,updated_at)
                VALUES(@user,@id,@reward,@reward,@now,@now)
                ON CONFLICT(user_id,totalwar_id) DO UPDATE SET
                    total_another_point=player_totalwar_statuses.total_another_point+EXCLUDED.total_another_point,
                    another_point=player_totalwar_statuses.another_point+EXCLUDED.another_point,updated_at=@now;
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user,@source,@kind,@id,1033,0,@reward,@now);
                """, ct, ("user", user), ("id", id), ("reward", reward), ("now", now),
                ("source", sourceKey), ("kind", "specialized-totalwar-piece"));
        }
        var response = new JsonObject
        {
            ["updated_user_data"] = new JsonObject
            {
                ["user_totalwar_pieces"] = changed,
                ["user_totalwar_status"] = await ReadTotalWarStatusAsync(c, t, user, id, ct)
            }
        };
        if (gross > reward) response["sale_discarded"] = PieceText(gross - reward);
        return response;
    }

    private async Task CreditRaidPieceCoinsAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int id,
        string source, string sourceKind, long amount, DateTimeOffset now, CancellationToken ct)
    {
        if (assets is null)
            throw Error("specialized_storage_unavailable", "玩法奖励需要 PostgreSQL 存储。");
        await assets.InsertLedgerEntriesInTransactionAsync(c, t,
            [new PlayerAssetLedgerEntry(null, user, source, sourceKind, id, 1101, 0, amount, now)],
            ignoreDuplicates: false, ct);
    }

    // User-approved local compatibility values, shared by manual and assessment disposal.
    internal static int RaidPieceSaleValue(int rarity) => rarity switch
    {
        1 => 100,
        2 => 300,
        3 => 1000,
        4 => 3000,
        5 => 10000,
        _ => throw Error("invalid_specialized_piece_rarity", "跡形稀有度超出支持范围。")
    };

    internal static int TotalWarPieceSaleValue(int rarity) => rarity switch
    {
        1 => 10,
        2 => 30,
        3 => 100,
        4 => 300,
        5 => 1000,
        _ => throw Error("invalid_specialized_piece_rarity", "跡形稀有度超出支持范围。")
    };

    private async Task<JsonObject> ReadKaleidoscopeAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, CancellationToken ct, JsonArray? ownedPieces = null)
    {
        var assessedBoard = await ScalarAsync(c, t, """
            SELECT kaleidoscope_json::text FROM player_kaleidoscope_assessments
            WHERE user_id=@user AND mode=@mode AND event_id=@id;
            """, ct, ("user", user), ("mode", mode), ("id", id));
        if (assessedBoard is string frozenBoard)
            return JsonNode.Parse(frozenBoard)!.AsObject();
        var pieces = ownedPieces ?? await ReadOwnedPiecesAsync(c, t, user, mode, id, ct);
        return BuildKaleidoscope(mode, id, pieces);
    }

    private JsonObject BuildKaleidoscope(string mode, int id, JsonArray pieces)
    {
        var selected = pieces.Select(node => node!.AsObject())
            .Where(row => row["is_in_kaleidoscope"]!.GetValue<string>() == "1").ToArray();
        var maxCost = mode == "raid" ? RaidKaleidoscopeCapacity(id, selected)
            : TotalWarKaleidoscopeCapacity(id, selected);
        return ProjectKaleidoscope(mode, id, maxCost, selected);
    }

    // Consumed pieces stay consumed. Only top-page display may read the
    // decorated receipt snapshot; ownership and mutations use ReadOwnedPieces.
    private async Task<(JsonArray Pieces, JsonObject Board)> ReadKaleidoscopeProjectionAsync(
        NpgsqlConnection c, NpgsqlTransaction t, long user, string mode, int id, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT pieces_json::text, kaleidoscope_json::text FROM player_kaleidoscope_assessments
            WHERE user_id=@user AND mode=@mode AND event_id=@id;
            """, c, t);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("mode", mode);
        command.Parameters.AddWithValue("id", id);
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            if (await reader.ReadAsync(ct))
            {
                var pieces = new JsonArray(JsonNode.Parse(reader.GetString(0))!.AsArray()
                    .Where(piece => piece!["is_in_kaleidoscope"]?.ToString() == "1")
                    .Select(piece => piece!.DeepClone()).ToArray());
                return (pieces, JsonNode.Parse(reader.GetString(1))!.AsObject());
            }
        }
        var ownedPieces = await ReadOwnedPiecesAsync(c, t, user, mode, id, ct);
        return (ownedPieces, BuildKaleidoscope(mode, id, ownedPieces));
    }

    // Native GetAddMaxCost includes equipped type-11 effects. A capacity link in
    // slot 1 replaces that subtotal (RVA 0x20DDBC0); all recovered capacity links
    // occupy slot 1 of element 105, so use the link value when one is active.
    private int RaidKaleidoscopeCapacity(int id, IReadOnlyList<JsonObject> pieces)
    {
        var effects = raidCatalog.PieceEffects.ToDictionary(row => Number(row, "id"));
        var assessment = raidCatalog.EvaluateKaleidoscope(id,
            pieces.Select(row => new RaidPieceSlot(Number(row, "raid_piece_element_id"), Number(row, "rarity"))));
        var pieceCapacity = pieces.Where(row => effects.TryGetValue(Number(row, "raid_piece_effect_id"), out var effect) &&
                Number(effect, "effect_type") == 11)
            .Sum(row => LongNumber(row, "effect_value"));
        var capacityLinks = assessment.Combinations.SelectMany(combination => combination.Effects)
            .Where(effect => Number(effects[effect.EffectId], "effect_type") == 11)
            .ToArray();
        return checked((int)(NativeBattleGameSettingsProjectionPolicy.KaleidoscopeInitialMaxCost +
            (capacityLinks.Length == 0 ? pieceCapacity : capacityLinks.Sum(effect => effect.EffectValue))));
    }

    private int TotalWarKaleidoscopeCapacity(int id, IReadOnlyList<JsonObject> pieces)
    {
        var effects = totalWarCatalog.PieceEffects.ToDictionary(row => Number(row, "id"));
        var assessment = totalWarCatalog.EvaluateKaleidoscope(id,
            pieces.Select(row => new TotalWarPieceSlot(Number(row, "totalwar_piece_element_id"), Number(row, "rarity"))));
        var pieceCapacity = pieces.Where(row => effects.TryGetValue(Number(row, "totalwar_piece_effect_id"), out var effect) &&
                Number(effect, "effect_type") == 11)
            .Sum(row => LongNumber(row, "effect_value"));
        var capacityLinks = assessment.Combinations.SelectMany(combination => combination.Effects)
            .Where(effect => Number(effects[effect.EffectId], "effect_type") == 11)
            .ToArray();
        return checked((int)(NativeBattleGameSettingsProjectionPolicy.KaleidoscopeInitialMaxCost +
            (capacityLinks.Length == 0 ? pieceCapacity : capacityLinks.Sum(effect => effect.EffectValue))));
    }

    private JsonObject ProjectKaleidoscope(string mode, int id, int maxCost, IReadOnlyList<JsonObject> pieces)
    {
        var effects = new JsonArray();
        foreach (var group in pieces.GroupBy(row => Number(row, mode + "_piece_effect_id")).OrderBy(group => group.Key))
            effects.Add(new JsonObject { [mode + "_piece_effect_id"] = PieceText(group.Key),
                ["effect_value"] = PieceText(group.Sum(row => LongNumber(row, "effect_value"))) });
        var combinations = new JsonArray();
        int combinationScore;
        if (mode == "raid")
        {
            var assessment = raidCatalog.EvaluateKaleidoscope(id,
                pieces.Select(row => new RaidPieceSlot(Number(row, "raid_piece_element_id"), Number(row, "rarity"))));
            combinationScore = assessment.TotalScore;
            foreach (var combination in assessment.Combinations)
                combinations.Add(CombinationJson(mode, combination.ElementId, combination.Priority,
                    combination.Effects.Select(effect => (effect.EffectId, effect.EffectValue))));
        }
        else
        {
            var assessment = totalWarCatalog.EvaluateKaleidoscope(id,
                pieces.Select(row => new TotalWarPieceSlot(Number(row, "totalwar_piece_element_id"), Number(row, "rarity"))));
            combinationScore = assessment.TotalScore;
            foreach (var combination in assessment.Combinations)
                combinations.Add(CombinationJson(mode, combination.ElementId, combination.Priority,
                    combination.Effects.Select(effect => (effect.EffectId, effect.EffectValue))));
        }
        return new JsonObject
        {
            [mode + "_id"] = PieceText(id), ["max_cost"] = PieceText(maxCost),
            ["cost"] = PieceText(pieces.Sum(row => (long)Number(row, "cost"))),
            ["assessment_score"] = PieceText(checked(combinationScore + pieces.Sum(row => Number(row, "rarity")))),
            ["piece_effects"] = effects, ["combination_effects"] = combinations
        };
    }

    private static JsonObject CombinationJson(string mode, int element, int priority,
        IEnumerable<(int EffectId, int EffectValue)> effects) => new()
    {
        [mode + "_piece_element_id"] = PieceText(element), ["priority"] = PieceText(priority),
        ["effects"] = new JsonArray(effects.Select(effect => (JsonNode)new JsonObject
        { [mode + "_piece_effect_id"] = PieceText(effect.EffectId), ["effect_value"] = PieceText(effect.EffectValue) }).ToArray())
    };

    internal static (int Top, int Bottom, bool IncludeSelf) PieceRankingRange(JsonObject body)
    {
        var top = Number(body, "rank_top");
        var bottom = Number(body, "rank_bottom");
        if (top < 1 || bottom < top || bottom > 1_000_000 || (long)bottom - top >= 1000)
            throw Error("invalid_specialized_ranking_range", "排行榜查询范围不正确。");
        var self = body["is_self_record"] is null ? 0 : Number(body, "is_self_record");
        if (self is not (0 or 1))
            throw Error("invalid_specialized_ranking_range", "排行榜查询参数不正确。");
        return (top, bottom, self == 1);
    }

    private async Task<JsonObject> ReadPieceRankingAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string mode, int id, string route, JsonObject body, CancellationToken ct)
    {
        var range = PieceRankingRange(body);
        if (mode == "totalwar")
            return await ReadTotalWarRankingAsync(c, t, user, id, route, body, ct);
        var detail = route.EndsWith("_detail", StringComparison.Ordinal);
        var wins = route.Contains("win_count", StringComparison.Ordinal);
        var metric = wins ? "win_count" : "max_level";
        // The achieved deck comes from the first persisted clear of the highest level.
        await using var command = new NpgsqlCommand($"""
            WITH ranked AS MATERIALIZED (
                SELECT totals.*,
                    ROW_NUMBER() OVER(ORDER BY totals.{metric} DESC,
                        {(wins ? "totals.last_win" : "totals.achieved_at")},totals.user_id) rank,
                    RANK() OVER(ORDER BY totals.{metric} DESC) rank_tie,COUNT(*) OVER() record_num,
                    MAX(totals.last_win) OVER() last_updated
                FROM raid_ranking_players totals
                JOIN players ON players.user_id=totals.user_id AND players.is_created
                WHERE totals.raid_id=@id
            ), page AS (
                SELECT * FROM ranked WHERE rank BETWEEN @top AND @bottom OR (@self AND user_id=@user)
            )
            SELECT page.user_id,{metric}::bigint,rank,rank_tie,{(wins ? "last_win" : "achieved_at")},
                CASE WHEN @detail AND NOT @wins THEN (battle.result_json->'ranking_decks')::text ELSE NULL END,
                record_num,last_updated
            FROM page LEFT JOIN player_raid_boss_battles battle ON @detail AND NOT @wins AND battle.battle_id=page.best_battle_id
            ORDER BY rank;
            """, c, t);
        Bind(command, ("id", id), ("top", range.Top), ("bottom", range.Bottom),
            ("self", !detail && range.IncludeSelf), ("user", user), ("detail", detail), ("wins", wins));
        var records = new JsonArray();
        var users = new List<long>();
        long count = 0;
        DateTimeOffset? latest = null;
        await using (var reader = await command.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                var achieved = reader.GetFieldValue<DateTimeOffset>(4);
                latest = reader.GetFieldValue<DateTimeOffset>(7);
                count = reader.GetInt64(6);
                var rankedUser = reader.GetInt64(0);
                users.Add(rankedUser);
                var row = new JsonObject
                {
                    ["user_id"] = PieceText(rankedUser), ["rank"] = PieceText(reader.GetInt64(2)),
                    [metric] = PieceText(reader.GetInt64(1)), ["achieved_time"] = RankingTime(achieved)
                };
                if (wins) row["rank_tie"] = PieceText(reader.GetInt64(3));
                if (detail && !wins)
                {
                    var decks = reader.IsDBNull(5) ? null : JsonNode.Parse(reader.GetString(5));
                    if (!IsRankingDeckSnapshot(decks, "raid"))
                        throw Error("raid_ranking_detail_not_recovered", "该次调伏战记录未保存完整编队快照，暂不能查看详情。");
                    row["deck_infos"] = ProjectRaidRankingDecks(decks!.AsArray());
                }
                records.Add(row);
            }
        }
        // Window aggregates produce no row when a requested page is beyond the end.
        if (records.Count == 0)
        {
            await using var totals = new NpgsqlCommand("""
                SELECT COUNT(*),MAX(battle.last_win) FROM raid_ranking_players battle
                JOIN players ON players.user_id=battle.user_id AND players.is_created
                WHERE battle.raid_id=@id;
                """, c, t);
            Bind(totals, ("id", id));
            await using var reader = await totals.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            count = reader.GetInt64(0);
            latest = reader.IsDBNull(1) ? null : reader.GetFieldValue<DateTimeOffset>(1);
        }
        var response = new JsonObject
        {
            ["ranking_user_infos"] = await RankingUsersAsync(c, t, user, users.ToArray(), detail, mode, ct)
        };
        if (detail)
        {
            if (!wins) response["max_level_ranking"] = new JsonObject
                { ["last_updated_time"] = RankingTime(latest), ["records"] = records };
            return response;
        }
        var ranking = new JsonObject { ["last_updated_time"] = RankingTime(latest),
            ["record_num"] = PieceText(count), ["records"] = records };
        if (wins) ranking["overflow_record_num"] = "0";
        response[metric + "_ranking"] = ranking;
        await AddRankingFriendInfoAsync(c, t, user, response, ct);
        return response;
    }

    private static bool IsRankingDeckSnapshot(JsonNode? node, string mode)
    {
        if (node is not JsonArray decks || decks.Count == 0) return false;
        return decks.All(deck => deck is JsonObject row && row["strength"] is not null &&
            row["effective_boosted_strength"] is not null && row["positions"] is JsonArray positions &&
            positions.All(position => position is JsonObject p && p[mode == "raid" ? "unit_level" : "level"] is not null &&
                p[mode == "raid" ? "unit_rank" : "rank"] is not null &&
                p[mode == "raid" ? "unit_promotion_level" : "promotion_level"] is not null &&
                p["equipments"] is JsonArray));
    }

    private static async Task<JsonArray> RankingUsersAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long actor, long[] users, bool detail, string mode, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand("""
            SELECT p.user_id,p.user_name,p.user_rank,p.favorite_unit_id,COALESCE(u.is_view_promotion,FALSE),
                (SELECT COUNT(*) FROM friend_relationships f WHERE f.is_friend AND p.user_id IN(f.low_user_id,f.high_user_id)),
                (SELECT COUNT(*) FROM friend_relationships f WHERE f.requester_user_id IS NOT NULL
                    AND f.requester_user_id<>p.user_id AND p.user_id IN(f.low_user_id,f.high_user_id)),
                COALESCE(s.profile_settings,0),COALESCE(s.friend_request_settings,0),
                CASE WHEN p.user_id=@actor THEN 0 WHEN r.is_friend THEN 5
                    WHEN r.requester_user_id=@actor THEN 1 WHEN r.requester_user_id=p.user_id THEN 2
                    WHEN r.low_user_id=@actor AND r.low_user_blocked THEN 3
                    WHEN r.high_user_id=@actor AND r.high_user_blocked THEN 3 ELSE 0 END
            FROM players p LEFT JOIN player_units u ON u.user_id=p.user_id AND u.unit_id=p.favorite_unit_id
            LEFT JOIN friend_social_settings s ON s.user_id=p.user_id
            LEFT JOIN friend_relationships r ON r.low_user_id=LEAST(@actor,p.user_id)
                AND r.high_user_id=GREATEST(@actor,p.user_id)
            WHERE p.user_id=ANY(@users) ORDER BY p.user_id;
            """, c, t);
        Bind(command, ("actor", actor), ("users", users));
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new JsonArray();
        while (await reader.ReadAsync(ct))
        {
            var row = new JsonObject { ["user_id"] = PieceText(reader.GetInt64(0)) };
            if (detail)
            {
                row["friend_num"] = PieceText(reader.GetInt64(5));
                row["friend_requested_num"] = PieceText(reader.GetInt64(6));
                row["friend_status"] = PieceText(reader.GetInt32(9));
                row["profile_settings"] = PieceText(reader.GetInt32(7));
                row["friend_request_settings"] = PieceText(reader.GetInt32(8));
                row["is_deleted"] = "0";
            }
            else
            {
                row["user_name"] = reader.GetString(1); row["user_rank"] = PieceText(reader.GetInt32(2));
                row["favorite_unit_id"] = PieceText(reader.GetInt32(3));
                row["is_view_promotion"] = reader.GetBoolean(4) ? "1" : "0"; row["is_deleted"] = "0";
            }
            result.Add(row);
        }
        return result;
    }

    private static async Task AddRankingFriendInfoAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, JsonObject response, CancellationToken ct)
    {
        var friends = new JsonArray();
        long requests = 0;
        await using var command = new NpgsqlCommand("""
            SELECT CASE WHEN low_user_id=@user THEN high_user_id ELSE low_user_id END,is_friend,requester_user_id
            FROM friend_relationships WHERE @user IN(low_user_id,high_user_id) ORDER BY low_user_id,high_user_id;
            """, c, t);
        Bind(command, ("user", user));
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            // Add(string) creates a customized JsonValue which cannot be
            // written with the protocol's explicit serializer options.
            if (reader.GetBoolean(1)) friends.Add((JsonNode?)JsonValue.Create(PieceText(reader.GetInt64(0))));
            if (!reader.IsDBNull(2) && reader.GetInt64(2) != user) requests++;
        }
        response["friend_user_ids"] = friends;
        response["user_friend_info"] = new JsonObject
            { ["friend_num"] = PieceText(friends.Count), ["friend_request_num"] = PieceText(requests) };
    }

    // Ranking dates are displayed as wall-clock text; use Beijing time at this boundary.
    private static string RankingTime(DateTimeOffset? value) =>
        (value?.ToOffset(TimeSpan.FromHours(8)) ?? DateTimeOffset.UnixEpoch)
            .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string PieceText(long value) => value.ToString(CultureInfo.InvariantCulture);
}
