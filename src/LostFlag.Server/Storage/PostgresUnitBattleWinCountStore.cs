using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresUnitBattleWinCountStore(IConfiguration configuration)
    : IUnitBattleWinCountStore
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<IReadOnlyDictionary<int, long>> GetAsync(
        long userId,
        CancellationToken ct)
    {
        var counts = new Dictionary<int, long>();
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT unit_id, win_count FROM player_unit_battle_win_counts " +
            "WHERE user_id = @user_id ORDER BY unit_id;",
            connection);
        command.Parameters.AddWithValue("user_id", userId);

        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            counts.Add(reader.GetInt32(0), reader.GetInt64(1));
        }

        return counts;
    }
}
