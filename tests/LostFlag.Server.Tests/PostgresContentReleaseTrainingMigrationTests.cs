using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresContentReleaseTrainingMigrationTests
{
    [Fact]
    public async Task AppliedTrainingLifecycleKeepsItsChecksumWhileLegacyReplayMovesForward()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_training_legacy_replay_{Guid.NewGuid():N}";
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
                56,
                CancellationToken.None);
            var checksumBefore = await ScalarTextAsync(
                connectionString,
                "SELECT checksum FROM schema_migrations WHERE version = 56;");

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);

            Assert.Equal(
                checksumBefore,
                await ScalarTextAsync(
                    connectionString,
                    "SELECT checksum FROM schema_migrations WHERE version = 56;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 57 AND name = 'training_legacy_transport_replay';"));
            Assert.Equal(
                2L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM information_schema.columns " +
                    "WHERE table_schema = current_schema() " +
                    "AND table_name = 'training_operations' " +
                    "AND column_name IN ('is_legacy_operation', 'replay_until');"));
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

    [Fact]
    public async Task MigrationBackfillsRoundTripsAndProtectsTrainingRevision()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_training_release_{Guid.NewGuid():N}";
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
                55,
                CancellationToken.None);
            var legacyRevisionId = Guid.NewGuid();
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO content_release_revisions (
                    revision_id, release_id, content_state,
                    client_revision, master_revision, resource_revision, translation_revision,
                    mainline_revision, activity_revision, gacha_revision, shop_revision,
                    mission_revision, reward_revision,
                    created_at, created_by, state_changed_at, state_changed_by)
                VALUES (
                    '{{legacyRevisionId:D}}', 'legacy-training-release', 0,
                    'client', 'master', 'resource', 'translation',
                    '{{MainlineReleaseCatalog.Revision}}', 'activity', 'gacha', 'shop',
                    'mission', '{{RewardReleaseCatalog.Revision}}',
                    '2026-08-31T00:00:00Z', 'operator',
                    '2026-08-31T00:00:00Z', 'operator');

                UPDATE content_release_revisions
                SET content_state = 10,
                    state_changed_at = '2026-08-31T00:01:00Z'
                WHERE revision_id = '{{legacyRevisionId:D}}';

                UPDATE content_release_revisions
                SET content_state = 20,
                    resource_evidence_reference = 'legacy/resources',
                    resource_evidence_verified_at = '2026-08-31T00:02:00Z',
                    state_changed_at = '2026-08-31T00:02:00Z'
                WHERE revision_id = '{{legacyRevisionId:D}}';

                UPDATE content_release_revisions
                SET content_state = 30,
                    protocol_evidence_reference = 'legacy/protocol',
                    protocol_evidence_verified_at = '2026-08-31T00:03:00Z',
                    state_changed_at = '2026-08-31T00:03:00Z'
                WHERE revision_id = '{{legacyRevisionId:D}}';

                UPDATE content_release_revisions
                SET content_state = 40,
                    published_at = '2026-08-31T00:04:00Z',
                    state_changed_at = '2026-08-31T00:04:00Z'
                WHERE revision_id = '{{legacyRevisionId:D}}';
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);

            var store = new PostgresContentReleaseStore(configuration);
            await store.InitializeAsync(CancellationToken.None);
            var migrated = await store.GetAsync(legacyRevisionId, CancellationToken.None);
            Assert.NotNull(migrated);
            Assert.Equal(
                TrainingReleaseCatalog.UnpublishedRevision,
                migrated!.Snapshot.TrainingRevision);

            var rollback = await store.CreateRollbackDraftAsync(
                legacyRevisionId,
                "legacy-training-rollback",
                "operator",
                new DateTimeOffset(2026, 8, 31, 0, 5, 0, TimeSpan.Zero),
                CancellationToken.None);
            Assert.Equal(
                TrainingReleaseCatalog.UnpublishedRevision,
                rollback.Snapshot.TrainingRevision);

            var current = await store.CreateDraftAsync(
                new ContentReleaseSnapshot(
                    "current-training-release",
                    "client-current",
                    "master-current",
                    "resource-current",
                    "translation-current",
                    MainlineReleaseCatalog.Revision,
                    "activity-current",
                    "gacha-current",
                    "shop-current",
                    "mission-current",
                    RewardReleaseCatalog.Revision,
                    TrainingReleaseCatalog.Revision),
                "operator",
                new DateTimeOffset(2026, 8, 31, 0, 6, 0, TimeSpan.Zero),
                CancellationToken.None);
            var roundTrip = await store.GetAsync(current.RevisionId, CancellationToken.None);
            Assert.NotNull(roundTrip);
            Assert.Equal(TrainingReleaseCatalog.Revision, roundTrip!.Snapshot.TrainingRevision);
            Assert.Equal("activity-current", roundTrip.Snapshot.ActivityRevision);
            Assert.Equal(RewardReleaseCatalog.Revision, roundTrip.Snapshot.RewardRevision);

            var immutable = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $"UPDATE content_release_revisions SET training_revision = '{TrainingReleaseCatalog.Revision}' " +
                $"WHERE revision_id = '{legacyRevisionId:D}';"));
            Assert.Contains("snapshot columns are immutable", immutable.MessageText);

            var tooLong = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO content_release_revisions (
                    revision_id, release_id, content_state,
                    client_revision, master_revision, resource_revision, translation_revision,
                    mainline_revision, training_revision, player_growth_revision, activity_revision, gacha_revision,
                    shop_revision, mission_revision, reward_revision,
                    created_at, created_by, state_changed_at, state_changed_by)
                VALUES (
                    '{{Guid.NewGuid():D}}', 'too-long-training-release', 0,
                    'client', 'master', 'resource', 'translation',
                    '{{MainlineReleaseCatalog.Revision}}', repeat('t', 161), '{{BattleGrowthCatalog.RevisionId}}',
                    'activity', 'gacha', 'shop', 'mission', '{{RewardReleaseCatalog.Revision}}',
                    '2026-08-31T00:07:00Z', 'operator',
                    '2026-08-31T00:07:00Z', 'operator');
                """));
            Assert.Equal(PostgresErrorCodes.CheckViolation, tooLong.SqlState);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 56 AND name = 'training_lifecycle';"));
            Assert.Equal(
                5L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM information_schema.tables " +
                    "WHERE table_schema = current_schema() AND table_name IN (" +
                    "'player_training_daily_usage', 'player_training_stage_progress', " +
                    "'training_tickets', 'training_operations', 'training_reward_ledger');"));
            Assert.Equal(
                2L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM information_schema.columns " +
                    "WHERE table_schema = current_schema() " +
                    "AND table_name = 'training_operations' " +
                    "AND column_name IN ('is_legacy_operation', 'replay_until');"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connection,
                    "SELECT COUNT(*) FROM pg_indexes " +
                    "WHERE schemaname = current_schema() " +
                    "AND indexname = 'ix_training_operations_legacy_replay';"));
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

    private static async Task<long> ScalarInt64Async(
        NpgsqlConnection connection,
        string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task<long> ScalarInt64Async(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return await ScalarInt64Async(connection, sql);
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
