using LostFlag.Server.Storage;
using Npgsql;

namespace LostFlag.Server.Application;

internal sealed class RescueRequestExpiry(IConfiguration configuration, TimeProvider clock,
    ILogger<RescueRequestExpiry> logger) : BackgroundService
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);
    internal static readonly TimeSpan SettlementGrace = ActiveBattleTicketStore.TicketLifetime;

    // Keep completed victories and NPC leases. An in-flight battle has a
    // bounded settlement window but cannot start a new attempt after expiry.
    internal static readonly string Expired = ExpiredPredicate();

    internal static string ExpiredPredicate(string columnPrefix = "") =>
        $"({columnPrefix}requester_user_id IS NOT NULL AND " +
        $"((({columnPrefix}status IN (0,1) OR {columnPrefix}status=4 AND NOT {columnPrefix}reward_committed) " +
        $"AND {columnPrefix}created_at<=@rescue_cutoff) OR " +
        $"({columnPrefix}status=2 AND {columnPrefix}created_at<=@rescue_battle_cutoff)))";

    internal static (string Name, object Value)[] Parameters(DateTimeOffset now) =>
        [("rescue_cutoff", now.ToUniversalTime() - Lifetime),
         ("rescue_battle_cutoff", now.ToUniversalTime() - Lifetime - SettlementGrace)];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1), clock);
        try
        {
            do
            {
                try
                {
                    await using var connection = new NpgsqlConnection(configuration.GetConnectionString("LostFlag"));
                    await connection.OpenAsync(stoppingToken);
                    await ExpireBatchAsync(connection, clock.GetUtcNow(), stoppingToken);
                }
                catch (Exception error) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(error, "Rescue expiry batch failed; will retry on the next tick");
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    internal static async Task ExpireBatchAsync(NpgsqlConnection connection, DateTimeOffset now, CancellationToken ct)
    {
        await using var command = new NpgsqlCommand($"""
            WITH expired AS (
                SELECT auth_id FROM player_rescue_requests WHERE {Expired}
                ORDER BY created_at, auth_id LIMIT 500 FOR UPDATE SKIP LOCKED
            ), canceled AS (
                UPDATE player_rescue_requests r SET status=5,updated_at=GREATEST(r.updated_at,@now)
                FROM expired e WHERE r.auth_id=e.auth_id
                RETURNING r.auth_id,r.battle_id,r.target_battle_category
            )
            UPDATE player_ruin_battles b
            SET result_type=0,completed_at=GREATEST(b.started_at,@ruin_now),finish_response=jsonb_build_object()
            FROM canceled r WHERE r.target_battle_category=3 AND b.ticket_id=r.battle_id
                AND b.snapshot->>'rescue_auth_id'=r.auth_id::text AND b.completed_at IS NULL;
            """, connection);
        foreach (var (name, value) in Parameters(now)) command.Parameters.AddWithValue(name, value);
        command.Parameters.AddWithValue("now", now.ToUniversalTime());
        command.Parameters.AddWithValue("ruin_now", RuinExplorationClock.FromProtocol(now));
        await command.ExecuteNonQueryAsync(ct);
    }
}
