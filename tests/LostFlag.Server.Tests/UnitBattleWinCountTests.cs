using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitBattleWinCountTests
{
    [Fact]
    public async Task CompletedBattleCountsOwnedFormationOnceAndRollsBackWithSettlement()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var cancellationToken = CancellationToken.None;
        var pending = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"battle-win-count-{Guid.NewGuid():N}",
            cancellationToken);
        await scope.PlayerStore.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            cancellationToken);
        var player = await scope.PlayerStore.LoginAsync(pending.UserId, cancellationToken);
        var deck = new[]
        {
            new BattleDeckPositionSnapshot(1, 101),
            new BattleDeckPositionSnapshot(3, 201)
        };

        var start = await scope.BattleStore.StartAsync(
            player.UserId,
            player.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            deck,
            "unit-win-count-start",
            DateTimeOffset.UtcNow,
            cancellationToken);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = await scope.BattleStore.GetTicketAsync(
            player.UserId,
            player.SessionId,
            DateTimeOffset.UtcNow,
            cancellationToken);
        Assert.NotNull(ticket);
        Assert.Empty(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        // Observe the trigger's write in the same transaction, then prove rollback removes it.
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await using (var command = new NpgsqlCommand(
                "UPDATE battle_tickets " +
                "SET state = 'completed', completed_request_fingerprint = 'rollback-only', " +
                "completed_response_json = '{}', completed_at = NOW() " +
                "WHERE ticket_id = @ticket_id AND state = 'active';",
                connection,
                transaction))
            {
                command.Parameters.AddWithValue("ticket_id", ticket!.TicketId);
                Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
            }

            await using (var command = new NpgsqlCommand(
                "SELECT unit_id, win_count FROM player_unit_battle_win_counts " +
                "WHERE user_id = @user_id ORDER BY unit_id;",
                connection,
                transaction))
            {
                command.Parameters.AddWithValue("user_id", player.UserId);
                await using var reader = await command.ExecuteReaderAsync(cancellationToken);
                Assert.True(await reader.ReadAsync(cancellationToken));
                Assert.Equal(101, reader.GetInt32(0));
                Assert.Equal(1L, reader.GetInt64(1));
                Assert.True(await reader.ReadAsync(cancellationToken));
                Assert.Equal(201, reader.GetInt32(0));
                Assert.Equal(1L, reader.GetInt64(1));
                Assert.False(await reader.ReadAsync(cancellationToken));
            }

            await transaction.RollbackAsync(cancellationToken);
        }

        Assert.Empty(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        const string fingerprint = "unit-win-count-finish";
        const string responseJson = "{\"stored\":\"unit-win-count\"}";
        var completed = await scope.BattleStore.FinishAsync(
            player.UserId,
            player.SessionId,
            ticket!.TicketId,
            fingerprint,
            FirstNormalStageSettlementPolicy.EvaluateMissionMask(2),
            DateTimeOffset.UtcNow,
            _ => responseJson,
            cancellationToken);
        Assert.Equal(PersistentBattleFinishStatus.Completed, completed.Status);
        AssertCounts(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        var replay = await scope.BattleStore.FinishAsync(
            player.UserId,
            player.SessionId,
            ticket.TicketId,
            fingerprint,
            FirstNormalStageSettlementPolicy.EvaluateMissionMask(2),
            DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("A replay must return the stored response."),
            cancellationToken);
        Assert.Equal(PersistentBattleFinishStatus.Replayed, replay.Status);
        Assert.Equal(responseJson, replay.StoredResponseJson);
        AssertCounts(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        var differentRequest = await scope.BattleStore.FinishAsync(
            player.UserId,
            player.SessionId,
            ticket.TicketId,
            "different-unit-win-count-finish",
            FirstNormalStageSettlementPolicy.EvaluateMissionMask(2),
            DateTimeOffset.UtcNow,
            _ => throw new InvalidOperationException("A completed ticket must not settle again."),
            cancellationToken);
        Assert.Equal(PersistentBattleFinishStatus.AlreadyCompleted, differentRequest.Status);
        AssertCounts(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));
    }

    [Fact]
    public async Task SweepInsertsCountEachRoundAndHistoricalBackfillDoesNotRepeat()
    {
        await using var scope = await PostgresScope.CreateAsync(maximumMigrationVersion: 121);
        var cancellationToken = CancellationToken.None;
        var pending = await scope.PlayerStore.GetOrCreatePendingAsync(
            $"battle-win-count-backfill-{Guid.NewGuid():N}",
            cancellationToken);
        await scope.PlayerStore.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            cancellationToken);
        var player = await scope.PlayerStore.LoginAsync(pending.UserId, cancellationToken);
        var deck = new[]
        {
            new BattleDeckPositionSnapshot(1, 101),
            new BattleDeckPositionSnapshot(3, 201)
        };

        var start = await scope.BattleStore.StartAsync(
            player.UserId,
            player.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            deck,
            "unit-win-count-backfill-start",
            DateTimeOffset.UtcNow,
            cancellationToken);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = await scope.BattleStore.GetTicketAsync(
            player.UserId,
            player.SessionId,
            DateTimeOffset.UtcNow,
            cancellationToken);
        Assert.NotNull(ticket);

        await MarkTicketCompletedAsync(
            scope.ConnectionString,
            ticket!.TicketId,
            "unit-win-count-historical-completion",
            cancellationToken);
        await PostgresTestEnvironment.MigrateAsync(scope.Configuration, cancellationToken);
        AssertCounts(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        await PostgresTestEnvironment.MigrateAsync(scope.Configuration, cancellationToken);
        AssertCounts(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        var deckJson = await ReadDeckJsonAsync(
            scope.ConnectionString,
            ticket.TicketId,
            cancellationToken);
        using (var document = JsonDocument.Parse(deckJson))
        {
            var positions = document.RootElement.EnumerateArray().ToArray();
            Assert.Equal(new[] { 101, 201 }, positions
                .Select(position => position.GetProperty("UnitId").GetInt32()));
            Assert.All(positions, position =>
                Assert.False(position.TryGetProperty("Mercenary", out _)));
        }

        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            await InsertCompletedTicketCloneAsync(
                connection,
                transaction,
                ticket.TicketId,
                Guid.NewGuid(),
                "unit-win-count-rollback-request",
                "unit-win-count-rollback-completion",
                DateTimeOffset.UtcNow,
                cancellationToken);
            await AssertDatabaseCountsAsync(
                connection,
                transaction,
                player.UserId,
                expectedPerUnit: 2,
                cancellationToken);
            await transaction.RollbackAsync(cancellationToken);
        }

        AssertCounts(await scope.WinCountStore.GetAsync(player.UserId, cancellationToken));

        const int sweepRounds = 3;
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
            for (var round = 1; round <= sweepRounds; round++)
            {
                var ticketId = Guid.NewGuid();
                await InsertCompletedTicketCloneAsync(
                    connection,
                    transaction,
                    ticket.TicketId,
                    ticketId,
                    $"unit-win-count-sweep-request-{round}",
                    $"unit-win-count-sweep-completion-{round}",
                    DateTimeOffset.UtcNow.AddSeconds(round),
                    cancellationToken);
            }

            await AssertDatabaseCountsAsync(
                connection,
                transaction,
                player.UserId,
                expectedPerUnit: sweepRounds + 1,
                cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }

        await PostgresTestEnvironment.MigrateAsync(scope.Configuration, cancellationToken);
        await AssertDatabaseCountSnapshotAsync(
            scope.WinCountStore,
            player.UserId,
            expectedPerUnit: sweepRounds + 1,
            cancellationToken);
    }

    private static void AssertCounts(IReadOnlyDictionary<int, long> counts)
    {
        Assert.Equal(2, counts.Count);
        Assert.Equal(1L, counts[101]);
        Assert.Equal(1L, counts[201]);
    }

    private static async Task MarkTicketCompletedAsync(
        string connectionString,
        Guid ticketId,
        string fingerprint,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "UPDATE battle_tickets " +
            "SET state = 'completed', completed_request_fingerprint = @fingerprint, " +
            "completed_response_json = '{}', completed_at = NOW() " +
            "WHERE ticket_id = @ticket_id AND state = 'active';",
            connection);
        command.Parameters.AddWithValue("fingerprint", fingerprint);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
    }

    private static async Task<string> ReadDeckJsonAsync(
        string connectionString,
        Guid ticketId,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT deck_json::text FROM battle_tickets WHERE ticket_id = @ticket_id;",
            connection);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        return (string?)await command.ExecuteScalarAsync(cancellationToken)
            ?? throw new InvalidOperationException("The source battle ticket has no deck snapshot.");
    }

    private static async Task InsertCompletedTicketCloneAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid sourceTicketId,
        Guid ticketId,
        string requestFingerprint,
        string completedFingerprint,
        DateTimeOffset startedAtUtc,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            INSERT INTO battle_tickets
            SELECT (jsonb_populate_record(
                NULL::battle_tickets,
                to_jsonb(source) || jsonb_build_object(
                    'ticket_id', @ticket_id,
                    'request_fingerprint', @request_fingerprint,
                    'started_at', @started_at,
                    'state', 'completed',
                    'completed_request_fingerprint', @completed_fingerprint,
                    'completed_response_json', '{}',
                    'completed_at', @started_at
                )
            )).*
            FROM battle_tickets AS source
            WHERE source.ticket_id = @source_ticket_id;
            """;
        await using var command = new NpgsqlCommand(sql, connection, transaction);
        command.Parameters.AddWithValue("ticket_id", ticketId);
        command.Parameters.AddWithValue("request_fingerprint", requestFingerprint);
        command.Parameters.AddWithValue("started_at", startedAtUtc);
        command.Parameters.AddWithValue("completed_fingerprint", completedFingerprint);
        command.Parameters.AddWithValue("source_ticket_id", sourceTicketId);
        Assert.Equal(1, await command.ExecuteNonQueryAsync(cancellationToken));
    }

    private static async Task AssertDatabaseCountsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        long userId,
        long expectedPerUnit,
        CancellationToken cancellationToken)
    {
        var counts = new Dictionary<int, long>();
        await using var command = new NpgsqlCommand(
            "SELECT unit_id, win_count FROM player_unit_battle_win_counts " +
            "WHERE user_id = @user_id ORDER BY unit_id;",
            connection,
            transaction);
        command.Parameters.AddWithValue("user_id", userId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            counts.Add(reader.GetInt32(0), reader.GetInt64(1));
        }

        Assert.Equal(2, counts.Count);
        Assert.Equal(expectedPerUnit, counts[101]);
        Assert.Equal(expectedPerUnit, counts[201]);
    }

    private static async Task AssertDatabaseCountSnapshotAsync(
        PostgresUnitBattleWinCountStore store,
        long userId,
        long expectedPerUnit,
        CancellationToken cancellationToken)
    {
        var counts = await store.GetAsync(userId, cancellationToken);
        Assert.Equal(2, counts.Count);
        Assert.Equal(expectedPerUnit, counts[101]);
        Assert.Equal(expectedPerUnit, counts[201]);
    }

    private sealed class PostgresScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString,
            IConfiguration configuration,
            PostgresPlayerStore playerStore,
            PostgresBattleSettlementStore battleStore,
            PostgresUnitBattleWinCountStore winCountStore)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
            Configuration = configuration;
            PlayerStore = playerStore;
            BattleStore = battleStore;
            WinCountStore = winCountStore;
        }

        public string ConnectionString { get; }

        public IConfiguration Configuration { get; }

        public PostgresPlayerStore PlayerStore { get; }

        public PostgresBattleSettlementStore BattleStore { get; }

        public PostgresUnitBattleWinCountStore WinCountStore { get; }

        public static async Task<PostgresScope> CreateAsync(int? maximumMigrationVersion = null)
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_unit_win_test_{Guid.NewGuid():N}";
            await using (var connection = new NpgsqlConnection(schemaConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }

            try
            {
                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["ConnectionStrings:LostFlag"] = connectionString
                        })
                    .Build();
                if (maximumMigrationVersion is int maximumVersion)
                {
                    await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                        configuration,
                        maximumVersion,
                        CancellationToken.None);
                }
                else
                {
                    await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                }

                var playerStore = new PostgresPlayerStore(configuration);
                await playerStore.InitializeAsync(CancellationToken.None);
                var battleStore = new PostgresBattleSettlementStore(configuration);
                await battleStore.InitializeAsync(CancellationToken.None);
                var winCountStore = new PostgresUnitBattleWinCountStore(configuration);
                return new PostgresScope(
                    schemaConnectionString,
                    schemaName,
                    connectionString,
                    configuration,
                    playerStore,
                    battleStore,
                    winCountStore);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public async ValueTask DisposeAsync() => await DropSchemaAsync(schemaConnectionString, schemaName);

        private static async Task DropSchemaAsync(string schemaConnectionString, string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
