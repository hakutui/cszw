using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

internal static class ArchitecturePostgresWait
{
    internal static async Task ForBlockedAsync(string connectionString, int blocker, int minimum = 1)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        var until = DateTime.UtcNow.AddSeconds(5);
        do
        {
            await using var query = new NpgsqlCommand("""
                WITH RECURSIVE blocked(pid) AS (
                    SELECT pid FROM pg_stat_activity WHERE @pid=ANY(pg_blocking_pids(pid))
                    UNION
                    SELECT a.pid FROM pg_stat_activity a JOIN blocked b ON b.pid=ANY(pg_blocking_pids(a.pid))
                ) SELECT count(*) FROM blocked;
                """, connection);
            query.Parameters.AddWithValue("pid", blocker);
            if (Convert.ToInt64(await query.ExecuteScalarAsync()) >= minimum) return;
            await Task.Delay(20);
        } while (DateTime.UtcNow < until);
        Assert.Fail("Expected PostgreSQL lock wait was not observed.");
    }
}
