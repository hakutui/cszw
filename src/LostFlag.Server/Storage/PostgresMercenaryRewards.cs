using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal static class PostgresMercenaryRewards
{
    // Called only inside the successful new ticket transaction, after its ordered player locks.
    public static async Task RecordStartAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ticketId, long borrowerId, BattleMercenaryIdentitySnapshot identity, DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "INSERT INTO mercenary_battle_uses(ticket_id,borrower_user_id,owner_user_id,mercenary_id,auth_id," +
            "rule_revision,mode,business_date,started_at,reward_ordinary_coin) " +
            "VALUES(@ticket,@borrower,@owner,@slot,@auth,@revision,'normal',@day,@started,@coin);", connection, transaction);
        command.Parameters.AddWithValue("ticket", ticketId);
        command.Parameters.AddWithValue("borrower", borrowerId);
        command.Parameters.AddWithValue("owner", identity.OwnerUserId);
        command.Parameters.AddWithValue("slot", identity.MercenaryId);
        command.Parameters.AddWithValue("auth", identity.AuthId);
        command.Parameters.AddWithValue("revision", MercenaryRewardPolicy.Revision);
        command.Parameters.AddWithValue("day", GameBusinessCalendar.GetBusinessDate(startedAt));
        command.Parameters.AddWithValue("started", startedAt.ToUniversalTime());
        command.Parameters.AddWithValue("coin", MercenaryRewardPolicy.VictoryOrdinaryCoin);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // Finishing never takes the owner's asset lock. Claiming only locks already-settled rows;
    // this keeps opposite-direction starts/finishes/claims out of a two-owner lock cycle.
    public static async Task MarkSettledAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        Guid ticketId, long borrowerId, DateTimeOffset settledAt, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand("UPDATE mercenary_battle_uses SET settled_at=@now " +
            "WHERE ticket_id=@ticket AND borrower_user_id=@borrower AND settled_at IS NULL;", connection, transaction);
        command.Parameters.AddWithValue("now", settledAt.ToUniversalTime());
        command.Parameters.AddWithValue("ticket", ticketId);
        command.Parameters.AddWithValue("borrower", borrowerId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public static async Task<IReadOnlyList<MercenaryUseCount>> ReadUsesAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, long borrowerId, IReadOnlyList<MercenaryDirectoryEntry> entries,
        CancellationToken cancellationToken)
    {
        if (entries.Count == 0) return [];
        await using var command = new NpgsqlCommand("SELECT owner_user_id,mercenary_id,auth_id,use_count " +
            "FROM mercenary_directory_use_stats WHERE borrower_user_id=@borrower AND kind='normal' AND owner_user_id=ANY(@owners) " +
            "ORDER BY owner_user_id,mercenary_id,auth_id;", connection, transaction);
        command.Parameters.AddWithValue("borrower", borrowerId);
        command.Parameters.AddWithValue("owners", entries.Select(entry => entry.Owner.UserId).ToArray());
        var visible = entries.SelectMany(entry => entry.Supports)
            .Select(support => (support.OwnerUserId, support.MercenaryId, support.AuthId)).ToHashSet();
        var result = new List<MercenaryUseCount>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (visible.Contains((reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2))))
                result.Add(new(reader.GetInt64(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetInt64(3)));
        return result;
    }

    // Caller holds this owner's player asset lock and owns the operation/replay transaction.
    public static async Task<string> CollectAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        long ownerId, string operationKey, DateTimeOffset now, PostgresPlayerAssetStore assets,
        Func<JsonArray, string> responseFactory, CancellationToken cancellationToken)
    {
        var pending = new List<PendingReward>();
        // Preserve separate start/receive operation namespaces while accepting a full 128-char client ID.
        operationKey = $"mercenary-reward:{JsonSemanticFingerprint.Compute(JsonValue.Create(operationKey)!)}";
        foreach (var source in RewardSources)
        {
            await using var query = new NpgsqlCommand($"SELECT {source.Id},mercenary_id,reward_ordinary_coin,settled_at " +
                $"FROM {source.Table} WHERE owner_user_id=@owner AND settled_at IS NOT NULL AND claimed_at IS NULL " +
                $"ORDER BY settled_at,{source.Id} LIMIT @limit FOR UPDATE;", connection, transaction);
            query.Parameters.AddWithValue("owner", ownerId);
            query.Parameters.AddWithValue("limit", MercenaryRewardPolicy.ClaimBatchSize);
            await using var reader = await query.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                pending.Add(new(reader.GetGuid(0), reader.GetInt32(1), reader.GetInt32(2), source.Table,
                    reader.GetFieldValue<DateTimeOffset>(3)));
        }
        var balance = await assets.ReadInTransactionAsync(connection, transaction, ownerId, true, cancellationToken);
        var room = Math.Max(0, MercenaryRewardPolicy.ClaimBalanceCeiling - balance.OrdinaryCoin);
        var selected = new List<PendingReward>();
        foreach (var reward in pending.OrderBy(p => p.SettledAt).ThenBy(p => p.TicketId).ThenBy(p => p.Source)
                     .Take(MercenaryRewardPolicy.ClaimBatchSize))
        {
            if (reward.Coin > room) break;
            selected.Add(reward);
            room -= reward.Coin;
        }
        var totals = new Dictionary<int, long>();
        foreach (var source in RewardSources)
        {
            await using var count = new NpgsqlCommand($"SELECT mercenary_id,COUNT(*) FROM {source.Table} " +
            "WHERE owner_user_id=@owner AND settled_at IS NOT NULL AND claimed_at IS NULL " +
            "GROUP BY mercenary_id ORDER BY mercenary_id;", connection, transaction);
            count.Parameters.AddWithValue("owner", ownerId);
            await using var reader = await count.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                totals[reader.GetInt32(0)] = checked(totals.GetValueOrDefault(reader.GetInt32(0)) + reader.GetInt64(1));
        }
        var rewards = new JsonArray(totals.Select(group =>
        {
            var paid = selected.Where(reward => reward.Slot == group.Key).ToArray();
            return new JsonObject
            {
                ["mercenary_id"] = group.Key.ToString(CultureInfo.InvariantCulture),
                ["use_count"] = paid.Length.ToString(CultureInfo.InvariantCulture),
                ["reward_ordinary_coin"] = paid.Sum(reward => (long)reward.Coin).ToString(CultureInfo.InvariantCulture),
                ["is_overflow"] = paid.Length < group.Value ? "1" : "0"
            };
        }).ToArray());
        var response = responseFactory(rewards);
        if (string.IsNullOrWhiteSpace(response) || JsonNode.Parse(response) is not JsonObject)
            throw new InvalidOperationException("支援报酬的响应快照无效。");
        if (selected.Count == 0) return response;
        var result = await assets.TransactInTransactionAsync(connection, transaction,
            new PlayerAssetTransactionCommand(ownerId, operationKey, JsonSemanticFingerprint.Compute(JsonNode.Parse(response)!),
                "mercenary_reward", 0,
                [new(FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType, 0, selected.Sum(reward => (long)reward.Coin))],
                response, now), cancellationToken);
        if (result.Status != PlayerAssetTransactionStatus.Completed)
            throw new InvalidOperationException("支援报酬入账失败，未领取的报酬已保留。");
        foreach (var source in RewardSources)
        {
            var sourceRewards = selected.Where(r => r.Source == source.Table).ToArray();
            if (sourceRewards.Length == 0) continue;
            await using var update = new NpgsqlCommand($"UPDATE {source.Table} SET claimed_at=@now,claim_operation_key=@operation " +
                $"WHERE owner_user_id=@owner AND {source.Id}=ANY(@tickets) AND claimed_at IS NULL;", connection, transaction);
            update.Parameters.AddWithValue("now", now.ToUniversalTime());
            update.Parameters.AddWithValue("operation", operationKey);
            update.Parameters.AddWithValue("owner", ownerId);
            update.Parameters.AddWithValue("tickets", sourceRewards.Select(reward => reward.TicketId).ToArray());
            if (await update.ExecuteNonQueryAsync(cancellationToken) != sourceRewards.Length)
                throw new InvalidOperationException("支援报酬领取状态冲突，事务已回滚。");
        }
        return response;
    }

    private static readonly (string Table, string Id)[] RewardSources =
        [("mercenary_battle_uses", "ticket_id"), ("mercenary_expedition_uses", "run_id"),
            ("mercenary_gameplay_uses", "use_id")];
    private sealed record PendingReward(Guid TicketId, int Slot, int Coin, string Source, DateTimeOffset SettledAt);
}
