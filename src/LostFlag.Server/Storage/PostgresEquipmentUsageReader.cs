using System.Globalization;
using System.Text;
using LostFlag.Server.Application;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresEquipmentUsageReader(IConfiguration configuration, TimeProvider clock)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag") ??
        throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<string> ReadAsync(FriendSession session, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        // The UNION/LATERAL estimates trigger hundreds of JIT functions even
        // for a small account. Scope this read's setting to its transaction so
        // pooled connections and other gameplay queries retain their settings.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var settings = new NpgsqlCommand("SET LOCAL jit = off;", connection, transaction))
            await settings.ExecuteNonQueryAsync(cancellationToken);
        await using var query = new NpgsqlCommand($"""
            SELECT usage.auth_id, bit_or(usage.usage), usage.expires_at
            FROM ({PostgresEquipmentUsageGuard.Rows()}) usage
            JOIN player_equipments equipment ON equipment.user_id = @user_id AND equipment.auth_id = usage.auth_id
            WHERE equipment.sold_at IS NULL AND equipment.consumed_at IS NULL
              AND EXISTS (SELECT 1 FROM players WHERE user_id=@user_id AND access_token=@token
                AND session_id=@session AND device_uuid=@uuid AND is_created)
            GROUP BY usage.auth_id, usage.expires_at
            ORDER BY usage.auth_id, usage.expires_at NULLS FIRST
            """, connection, transaction);
        query.Parameters.AddWithValue("user_id", session.UserId);
        query.Parameters.AddWithValue("token", session.AccessToken);
        query.Parameters.AddWithValue("session", session.SessionId);
        query.Parameters.AddWithValue("uuid", session.DeviceUuid);
        PostgresEquipmentUsageGuard.BindTime(query, now);
        // ASCII extension understood only by the cumulative 1.8.5 patch. Native
        // equipment status continues to mean unlocked/locked/deleted.
        var result = new StringBuilder(FormattableString.Invariant($"v1|{session.UserId}|{now.ToUnixTimeMilliseconds()}|"));
        await using (var reader = await query.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                var expiry = reader.IsDBNull(2) ? 0 : new DateTimeOffset(reader.GetDateTime(2)).ToUnixTimeMilliseconds();
                result.Append(CultureInfo.InvariantCulture, $"{reader.GetInt64(0)},{reader.GetInt32(1)},{expiry};");
            }
        }
        await transaction.CommitAsync(cancellationToken);
        return result.ToString();
    }
}
