using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresRuinInventoryMutationStore
{
    private readonly bool treasureBulkEnabled = configuration.GetValue<bool>("Warehouse193:Enabled");
    private readonly long[] treasureBulkTestUsers = configuration.GetSection("Warehouse193:TestUserIds").Get<long[]>() ?? [];

    internal async Task<JsonObject> BulkPreviewAsync(FriendSession session, string requestId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString); await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await AuthorizeTreasureBulkAsync(c, t, session, ct);
        RequireTreasureBulkEnabled(session.UserId);
        if (await ReadTreasureJobAsync(c, t, session.UserId, null, ct) is not null)
            throw Error("treasure_bulk_active", "还有未完成的合开，请先恢复上次进度。");
        var now = await TreasureBulkClockAsync(c, t, ct);
        var claim = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId, TreasureBulkPolicy.PreviewRoute,
            requestId, TreasureBulkPolicy.Revision, now, ct);
        TreasureBulkQuote quote;
        if (claim.Status == PostgresPlayerOperationClaimStatus.Replayed)
            quote = JsonSerializer.Deserialize<TreasureBulkQuote>(claim.ResponseJson!)!;
        else
        {
            if (claim.Status != PostgresPlayerOperationClaimStatus.Started) throw TreasureBulkConflict();
            quote = new(requestId, now.AddMinutes(10), TreasureBulkPolicy.Snapshot(treasures,
                await assets.ReadInTransactionAsync(c, t, session.UserId, true, ct)));
            await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId, TreasureBulkPolicy.PreviewRoute,
                requestId, TreasureBulkPolicy.Revision, JsonSerializer.Serialize(quote), now, ct);
        }
        await t.CommitAsync(ct); return TreasureBulkPolicy.Preview(quote);
    }

    internal async Task<JsonObject> BulkConfirmAsync(FriendSession session, string quoteId, string requestId, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString); await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct); await AuthorizeTreasureBulkAsync(c, t, session, ct);
        var now = await TreasureBulkClockAsync(c, t, ct);
        var fingerprint = ItemBulkExchangePolicy.Fingerprint("treasure:" + quoteId);
        var op = await PostgresPlayerOperationStore.ClaimAsync(c, t, session.UserId, TreasureBulkPolicy.ConfirmRoute,
            requestId, fingerprint, now, ct);
        if (op.Status == PostgresPlayerOperationClaimStatus.Replayed)
        {
            var jobId = JsonNode.Parse(op.ResponseJson!)!["job_id"]!.GetValue<string>();
            var replay = await ReadTreasureJobAsync(c, t, session.UserId, jobId, ct) ?? throw TreasureBulkConflict();
            await t.CommitAsync(ct); return TreasureBulkPolicy.Progress(replay);
        }
        if (op.Status != PostgresPlayerOperationClaimStatus.Started) throw TreasureBulkConflict();
        // Quote ID is also the job identity: a new HTTP request cannot start the same selection twice.
        var job = await ReadTreasureJobAsync(c, t, session.UserId, quoteId, ct);
        if (job is null)
        {
            RequireTreasureBulkEnabled(session.UserId);
            if (await ReadTreasureJobAsync(c, t, session.UserId, null, ct) is not null)
                throw Error("treasure_bulk_active", "还有未完成的合开，请先恢复上次进度。");
            var raw = await PostgresPlayerOperationStore.ReadCompletedAsync(c, t, session.UserId, TreasureBulkPolicy.PreviewRoute,
                quoteId, TreasureBulkPolicy.Revision, ct);
            var quote = raw is null ? null : JsonSerializer.Deserialize<TreasureBulkQuote>(raw);
            if (quote is null || quote.ExpiresAt <= now) throw TreasureBulkRefresh();
            var snapshot = TreasureBulkPolicy.Snapshot(treasures, await assets.ReadInTransactionAsync(c, t, session.UserId, true, ct));
            if (!TreasureBulkPolicy.Same(quote.Snapshot, snapshot)) throw TreasureBulkRefresh();
            if (snapshot.Total == 0) throw Error("treasure_bulk_empty", "没有可开启的封壳。");
            job = new(quoteId, quoteId, snapshot, snapshot.Inventory, 0, 0, "active");
            await using var insert = new NpgsqlCommand("""
                INSERT INTO warehouse_treasure_jobs(user_id,job_id,quote_id,snapshot_json,remaining_json,total_count,created_at,updated_at)
                VALUES(@user,@job,@job,@snapshot,@remaining,@total,@now,@now);
                """, c, t);
            insert.Parameters.AddWithValue("user", session.UserId); insert.Parameters.AddWithValue("job", job.Id);
            insert.Parameters.AddWithValue("snapshot", JsonSerializer.Serialize(snapshot));
            insert.Parameters.AddWithValue("remaining", JsonSerializer.Serialize(snapshot.Inventory));
            insert.Parameters.AddWithValue("total", snapshot.Total); insert.Parameters.AddWithValue("now", now);
            await insert.ExecuteNonQueryAsync(ct);
        }
        var progress = TreasureBulkPolicy.Progress(job);
        await PostgresPlayerOperationStore.CompleteAsync(c, t, session.UserId, TreasureBulkPolicy.ConfirmRoute,
            requestId, fingerprint, progress.ToJsonString(), now, ct);
        await t.CommitAsync(ct); return progress;
    }

    internal async Task<JsonObject> BulkExecuteAsync(FriendSession session, string jobId, int sequence,
        DateTimeOffset protocolNow, CancellationToken ct)
    {
        // Match the single-open path: protocol wall time is JST; PostgreSQL
        // timestamptz writes require UTC, including synonym/module grant rows.
        protocolNow = RuinExplorationClock.FromProtocol(protocolNow);
        // Persist random results before settlement. Even a failed grant or process crash cannot redraw them.
        await PrepareTreasureBatchAsync(session, jobId, sequence, ct);
        await using var c = new NpgsqlConnection(connectionString); await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct); await AuthorizeTreasureBulkAsync(c, t, session, ct);
        var job = await ReadTreasureJobAsync(c, t, session.UserId, jobId, ct) ?? throw TreasureBulkMissing();
        var batch = await ReadTreasureBatchAsync(c, t, session.UserId, jobId, sequence, ct) ?? throw TreasureBulkMissing();
        var replayed = batch.Receipt is not null;
        JsonObject body;
        if (batch.Receipt is { } stored) body = JsonNode.Parse(stored)!.AsObject();
        else
        {
            if (job.State != "active" || sequence != job.NextSequence) throw TreasureBulkConflict();
            var line = job.Remaining.Single(i => i.Id == batch.TreasureId);
            if (line.Count < batch.Count) throw new InvalidOperationException("Prepared batch exceeds confirmed remaining selection.");
            body = BuildTreasureOpenResponse(batch.Draw);
            var mutations = new[] { new PlayerAssetMutation(10201, batch.TreasureId, -batch.Count) }
                .Concat(RuinSynonymRewardPolicy.WithSlotUnlockItems(batch.Draw.Rewards)).ToArray();
            await TransactAsync(c, t, session.UserId, "treasure-open-all", batch.TreasureId, mutations, body, protocolNow, ct);
            await AppendInventoryAsync(c, t, session.UserId, body, protocolNow, ct, [batch.TreasureId]);
            var opened = checked(job.OpenedCount + batch.Count);
            job = job with
            {
                OpenedCount = opened, NextSequence = checked(sequence + 1),
                State = opened == job.Snapshot.Total ? "completed" : "active",
                Remaining = job.Remaining.Select(i => i.Id == batch.TreasureId ? i with { Count = i.Count - batch.Count } : i).ToArray()
            };
            body["sequence"] = sequence; body["opened_treasure_id"] = batch.TreasureId; body["batch_count"] = batch.Count;
            // Absolute inventory is rebuilt on all responses; immutable receipts contain only batch outcome.
            StripTreasureBulkInventory(body);
            var now = await TreasureBulkClockAsync(c, t, ct);
            await using var update = new NpgsqlCommand("""
                UPDATE warehouse_treasure_batches SET response_json=@receipt,settled_at=@now
                WHERE user_id=@user AND job_id=@job AND sequence=@seq AND settled_at IS NULL;
                UPDATE warehouse_treasure_jobs SET remaining_json=@remaining,opened_count=@opened,
                    next_sequence=@next,state=@state,updated_at=@now,completed_at=CASE WHEN @state='completed' THEN @now ELSE NULL END
                WHERE user_id=@user AND job_id=@job;
                """, c, t);
            update.Parameters.AddWithValue("receipt", body.ToJsonString()); update.Parameters.AddWithValue("now", now);
            update.Parameters.AddWithValue("user", session.UserId); update.Parameters.AddWithValue("job", jobId);
            update.Parameters.AddWithValue("seq", sequence); update.Parameters.AddWithValue("remaining", JsonSerializer.Serialize(job.Remaining));
            update.Parameters.AddWithValue("opened", job.OpenedCount); update.Parameters.AddWithValue("next", job.NextSequence);
            update.Parameters.AddWithValue("state", job.State);
            if (await update.ExecuteNonQueryAsync(ct) != 2) throw new InvalidOperationException("Treasure progress was not committed atomically.");
        }
        body["job"] = TreasureBulkPolicy.Progress(job); body["replayed"] = replayed;
        await ReadTreasureBulkInventoryAsync(c, t, session.UserId, body, job, protocolNow, ct);
        await t.CommitAsync(ct); return body;
    }

    private async Task PrepareTreasureBatchAsync(FriendSession session, string jobId, int sequence, CancellationToken ct)
    {
        await using var c = new NpgsqlConnection(connectionString); await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct); await AuthorizeTreasureBulkAsync(c, t, session, ct);
        var job = await ReadTreasureJobAsync(c, t, session.UserId, jobId, ct) ?? throw TreasureBulkMissing();
        if (await ReadTreasureBatchAsync(c, t, session.UserId, jobId, sequence, ct) is not null)
        { await t.CommitAsync(ct); return; }
        if (job.State != "active" || sequence != job.NextSequence) throw TreasureBulkConflict();
        var line = job.Remaining.First(i => i.Count > 0); var count = (int)Math.Min(MaxTreasureOpenCount, line.Count);
        var before = await assets.ReadInTransactionAsync(c, t, session.UserId, true, ct);
        if (before.RuinAssets.Where(i => i.AssortmentType == 10201 && i.AssetId == line.Id).Sum(i => i.Amount) < count)
            throw Error("inventory_insufficient", "待开封壳数量不足，恢复库存后可继续本次进度。");
        var draw = treasures.Open(job.Snapshot.Definitions.Single(d => d.Id == line.Id), count);
        var now = await TreasureBulkClockAsync(c, t, ct);
        await using var insert = new NpgsqlCommand("""
            INSERT INTO warehouse_treasure_batches(user_id,job_id,sequence,treasure_id,open_count,draw_json,prepared_at)
            VALUES(@user,@job,@seq,@treasure,@count,@draw,@now);
            """, c, t);
        insert.Parameters.AddWithValue("user", session.UserId); insert.Parameters.AddWithValue("job", jobId);
        insert.Parameters.AddWithValue("seq", sequence); insert.Parameters.AddWithValue("treasure", line.Id);
        insert.Parameters.AddWithValue("count", count); insert.Parameters.AddWithValue("draw", JsonSerializer.Serialize(draw));
        insert.Parameters.AddWithValue("now", now); await insert.ExecuteNonQueryAsync(ct); await t.CommitAsync(ct);
    }

    internal async Task<JsonObject> BulkStatusAsync(FriendSession session, string? jobId, int afterSequence,
        DateTimeOffset now, CancellationToken ct)
    {
        now = RuinExplorationClock.FromProtocol(now);
        await using var c = new NpgsqlConnection(connectionString); await c.OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct); await AuthorizeTreasureBulkAsync(c, t, session, ct);
        var job = await ReadTreasureJobAsync(c, t, session.UserId, jobId, ct);
        if (job is null)
        {
            if (jobId is not null) throw TreasureBulkMissing();
            await t.CommitAsync(ct); return new JsonObject { ["status"] = "none" };
        }
        var result = TreasureBulkPolicy.Progress(job); var receipts = new JsonArray(); var cursor = afterSequence;
        await using (var command = new NpgsqlCommand("""
            SELECT sequence,response_json FROM warehouse_treasure_batches
            WHERE user_id=@user AND job_id=@job AND sequence>@after AND settled_at IS NOT NULL ORDER BY sequence LIMIT 10;
            """, c, t))
        {
            command.Parameters.AddWithValue("user", session.UserId); command.Parameters.AddWithValue("job", job.Id);
            command.Parameters.AddWithValue("after", afterSequence);
            await using var reader = await command.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct)) { cursor = reader.GetInt32(0); receipts.Add(JsonNode.Parse(reader.GetString(1))); }
        }
        result["receipts"] = receipts; result["last_receipt_sequence"] = cursor;
        result["has_more_receipts"] = cursor < job.NextSequence - 1;
        await ReadTreasureBulkInventoryAsync(c, t, session.UserId, result, job, now, ct);
        await t.CommitAsync(ct); return result;
    }

    private async Task ReadTreasureBulkInventoryAsync(NpgsqlConnection c, NpgsqlTransaction t, long user,
        JsonObject body, TreasureBulkJob job, DateTimeOffset now, CancellationToken ct)
    {
        var current = await assets.ReadInTransactionAsync(c, t, user, false, ct);
        var state = await PostgresRuinInventoryStore.ReadInTransactionAsync(c, t, user, ct);
        body["user_items"] = PlayerProtocolProjection.BuildUserItems(current);
        body["user_synonyms"] = RuinInventoryProtocolProjection.BuildUserSynonyms(current, state, now);
        body["user_treasures"] = RuinInventoryProtocolProjection.BuildUserTreasures(current, job.Snapshot.Inventory.Select(i => (long)i.Id));
        body["user_artifact_modules"] = RuinInventoryProtocolProjection.BuildUserArtifactModules(current, state);
        body["user_ruin_status"] = await PostgresRuinInventoryStore.BuildStatusAsync(c, t, user, current, ct);
    }
    private static void StripTreasureBulkInventory(JsonObject body)
    {
        foreach (var name in new[] { "user_items", "user_synonyms", "user_treasures", "user_artifact_modules", "user_ruin_status" })
            body.Remove(name);
    }
    private void RequireTreasureBulkEnabled(long user)
    {
        if (!treasureBulkEnabled && !treasureBulkTestUsers.Contains(user))
            throw Error("warehouse193_disabled", "一键仓库操作暂未开放。");
    }
    private static async Task AuthorizeTreasureBulkAsync(NpgsqlConnection c, NpgsqlTransaction t, FriendSession session, CancellationToken ct)
    {
        await PostgresPlayerAssetLock.AcquireAsync(c, t, session.UserId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, session, ct);
    }
    private static async Task<DateTimeOffset> TreasureBulkClockAsync(NpgsqlConnection c, NpgsqlTransaction t, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT clock_timestamp();", c, t);
        return new DateTimeOffset((DateTime)(await q.ExecuteScalarAsync(ct))!);
    }
    private static async Task<TreasureBulkJob?> ReadTreasureJobAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string? id, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT job_id,quote_id,snapshot_json,remaining_json,opened_count,next_sequence,state
            FROM warehouse_treasure_jobs WHERE user_id=@user AND
            ((@job::text IS NULL AND state='active') OR job_id=@job) FOR UPDATE;
            """, c, t);
        q.Parameters.AddWithValue("user", user); q.Parameters.AddWithValue("job", (object?)id ?? DBNull.Value);
        await using var r = await q.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) return null;
        return new(r.GetString(0), r.GetString(1), JsonSerializer.Deserialize<TreasureBulkSnapshot>(r.GetString(2))!,
            JsonSerializer.Deserialize<TreasureBulkLine[]>(r.GetString(3))!, r.GetInt64(4), r.GetInt32(5), r.GetString(6));
    }
    private static async Task<TreasureBulkBatch?> ReadTreasureBatchAsync(NpgsqlConnection c, NpgsqlTransaction t,
        long user, string job, int sequence, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("""
            SELECT treasure_id,open_count,draw_json,response_json FROM warehouse_treasure_batches
            WHERE user_id=@user AND job_id=@job AND sequence=@seq FOR UPDATE;
            """, c, t);
        q.Parameters.AddWithValue("user", user); q.Parameters.AddWithValue("job", job); q.Parameters.AddWithValue("seq", sequence);
        await using var r = await q.ExecuteReaderAsync(ct); if (!await r.ReadAsync(ct)) return null;
        return new(sequence, r.GetInt32(0), r.GetInt32(1), JsonSerializer.Deserialize<TreasureOpenResult>(r.GetString(2))!,
            r.IsDBNull(3) ? null : r.GetString(3));
    }
    private static async Task RequireNoBulkTreasureJobAsync(NpgsqlConnection c, NpgsqlTransaction t, long user, int treasureId, CancellationToken ct)
    {
        var job = await ReadTreasureJobAsync(c, t, user, null, ct);
        if (job?.Remaining.Any(i => i.Id == treasureId && i.Count > 0) == true)
            throw Error("treasure_bulk_active", "该封壳正在一键合开，请在1.9.3仓库恢复上次进度。");
    }
    private static ProtocolException TreasureBulkConflict() => Error("treasure_bulk_conflict", "合开进度已变化，请恢复进度后继续。");
    private static ProtocolException TreasureBulkRefresh() => Error("treasure_bulk_refresh", "封壳库存或预览已变化，请重新确认。");
    private static ProtocolException TreasureBulkMissing() => Error("treasure_bulk_not_found", "找不到本账号的合开记录。");
}
