using System.Data;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

// Refresh only the affected native badge types, including explicit zeros after
// claims/approval. Keep unrelated mission, present and expedition notifications.
internal sealed class HomeActivityNotificationService(IConfiguration configuration, TimeProvider clock)
{
    private readonly string connectionString = configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    internal static bool ShouldRefresh(string? path)
    {
        if (path is null) return false;
        var route = path.StartsWith("/api0000/", StringComparison.Ordinal) ? path[9..]
            : path.StartsWith("/api/", StringComparison.Ordinal) ? path[5..] : string.Empty;
        return route is "user/preload" or "user/home" ||
            route.StartsWith("friend/", StringComparison.Ordinal) ||
            route.StartsWith("mercenary/", StringComparison.Ordinal) ||
            route.StartsWith("ruin/", StringComparison.Ordinal) ||
            route.StartsWith("rescue/", StringComparison.Ordinal);
    }

    internal async Task AppendAsync(long userId, DateTimeOffset protocolTime,
        JsonObject body, CancellationToken ct)
    {
        // Published ruins use real JST on their own endpoints even while home
        // displays an older event clock. Use that same instant for their badges.
        var ruinTime = configuration.GetValue<bool>("GameplayPublication:EnforceWindow") &&
            configuration.GetValue<bool>("GameplayPublication:EnableRuin")
            ? clock.GetUtcNow() : RuinExplorationClock.FromProtocol(protocolTime);
        var updates = await ReadAsync(userId, ruinTime, ct);
        if (body["notifications"] is not JsonArray notifications)
            body["notifications"] = notifications = new JsonArray();
        var types = updates.Select(row => row!["type"]!.ToString()).ToHashSet(StringComparer.Ordinal);
        for (var i = notifications.Count - 1; i >= 0; i--)
            if (types.Contains(notifications[i]?["type"]?.ToString() ?? string.Empty)) notifications.RemoveAt(i);
        foreach (var update in updates) notifications.Add(update!.DeepClone());
    }

    internal async Task<JsonArray> ReadAsync(long userId, DateTimeOffset ruinTime, CancellationToken ct)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await using var command = new NpgsqlCommand("""
            SELECT
              (SELECT COUNT(*) FROM friend_relationships
               WHERE (low_user_id=@user OR high_user_id=@user) AND requester_user_id<>@user
                 AND NOT is_friend AND NOT low_user_blocked AND NOT high_user_blocked),
              (SELECT COUNT(*) FROM (
                 SELECT ticket_id FROM mercenary_battle_uses WHERE owner_user_id=@user AND settled_at IS NOT NULL AND claimed_at IS NULL
                 UNION ALL
                 SELECT run_id FROM mercenary_expedition_uses WHERE owner_user_id=@user AND settled_at IS NOT NULL AND claimed_at IS NULL
                 UNION ALL
                 SELECT use_id FROM mercenary_gameplay_uses WHERE owner_user_id=@user AND settled_at IS NOT NULL AND claimed_at IS NULL
               ) pending),
              (SELECT COUNT(*) FROM player_rescue_requests
               WHERE accepted_user_id=@user AND status IN (3,4) AND NOT reward_committed);
            SELECT ruin_id,reward_at,end_at,(reward_json->>'MaxStack')::integer
            FROM player_ruin_explorations WHERE user_id=@user AND stopped_at IS NULL ORDER BY ruin_id;
            """, connection, transaction);
        command.Parameters.AddWithValue("user", userId);
        await using var reader = await command.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        var incomingFriends = checked((int)reader.GetInt64(0));
        var mercenaryRewards = checked((int)reader.GetInt64(1));
        var rescueResults = checked((int)reader.GetInt64(2));
        await reader.NextResultAsync(ct);
        var ruinStacks = new Dictionary<int, int>();
        while (await reader.ReadAsync(ct))
        {
            var end = reader.GetFieldValue<DateTimeOffset>(2);
            ruinStacks.Add(reader.GetInt32(0), RuinExplorationClock.Stacks(
                reader.GetFieldValue<DateTimeOffset>(1), ruinTime < end ? ruinTime : end, reader.GetInt32(3)));
        }
        await reader.CloseAsync();
        await transaction.CommitAsync(ct);
        return NotificationProtocolProjection.BuildActivities(incomingFriends, mercenaryRewards, rescueResults, ruinStacks);
    }
}
