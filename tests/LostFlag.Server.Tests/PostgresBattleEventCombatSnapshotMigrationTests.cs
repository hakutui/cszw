using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresBattleEventCombatSnapshotMigrationTests
{
    private const int EventStageId = 5001101;
    private const int EventGroupId = 1;

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    [Fact]
    public async Task MigrationAllowsHistoricNullAndProtectsValidEventCombatSnapshots()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_event_battle_snapshot_{Guid.NewGuid():N}";
        const long historicUserId = 900000089;
        const long currentUserId = 900000090;
        const long unaffectedUserId = 900000091;
        const long invalidActiveUserId = 900000092;
        var historicTicketId = Guid.NewGuid();
        var survivingNormalTicketId = Guid.NewGuid();
        var historicCompletedTicketId = Guid.NewGuid();
        var historicExpiredTicketId = Guid.NewGuid();
        var invalidActiveTicketId = Guid.NewGuid();
        var invalidCompletedTicketId = Guid.NewGuid();
        var currentTicketId = Guid.NewGuid();

        try
        {
            await ExecuteAsync(schemaConnectionString, $"CREATE SCHEMA \"{schemaName}\";");
            var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName
            }.ConnectionString;
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = connectionString
                })
                .Build();

            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                configuration,
                89,
                CancellationToken.None);
            await InsertPlayersAsync(
                connectionString,
                historicUserId,
                currentUserId,
                unaffectedUserId,
                invalidActiveUserId);
            await InsertStaminaAsync(connectionString, historicUserId, reservedStamina: 11);
            await InsertStaminaAsync(connectionString, unaffectedUserId, reservedStamina: 7);
            await InsertStaminaAsync(connectionString, invalidActiveUserId, reservedStamina: 13);
            await InsertTicketAsync(
                connectionString,
                historicTicketId,
                historicUserId,
                EventStageId,
                EventGroupId,
                eventCombatSnapshotJson: null,
                state: "active",
                expiredAt: null,
                staminaCost: 11);
            await InsertTicketAsync(
                connectionString,
                survivingNormalTicketId,
                unaffectedUserId,
                stageId: 110110101,
                eventGroupId: null,
                eventCombatSnapshotJson: null,
                state: "active",
                expiredAt: null,
                staminaCost: 7);
            await InsertTicketAsync(
                connectionString,
                historicCompletedTicketId,
                currentUserId,
                EventStageId,
                EventGroupId,
                eventCombatSnapshotJson: null,
                state: "completed",
                expiredAt: null);
            await InsertTicketAsync(
                connectionString,
                historicExpiredTicketId,
                currentUserId,
                EventStageId,
                EventGroupId,
                eventCombatSnapshotJson: null,
                state: "expired",
                expiredAt: new DateTimeOffset(2026, 9, 3, 23, 59, 0, TimeSpan.Zero));

            var wrongRevisionJson = JsonSerializer.Serialize(
                CompleteSnapshot(EventStageId) with { RevisionId = "historic-wrong-revision" },
                SnapshotJsonOptions);
            await InsertTicketAsync(
                connectionString,
                invalidActiveTicketId,
                invalidActiveUserId,
                EventStageId,
                EventGroupId,
                wrongRevisionJson,
                state: "active",
                expiredAt: null,
                staminaCost: 13);

            var duplicatePositionSlots = CompleteSnapshot(EventStageId).EnemySlots.ToArray();
            duplicatePositionSlots[1] = duplicatePositionSlots[1] with
            {
                Position = duplicatePositionSlots[0].Position
            };
            await InsertTicketAsync(
                connectionString,
                invalidCompletedTicketId,
                currentUserId,
                EventStageId,
                EventGroupId,
                JsonSerializer.Serialize(
                    CompleteSnapshot(EventStageId) with { EnemySlots = duplicatePositionSlots },
                    SnapshotJsonOptions),
                state: "completed",
                expiredAt: null);

            await new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance)
                .MigrateAsync(CancellationToken.None);

            Assert.Equal(
                5L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*) FROM battle_tickets
                    WHERE stage_id = {{EventStageId}}
                      AND event_combat_snapshot_json IS NULL;
                    """));
            Assert.Equal(
                "expired",
                await ScalarTextAsync(
                    connectionString,
                    $$"""
                    SELECT state FROM battle_tickets
                    WHERE ticket_id = '{{historicTicketId:D}}';
                    """));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*) FROM battle_tickets
                    WHERE ticket_id = '{{historicTicketId:D}}'
                      AND expired_at IS NOT NULL;
                    """));
            Assert.Equal(
                0L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT reserved_stamina FROM player_battle_stamina
                    WHERE user_id = {{historicUserId}};
                    """));
            Assert.Equal(
                7L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT reserved_stamina FROM player_battle_stamina
                    WHERE user_id = {{unaffectedUserId}};
                    """));
            Assert.Equal(
                "active",
                await ScalarTextAsync(
                    connectionString,
                    $$"""
                    SELECT state FROM battle_tickets
                    WHERE ticket_id = '{{survivingNormalTicketId:D}}';
                    """));
            Assert.Equal(
                "completed",
                await ScalarTextAsync(
                    connectionString,
                    $$"""
                    SELECT state FROM battle_tickets
                    WHERE ticket_id = '{{historicCompletedTicketId:D}}';
                    """));
            Assert.Equal(
                "expired",
                await ScalarTextAsync(
                    connectionString,
                    $$"""
                    SELECT state FROM battle_tickets
                    WHERE ticket_id = '{{historicExpiredTicketId:D}}';
                    """));
            Assert.Equal(
                2L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*) FROM battle_tickets
                    WHERE ticket_id IN (
                        '{{historicCompletedTicketId:D}}',
                        '{{historicExpiredTicketId:D}}')
                      AND event_combat_snapshot_json IS NULL;
                    """));
            Assert.Equal(
                "expired",
                await ScalarTextAsync(
                    connectionString,
                    $$"""
                    SELECT state FROM battle_tickets
                    WHERE ticket_id = '{{invalidActiveTicketId:D}}';
                    """));
            Assert.Equal(
                0L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT reserved_stamina FROM player_battle_stamina
                    WHERE user_id = {{invalidActiveUserId}};
                    """));
            Assert.Equal(
                2L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*) FROM battle_tickets
                    WHERE ticket_id IN (
                        '{{invalidActiveTicketId:D}}',
                        '{{invalidCompletedTicketId:D}}')
                      AND event_combat_snapshot_json IS NULL;
                    """));

            var snapshotJson = JsonSerializer.Serialize(
                CompleteSnapshot(EventStageId),
                SnapshotJsonOptions);
            await InsertTicketAsync(
                connectionString,
                currentTicketId,
                currentUserId,
                EventStageId,
                EventGroupId,
                snapshotJson,
                state: "active",
                expiredAt: null);
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*)
                    FROM battle_tickets
                    WHERE ticket_id = '{{currentTicketId:D}}'
                      AND event_combat_snapshot_json ->> 'schema_version' =
                          '{{EventBattleCombatSnapshotPolicy.SchemaVersion}}';
                    """));

            var wrongRevision = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    EventStageId,
                    EventGroupId,
                    JsonSerializer.Serialize(
                        CompleteSnapshot(EventStageId) with { RevisionId = "wrong-revision" },
                        SnapshotJsonOptions),
                    state: "expired",
                    expiredAt: new DateTimeOffset(2026, 9, 4, 0, 1, 0, TimeSpan.Zero)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, wrongRevision.SqlState);

            var currentDuplicatePositionSlots = CompleteSnapshot(EventStageId).EnemySlots.ToArray();
            currentDuplicatePositionSlots[1] = currentDuplicatePositionSlots[1] with
            {
                Position = currentDuplicatePositionSlots[0].Position
            };
            var invalidSnapshot = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    EventStageId,
                    EventGroupId,
                    JsonSerializer.Serialize(
                        CompleteSnapshot(EventStageId) with
                        {
                            EnemySlots = currentDuplicatePositionSlots
                        },
                        SnapshotJsonOptions),
                    state: "expired",
                    expiredAt: new DateTimeOffset(2026, 9, 4, 0, 2, 0, TimeSpan.Zero)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, invalidSnapshot.SqlState);

            var stageMismatch = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    EventStageId,
                    EventGroupId,
                    JsonSerializer.Serialize(CompleteSnapshot(EventStageId + 1), SnapshotJsonOptions),
                    state: "expired",
                    expiredAt: new DateTimeOffset(2026, 9, 4, 0, 3, 0, TimeSpan.Zero)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, stageMismatch.SqlState);

            var missingSchema = JsonNode.Parse(snapshotJson)!.AsObject();
            missingSchema.Remove("schema_version");
            var missingSchemaViolation = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    EventStageId,
                    EventGroupId,
                    missingSchema.ToJsonString(),
                    state: "expired",
                    expiredAt: new DateTimeOffset(2026, 9, 4, 0, 4, 0, TimeSpan.Zero)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, missingSchemaViolation.SqlState);

            var missingPosition = JsonNode.Parse(snapshotJson)!.AsObject();
            missingPosition["enemy_slots"]!.AsArray()[0]!.AsObject().Remove("position");
            var missingPositionViolation = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    EventStageId,
                    EventGroupId,
                    missingPosition.ToJsonString(),
                    state: "expired",
                    expiredAt: new DateTimeOffset(2026, 9, 4, 0, 5, 0, TimeSpan.Zero)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, missingPositionViolation.SqlState);

            var activeWithoutSnapshot = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    EventStageId,
                    EventGroupId,
                    eventCombatSnapshotJson: null,
                    state: "active",
                    expiredAt: null));
            Assert.Equal(PostgresErrorCodes.CheckViolation, activeWithoutSnapshot.SqlState);

            var nonEventWithSnapshot = await Assert.ThrowsAsync<PostgresException>(() =>
                InsertTicketAsync(
                    connectionString,
                    Guid.NewGuid(),
                    currentUserId,
                    stageId: 110110101,
                    eventGroupId: null,
                    eventCombatSnapshotJson: snapshotJson,
                    state: "expired",
                    expiredAt: new DateTimeOffset(2026, 9, 4, 0, 6, 0, TimeSpan.Zero)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, nonEventWithSnapshot.SqlState);

            await ExecuteAsync(
                connectionString,
                $$"""
                UPDATE battle_tickets
                SET state = 'expired', expired_at = '2026-09-04T00:00:00Z'
                WHERE ticket_id = '{{currentTicketId:D}}';
                """);
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $$"""
                    SELECT COUNT(*)
                    FROM battle_tickets
                    WHERE ticket_id = '{{currentTicketId:D}}'
                      AND state = 'expired';
                    """));

            var immutable = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                UPDATE battle_tickets
                SET event_combat_snapshot_json = jsonb_set(
                    event_combat_snapshot_json,
                    '{revision_id}',
                    '"tampered"')
                WHERE ticket_id = '{{currentTicketId:D}}';
                """));
            Assert.Contains("snapshot columns are immutable", immutable.MessageText);

            Assert.Equal(
                "battle_ticket_event_combat_snapshot_guard",
                await ScalarTextAsync(
                    connectionString,
                    "SELECT name FROM schema_migrations WHERE version = 90;"));
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            try
            {
                await ExecuteAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }

    private static EventBattleCombatSnapshot CompleteSnapshot(int stageId) =>
        new(
            EventBattleCombatSnapshotPolicy.SchemaVersion,
            EventBattleCombatSnapshotPolicy.CatalogRevision,
            stageId,
            500110101,
            Enumerable.Range(1, 9)
                .Select(position => new EventBattleEnemySlotSnapshot(
                    position,
                    position == 2 ? 101 : 0))
                .ToArray());

    private static async Task InsertPlayersAsync(
        string connectionString,
        long historicUserId,
        long currentUserId,
        long unaffectedUserId,
        long invalidActiveUserId) =>
        await ExecuteAsync(
            connectionString,
            $$"""
            INSERT INTO players
                (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
            VALUES
                ({{historicUserId}}, 'historic-event-snapshot-device',
                 'historic-event-snapshot-alias', 'Historic event snapshot', 'key', 'token'),
                ({{currentUserId}}, 'current-event-snapshot-device',
                 'current-event-snapshot-alias', 'Current event snapshot', 'key', 'token'),
                ({{unaffectedUserId}}, 'unaffected-event-snapshot-device',
                 'unaffected-event-snapshot-alias', 'Unaffected event snapshot', 'key', 'token'),
                ({{invalidActiveUserId}}, 'invalid-active-event-snapshot-device',
                 'invalid-active-event-snapshot-alias', 'Invalid active event snapshot',
                 'key', 'token');
            """);

    private static async Task InsertStaminaAsync(
        string connectionString,
        long userId,
        int reservedStamina) =>
        await ExecuteAsync(
            connectionString,
            $$"""
            INSERT INTO player_battle_stamina
                (user_id, max_stamina, current_stamina, reserved_stamina)
            VALUES ({{userId}}, 100, 89, {{reservedStamina}});
            """);

    private static async Task InsertTicketAsync(
        string connectionString,
        Guid ticketId,
        long userId,
        int stageId,
        int? eventGroupId,
        string? eventCombatSnapshotJson,
        string state,
        DateTimeOffset? expiredAt,
        int staminaCost = 0)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO battle_tickets
                (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                 request_fingerprint, started_at, stamina_cost,
                 event_group_id, event_point_delta, event_combat_snapshot_json,
                 state, completed_request_fingerprint,
                 completed_response_json, completed_at, expired_at)
            VALUES
                (@ticket_id, @user_id, @session_fingerprint, @stage_id, '[]'::jsonb,
                 @request_fingerprint, @started_at, @stamina_cost,
                 @event_group_id, @event_point_delta,
                 @event_combat_snapshot_json::jsonb, @state,
                 @completed_request_fingerprint, @completed_response_json,
                 @completed_at, @expired_at);
            """,
            connection);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("session_fingerprint", $"event-{ticketId:N}");
        command.Parameters.AddWithValue("stage_id", stageId);
        command.Parameters.AddWithValue("request_fingerprint", $"event-request-{ticketId:N}");
        command.Parameters.AddWithValue(
            "started_at",
            new DateTimeOffset(2026, 9, 4, 0, 0, 0, TimeSpan.Zero));
        command.Parameters.AddWithValue("stamina_cost", staminaCost);
        command.Parameters.Add("event_group_id", NpgsqlDbType.Integer).Value =
            eventGroupId is null ? DBNull.Value : eventGroupId.Value;
        command.Parameters.AddWithValue(
            "event_point_delta",
            eventGroupId is null ? 0 : 15);
        command.Parameters.Add("event_combat_snapshot_json", NpgsqlDbType.Text).Value =
            (object?)eventCombatSnapshotJson ?? DBNull.Value;
        command.Parameters.AddWithValue("state", state);
        var isCompleted = string.Equals(state, "completed", StringComparison.Ordinal);
        command.Parameters.Add("completed_request_fingerprint", NpgsqlDbType.Text).Value =
            isCompleted ? $"completed-{ticketId:N}" : DBNull.Value;
        command.Parameters.Add("completed_response_json", NpgsqlDbType.Text).Value =
            isCompleted ? "{}" : DBNull.Value;
        command.Parameters.Add("completed_at", NpgsqlDbType.TimestampTz).Value =
            isCompleted
                ? new DateTimeOffset(2026, 9, 4, 0, 0, 30, TimeSpan.Zero)
                : DBNull.Value;
        command.Parameters.Add("expired_at", NpgsqlDbType.TimestampTz).Value =
            (object?)expiredAt ?? DBNull.Value;
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarInt64Async(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<string> ScalarTextAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToString(await command.ExecuteScalarAsync())
            ?? throw new InvalidOperationException("Expected a PostgreSQL text scalar.");
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
