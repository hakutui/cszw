using System.Text.Json;
using LostFlag.Server.Protocol;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed partial class PostgresExpeditionStore
{
    public async Task<string> AcceptBatchAsync(ExpeditionBatchAcceptCommand command, CancellationToken ct)
    {
        ExpeditionBatchAcceptPolicy.Validate(command.Input, command.OperationId);
        var userId = command.Session.UserId;
        var now = command.AcceptedAtUtc.ToUniversalTime();
        var selections = command.Input.Selections.OrderBy(s => s.AuthId).ToArray();
        var requestJson = JsonSerializer.Serialize(new ExpeditionBatchAcceptInput(selections,
            command.Input.DeckUpdates.OrderBy(d => d.DeckId).ToArray()));
        await using var c = await OpenAsync(ct);
        await using var t = await c.BeginTransactionAsync(ct);
        await LockExpeditionParticipantsAsync(c, t, userId,
            selections.Where(s => s.Mercenary is not null).Select(s => s.Mercenary!).ToArray(), ct);
        await LockUserAsync(c, t, userId, ct);
        await PostgresExpeditionDeckStore.AuthorizeAsync(c, t, command.Session, ct);
        var key = command.OperationId is null ? null : $"explicit:{command.OperationId}";
        if (key is not null && await ReadBatchAcceptAsync(c, t, userId, key, requestJson, ct) is { } explicitReplay)
            return explicitReplay;
        PermanentExpeditionRewardPolicy.RequireAvailableRevision(command.RewardRevision);
        await RefreshAsync(c, t, userId, now, ct);

        var before = new List<ExpeditionRequestState?>();
        foreach (var row in selections)
        {
            var state = await ReadForUpdateAsync(c, t, userId, row.AuthId, ct);
            ExpeditionOfferExpiryPolicy.RequireAvailable(state, now);
            ExpeditionDiscardPolicy.RequireNotDiscarded(state);
            if (state is null && row.AuthId != PermanentExpeditionPolicy.ResolveAuthId(userId))
                throw new ProtocolException("expedition_not_found", "未找到所选远征，请刷新列表。");
            before.Add(state);
        }
        // A completed permanent request is a new dispatch opportunity. Do not
        // permanently deduplicate it against the previous generation's run IDs.
        if (!selections.Select((s, i) => ExpeditionBatchAcceptPolicy.CanStart(before[i], userId, s.AuthId)).All(v => v))
        {
            var runKey = before.All(s => s is not null) ? BatchAcceptRunKey(before.Select(s => s!)) : null;
            var replay = runKey is null ? null : await ReadBatchAcceptAsync(c, t, userId, runKey, requestJson, ct);
            if (replay is null)
                throw new ProtocolException("expedition_batch_already_active", "所选远征已出发或已经领取，请刷新后重新选择。");
            if (key is not null)
            {
                await SaveBatchAcceptAsync(c, t, userId, key, requestJson, replay, now, ct);
                await t.CommitAsync(ct);
            }
            return replay;
        }

        // Validate only new dispatches, after both explicit and implicit replay paths.
        ExpeditionDiscardPolicy.RequireDispatchCapacity(
            await ReadActiveForUpdateAsync(c, t, userId, ct), selections.Length);
        var catalog = expeditionUnitCatalog ?? throw new InvalidOperationException("Expedition unit catalog is required.");
        var assigned = ExpeditionBatchAcceptPolicy.AssignAutomaticDecks(command.Input,
            await ReadActiveForUpdateAsync(c, t, userId, ct));
        var verifiedGuests = new Dictionary<int, int>();
        foreach (var row in assigned.Selections.Where(row => row.Mercenary is not null))
        {
            // Verify against the owner before the batch deck save as well as
            // dispatch. All owner locks are already held for this transaction.
            await FreezeExpeditionMercenaryAsync(c, t, userId, row.Mercenary!, now, ct);
            verifiedGuests.Add(row.DeckId, row.Mercenary!.UnitId);
        }
        await PostgresExpeditionDeckStore.SaveInTransactionAsync(c, t, userId, assigned.DeckUpdates, catalog, ct, verifiedGuests);
        var started = new List<ExpeditionRequestState>();
        foreach (var row in assigned.Selections.OrderBy(s => s.AuthId))
        {
            var result = await AcceptInTransactionAsync(c, t,
                new(userId, row.AuthId, row.DeckId, "[]", $"batch:{requestJson}", command.RewardRevision, now)
                { NativeSession = command.Session, Mercenary = row.Mercenary }, ct);
            started.Add(result.State);
        }
        var active = await ReadActiveForUpdateAsync(c, t, userId, ct);
        var response = command.ResponseFactory(active);
        await SaveBatchAcceptAsync(c, t, userId, BatchAcceptRunKey(started), requestJson, response, now, ct);
        if (key is not null) await SaveBatchAcceptAsync(c, t, userId, key, requestJson, response, now, ct);
        await t.CommitAsync(ct);
        return response;
    }

    private static string BatchAcceptRunKey(IEnumerable<ExpeditionRequestState> rows) =>
        $"runs:{string.Join(',', rows.OrderBy(s => s.AuthId).Select(s => s.RunId.ToString("N")))}";

    private static async Task<string?> ReadBatchAcceptAsync(NpgsqlConnection c, NpgsqlTransaction t, long userId,
        string key, string request, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT request_json=@request::jsonb,response_json " +
            "FROM player_expedition_batch_accepts WHERE user_id=@user_id AND operation_key=@key;", c, t);
        q.Parameters.AddWithValue("user_id", userId);
        q.Parameters.AddWithValue("key", key);
        q.Parameters.AddWithValue("request", request);
        await using var r = await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        if (!r.GetBoolean(0))
            throw new ProtocolException("expedition_batch_operation_conflict", "此操作编号或远征批次已使用不同的队伍设置，请重新选择。");
        return r.GetString(1);
    }

    private static async Task SaveBatchAcceptAsync(NpgsqlConnection c, NpgsqlTransaction t, long userId,
        string key, string request, string response, DateTimeOffset now, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("INSERT INTO player_expedition_batch_accepts " +
            "(user_id,operation_key,request_json,response_json,accepted_at) VALUES(@user_id,@key,@request::jsonb,@response,@now);", c, t);
        q.Parameters.AddWithValue("user_id", userId);
        q.Parameters.AddWithValue("key", key);
        q.Parameters.AddWithValue("request", request);
        q.Parameters.AddWithValue("response", response);
        q.Parameters.AddWithValue("now", now);
        await q.ExecuteNonQueryAsync(ct);
    }
}
