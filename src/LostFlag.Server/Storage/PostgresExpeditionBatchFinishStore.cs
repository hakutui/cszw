using System.Text.Json;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    public async Task<string> FinishBatchAsync(ExpeditionBatchFinishCommand command, CancellationToken ct)
    {
        ExpeditionBatchFinishPolicy.Validate(command.AuthIds, command.OperationId);
        var userId = command.Session.UserId;
        var now = command.FinishedAtUtc.ToUniversalTime();
        var ids = command.AuthIds.Order().ToArray();
        var requestJson = JsonSerializer.Serialize(ids);
        await using var c = await OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await PostgresPlayerAssetLock.AcquireAsync(c, t, userId, ct);
        await LockUserAsync(c, t, userId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, command.Session, ct);
        var key = command.OperationId is null ? null : $"explicit:{command.OperationId}";
        if (key is not null && await ReadBatchClaimAsync(c, t, userId, key, requestJson, ct) is { } explicitReplay)
            return explicitReplay;

        var before = new List<ExpeditionRequestState>(ids.Length);
        foreach (var id in ids)
            before.Add(await ReadForUpdateAsync(c, t, userId, id, ct)
                ?? throw new ProtocolException("expedition_not_found", "未找到所选远征，请刷新列表。"));
        // Native requests carry no operation ID. Their immutable run IDs provide
        // replay identity without permanently deduplicating a later permanent run.
        var legacyKey = $"runs:{string.Join(',', before.Select(s => s.RunId.ToString("N")))}";
        var prior = await ReadBatchClaimAsync(c, t, userId, legacyKey, requestJson, ct);
        if (prior is not null)
        {
            if (key is not null)
            {
                await SaveBatchClaimAsync(c, t, userId, key, requestJson, prior, now, ct);
                await t.CommitAsync(ct);
            }
            return prior;
        }
        foreach (var state in before) ExpeditionBatchFinishPolicy.RequireDue(state, now, command.RewardRevision);
        await RefreshAsync(c, t, userId, now, ct);
        var beforeAssets = await playerAssets.ReadInTransactionAsync(c, t, userId, true, ct);
        var completed = new List<ExpeditionRequestState>(before.Count);
        var grants = new List<PlayerAssetLedgerEntry>();
        // The same unit can be dispatched on several of the batched requests, so the
        // snapshots are aggregated across the whole batch: keep the first "before" seen
        // and the last "after" written. Reporting a single request's pair would hide the
        // EXP the other requests credited to that unit.
        var beforeUnits = new Dictionary<int, PlayerUnitRecord>();
        var afterUnits = new Dictionary<int, PlayerUnitRecord>();
        var unitExp = new List<ExpeditionBatchUnitExp>(before.Count);
        var settlements = new List<ExpeditionSettlementOutcome>(before.Count);
        foreach (var state in before)
        {
            var result = await FinishInTransactionAsync(c, t, new(userId, state.AuthId,
                command.SingleFingerprint(state.AuthId), command.RewardRevision, now, outcome =>
                {
                    settlements.Add(outcome);
                    grants.AddRange(outcome.Grants);
                    foreach (var unit in outcome.BeforeUnits) beforeUnits.TryAdd(unit.UnitId, unit);
                    foreach (var unit in outcome.AfterUnits) afterUnits[unit.UnitId] = unit;
                    unitExp.Add(new ExpeditionBatchUnitExp(outcome.State.AuthId, outcome.CreditedUnitExp));
                    return command.SingleResponseFactory(outcome);
                }), ct);
            completed.Add(result.State);
        }
        var afterAssets = await playerAssets.ReadInTransactionAsync(c, t, userId, true, ct);
        var remaining = await ReadActiveForUpdateAsync(c, t, userId, ct);
        var response = command.ResponseFactory(new(before, completed, remaining, beforeAssets, afterAssets, grants)
        {
            BeforeUnits = beforeUnits.Values.OrderBy(unit => unit.UnitId).ToArray(),
            AfterUnits = afterUnits.Values.OrderBy(unit => unit.UnitId).ToArray(),
            UnitExpInfo = unitExp,
            Settlements = settlements
        });
        await SaveBatchClaimAsync(c, t, userId, legacyKey, requestJson, response, now, ct);
        if (key is not null) await SaveBatchClaimAsync(c, t, userId, key, requestJson, response, now, ct);
        await t.CommitAsync(ct);
        return response;
    }

    private static async Task<string?> ReadBatchClaimAsync(NpgsqlConnection c, NpgsqlTransaction t, long userId,
        string key, string request, CancellationToken ct)
    {
        await using var query = new NpgsqlCommand("SELECT request_json=@request::jsonb,response_json " +
            "FROM player_expedition_batch_claims WHERE user_id=@user_id AND operation_key=@key;", c, t);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("key", key);
        query.Parameters.AddWithValue("request", request);
        await using var r = await query.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        if (!r.GetBoolean(0))
            throw new ProtocolException("expedition_batch_operation_conflict", "此操作编号已用于其他远征，请重新选择。");
        return r.GetString(1);
    }

    private static async Task SaveBatchClaimAsync(NpgsqlConnection c, NpgsqlTransaction t, long userId,
        string key, string request, string response, DateTimeOffset now, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("INSERT INTO player_expedition_batch_claims " +
            "(user_id,operation_key,request_json,response_json,completed_at) VALUES(@user_id,@key,@request::jsonb,@response,@now);", c, t);
        q.Parameters.AddWithValue("user_id", userId);
        q.Parameters.AddWithValue("key", key);
        q.Parameters.AddWithValue("request", request);
        q.Parameters.AddWithValue("response", response);
        q.Parameters.AddWithValue("now", now);
        await q.ExecuteNonQueryAsync(ct);
    }
}
