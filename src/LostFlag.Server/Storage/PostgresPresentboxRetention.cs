using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace LostFlag.Server.Storage;

public sealed record PresentboxLossNotice(int Id, long UserId, string Reason,
    IReadOnlyDictionary<string, decimal> Items, DateTimeOffset UpdatedAtUtc,
    DateTimeOffset ExpiresAtUtc, DateTimeOffset? ReadAtUtc);

internal sealed partial class PostgresPresentboxStore
{
    internal static async Task SetClockAsync(NpgsqlConnection c, NpgsqlTransaction t,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var q = new NpgsqlCommand("SELECT set_config('lostflag.present_now',@now,true)",c,t);
        q.Parameters.AddWithValue("now",now.ToUniversalTime().ToString("O",CultureInfo.InvariantCulture));
        await q.ExecuteNonQueryAsync(ct);
    }

    public async Task<int> CountPendingAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if(userId<=0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var c=await OpenAsync(cancellationToken);
        return await CountPendingInTransactionAsync(c, null, userId, nowUtc, cancellationToken);
    }

    public async Task<int> RefreshAndCountPendingAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var connection = await OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await PostgresPlayerAssetLock.AcquireAsync(connection, transaction, userId, cancellationToken);
        await PostgresExpeditionStore.RefreshDrawingCapacityAsync(connection, transaction, userId, nowUtc, cancellationToken);
        await ExpirePendingAsync(connection, transaction, userId, nowUtc, slotIds: null, cancellationToken);
        var count = await CountPendingInTransactionAsync(connection, transaction, userId, nowUtc, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return count;
    }

    private static async Task<int> CountPendingInTransactionAsync(NpgsqlConnection c, NpgsqlTransaction? t,
        long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var q=new NpgsqlCommand("SELECT COUNT(*)::integer FROM player_present_inbox WHERE user_id=@u AND state='pending' AND posted_at<=@now AND expires_at>@now",c,t);
        q.Parameters.AddWithValue("u",userId);q.Parameters.AddWithValue("now",nowUtc);
        return (int)(await q.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<IReadOnlyList<int>> ListUnreadLossNoticeIdsAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (userId <= 0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var connection = await OpenAsync(cancellationToken);
        return await ReadUnreadLossNoticeIdsAsync(connection, null, userId, nowUtc, cancellationToken);
    }

    private static async Task<IReadOnlyList<int>> ReadUnreadLossNoticeIdsAsync(NpgsqlConnection connection,
        NpgsqlTransaction? transaction, long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using var query = new NpgsqlCommand("SELECT notice_id FROM player_present_loss_notices WHERE user_id=@user AND read_at IS NULL AND expires_at>@now ORDER BY updated_at DESC,notice_id DESC LIMIT 64", connection, transaction);
        query.Parameters.AddWithValue("user", userId);
        query.Parameters.AddWithValue("now", nowUtc);
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        var ids = new List<int>();
        while (await reader.ReadAsync(cancellationToken)) ids.Add(reader.GetInt32(0));
        return ids;
    }

    public async Task<IReadOnlyList<PresentboxLossNotice>> ListLossNoticesAsync(long userId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if(userId<=0) throw new ArgumentOutOfRangeException(nameof(userId));
        await using var c=await OpenAsync(cancellationToken);
        await using var q=new NpgsqlCommand("SELECT notice_id,reason,items::text,updated_at,expires_at,read_at FROM player_present_loss_notices WHERE user_id=@u AND expires_at>@now ORDER BY updated_at DESC,notice_id DESC LIMIT 64",c);
        q.Parameters.AddWithValue("u",userId);q.Parameters.AddWithValue("now",nowUtc);
        await using var reader=await q.ExecuteReaderAsync(cancellationToken);var notices=new List<PresentboxLossNotice>();
        while(await reader.ReadAsync(cancellationToken)) notices.Add(new(reader.GetInt32(0),userId,reader.GetString(1),
            JsonSerializer.Deserialize<Dictionary<string,decimal>>(reader.GetString(2))!,
            reader.GetFieldValue<DateTimeOffset>(3),reader.GetFieldValue<DateTimeOffset>(4),
            reader.IsDBNull(5)?null:reader.GetFieldValue<DateTimeOffset>(5)));
        return notices;
    }

    public async Task MarkLossNoticeReadAsync(long userId,int noticeId,DateTimeOffset version,DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        await using var c=await OpenAsync(cancellationToken);
        await using var q=new NpgsqlCommand("UPDATE player_present_loss_notices SET read_at=@now WHERE user_id=@u AND notice_id=@id AND updated_at=@version AND expires_at>@now",c);
        q.Parameters.AddWithValue("u",userId);q.Parameters.AddWithValue("id",noticeId);q.Parameters.AddWithValue("version",version);q.Parameters.AddWithValue("now",nowUtc);
        await q.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task ExpireAsync(DateTimeOffset nowUtc,CancellationToken cancellationToken)
    {
        // One bounded batch per tick, including offline players. Never lock all users.
        await using var c=await OpenAsync(cancellationToken);
        // Snapshot collection belongs to the worker, outside player/list transactions.
        await DeleteExpiredListSnapshotsAsync(c, nowUtc, cancellationToken);
        var users=new List<long>();
        await using(var q=new NpgsqlCommand("SELECT user_id FROM player_present_inbox WHERE state='pending' AND expires_at<=@now ORDER BY expires_at,slot_id LIMIT 500",c))
        {
            q.Parameters.AddWithValue("now",nowUtc);
            await using var reader=await q.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken)) users.Add(reader.GetInt64(0));
        }
        foreach(var user in users.Distinct().Take(50))
        {
            await using var t=await c.BeginTransactionAsync(cancellationToken);
            await using(var attempt=new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(@key)",c,t))
            {
                attempt.Parameters.AddWithValue("key",unchecked(0x4C46415300000000L ^ user));
                if(!(bool)(await attempt.ExecuteScalarAsync(cancellationToken))!) continue;
            }
            await SetClockAsync(c,t,nowUtc,cancellationToken);
            await using var q=new NpgsqlCommand("UPDATE player_present_inbox SET state='expired',loss_reason='expired' WHERE slot_id IN (SELECT slot_id FROM player_present_inbox WHERE user_id=@u AND state='pending' AND expires_at<=@now ORDER BY expires_at,slot_id LIMIT 500)",c,t);
            q.Parameters.AddWithValue("u",user);q.Parameters.AddWithValue("now",nowUtc);
            await q.ExecuteNonQueryAsync(cancellationToken);await t.CommitAsync(cancellationToken);
        }
        await using var cleanup=new NpgsqlCommand("DELETE FROM player_present_loss_notices WHERE notice_id IN (SELECT notice_id FROM player_present_loss_notices WHERE expires_at<=@now ORDER BY expires_at LIMIT 500)",c);
        cleanup.Parameters.AddWithValue("now",nowUtc);await cleanup.ExecuteNonQueryAsync(cancellationToken);
    }
}
