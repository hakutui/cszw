using Npgsql;

namespace LostFlag.Server.Protocol;

public sealed class EncryptedApiReplayGuard(IConfiguration configuration, TimeProvider time)
{
    private readonly Dictionary<string, DateTimeOffset> seen = new(StringComparer.Ordinal);
    private readonly object gate = new();

    public async Task<bool> ClaimAsync(string id, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var expiry = now.AddMinutes(2);
        if (string.Equals(configuration["Storage:Provider"], "Postgres", StringComparison.OrdinalIgnoreCase))
        {
            await using var connection = new NpgsqlConnection(configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync(ct);
            await using var command = new NpgsqlCommand("""
                WITH expired AS (
                    SELECT request_id FROM encrypted_api_requests WHERE expires_at < @now
                    ORDER BY expires_at, request_id LIMIT 100 FOR UPDATE SKIP LOCKED
                )
                DELETE FROM encrypted_api_requests r USING expired e WHERE r.request_id = e.request_id;
                INSERT INTO encrypted_api_requests(request_id, expires_at) VALUES (@id, @expiry)
                    ON CONFLICT DO NOTHING RETURNING request_id;
                """, connection);
            command.Parameters.AddWithValue("now", now);
            command.Parameters.AddWithValue("id", id);
            command.Parameters.AddWithValue("expiry", expiry);
            return await command.ExecuteScalarAsync(ct) is string;
        }
        lock (gate)
        {
            foreach (var expired in seen.Where(pair => pair.Value < now).Select(pair => pair.Key).ToArray())
                seen.Remove(expired);
            if (seen.Count >= 10000 || seen.ContainsKey(id)) return false;
            seen.Add(id, expiry);
            return true;
        }
    }
}
