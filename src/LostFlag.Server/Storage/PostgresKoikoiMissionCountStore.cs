using LostFlag.Server.Configuration;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed class PostgresKoikoiMissionCountStore(IConfiguration configuration)
    : IKoikoiMissionCountStore
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task<IReadOnlyDictionary<int, long>> GetWinCountsAsync(
        long userId,
        CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT wins.minigame_koikoi_unit_id, SUM(wins.win_count)::BIGINT " +
            "FROM (" +
            "SELECT minigame_koikoi_unit_id, win_count " +
            "FROM player_koikoi_mission_stats WHERE user_id=@user_id " +
            "UNION ALL " +
            "SELECT minigame_koikoi_unit_id, win_count " +
            "FROM player_koikoi_fixed_win_skip_counts WHERE user_id=@user_id" +
            ") AS wins " +
            "GROUP BY wins.minigame_koikoi_unit_id;",
            connection);
        command.Parameters.AddWithValue("user_id", userId);

        var counts = new Dictionary<int, long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            counts.Add(reader.GetInt32(0), reader.GetInt64(1));
        return counts;
    }

    public async Task<IReadOnlyDictionary<int, IReadOnlySet<int>>> GetYakuAsync(
        long userId,
        CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT minigame_koikoi_unit_id, ARRAY_AGG(yaku_id ORDER BY yaku_id) " +
            "FROM player_koikoi_mission_yaku_stats WHERE user_id=@user_id " +
            "GROUP BY minigame_koikoi_unit_id;",
            connection);
        command.Parameters.AddWithValue("user_id", userId);

        var yakuByUnit = new Dictionary<int, IReadOnlySet<int>>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var yakuIds = reader.GetFieldValue<int[]>(1);
            yakuByUnit.Add(reader.GetInt32(0), new HashSet<int>(yakuIds));
        }
        return yakuByUnit;
    }

    public async Task<IReadOnlyDictionary<int, long>> GetBestWinningPointsAsync(
        long userId,
        CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var command = new NpgsqlCommand(
            "SELECT minigame_koikoi_unit_id,best_winning_point::bigint " +
            "FROM player_koikoi_mission_stats WHERE user_id=@user_id;",
            connection);
        command.Parameters.AddWithValue("user_id", userId);

        var points = new Dictionary<int, long>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            points.Add(reader.GetInt32(0), reader.GetInt64(1));
        return points;
    }
}
