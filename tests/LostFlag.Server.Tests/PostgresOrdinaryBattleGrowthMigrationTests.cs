using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresOrdinaryBattleGrowthMigrationTests
{
    [Fact]
    public async Task MigrationBackfillsGrowthStateAndPreservesLegacyBattleState()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_battle_growth_{Guid.NewGuid():N}";
        var legacyRevisionId = Guid.NewGuid();
        var legacyTicketId = Guid.NewGuid();
        var growthTicketId = Guid.NewGuid();
        const long legacyUserId = 900000058;
        const long growthUserId = 900000059;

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
                57,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    ({{legacyUserId}}, 'growth-legacy-device', 'growth-legacy-alias',
                     'Growth legacy', 'key', 'token');

                INSERT INTO player_battle_stamina
                    (user_id, max_stamina, current_stamina, reserved_stamina)
                VALUES
                    ({{legacyUserId}}, 100, 94, 6);

                INSERT INTO battle_tickets
                    (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                     request_fingerprint, started_at, stamina_cost, state)
                VALUES
                    ('{{legacyTicketId:D}}', {{legacyUserId}}, 'growth-legacy-session', 110110101,
                     '[]'::jsonb, 'growth-legacy-request', '2026-08-31T00:00:00Z', 6, 'active');

                INSERT INTO content_release_revisions (
                    revision_id, release_id, content_state,
                    client_revision, master_revision, resource_revision, translation_revision,
                    mainline_revision, training_revision, activity_revision, gacha_revision,
                    shop_revision, mission_revision, reward_revision,
                    created_at, created_by, state_changed_at, state_changed_by)
                VALUES (
                    '{{legacyRevisionId:D}}', 'legacy-growth-release', 0,
                    'client', 'master', 'resource', 'translation',
                    '{{MainlineReleaseCatalog.Revision}}', '{{TrainingReleaseCatalog.Revision}}',
                    'activity', 'gacha', 'shop', 'mission', '{{RewardReleaseCatalog.Revision}}',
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
            var battleStore = new PostgresBattleSettlementStore(configuration);
            await battleStore.InitializeAsync(CancellationToken.None);
            var migrated = await store.GetAsync(legacyRevisionId, CancellationToken.None);
            Assert.NotNull(migrated);
            Assert.Equal(
                ContentReleaseSnapshot.UnpublishedPlayerGrowthRevision,
                migrated!.Snapshot.PlayerGrowthRevision);

            var rollback = await store.CreateRollbackDraftAsync(
                legacyRevisionId,
                "legacy-growth-rollback",
                "operator",
                new DateTimeOffset(2026, 8, 31, 0, 5, 0, TimeSpan.Zero),
                CancellationToken.None);
            Assert.Equal(
                ContentReleaseSnapshot.UnpublishedPlayerGrowthRevision,
                rollback.Snapshot.PlayerGrowthRevision);

            var current = await store.CreateDraftAsync(
                new ContentReleaseSnapshot(
                    "current-growth-release",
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
                    TrainingReleaseCatalog.Revision,
                    BattleGrowthCatalog.RevisionId),
                "operator",
                new DateTimeOffset(2026, 8, 31, 0, 6, 0, TimeSpan.Zero),
                CancellationToken.None);
            var roundTrip = await store.GetAsync(current.RevisionId, CancellationToken.None);
            Assert.NotNull(roundTrip);
            Assert.Equal(BattleGrowthCatalog.RevisionId, roundTrip!.Snapshot.PlayerGrowthRevision);

            var immutableRelease = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $"UPDATE content_release_revisions SET player_growth_revision = '{BattleGrowthCatalog.RevisionId}' " +
                $"WHERE revision_id = '{legacyRevisionId:D}';"));
            Assert.Contains("snapshot columns are immutable", immutableRelease.MessageText);

            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM players WHERE user_id = {legacyUserId} AND user_rank = 1 AND user_exp = 0;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM battle_tickets WHERE ticket_id = '{legacyTicketId:D}' " +
                    "AND state = 'active' AND growth_revision IS NULL;"));
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM player_battle_stamina WHERE user_id = {legacyUserId} " +
                    "AND max_stamina = 100 AND current_stamina = 94 AND reserved_stamina = 6;"));
            Assert.Equal(
                0L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM battle_player_growth_ledger " +
                    $"WHERE user_id = {legacyUserId};"));

            await ExecuteAsync(
                connectionString,
                $"UPDATE player_battle_stamina SET max_stamina = 762 WHERE user_id = {legacyUserId};");
            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    $"SELECT COUNT(*) FROM player_battle_stamina WHERE user_id = {legacyUserId} " +
                    "AND max_stamina = 762 AND current_stamina = 94 AND reserved_stamina = 6;"));
            var aboveMaximum = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $"UPDATE player_battle_stamina SET max_stamina = 763 WHERE user_id = {legacyUserId};"));
            Assert.Equal(PostgresErrorCodes.CheckViolation, aboveMaximum.SqlState);

            await ExecuteAsync(
                connectionString,
                $$"""
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    ({{growthUserId}}, 'growth-current-device', 'growth-current-alias',
                     'Growth current', 'key', 'token');

                INSERT INTO battle_tickets
                    (ticket_id, user_id, session_fingerprint, stage_id, deck_json,
                     request_fingerprint, started_at, stamina_cost, growth_revision, state)
                VALUES
                    ('{{growthTicketId:D}}', {{growthUserId}}, 'growth-current-session', 110110101,
                     '[]'::jsonb, 'growth-current-request', '2026-08-31T00:07:00Z', 6,
                     '{{BattleGrowthCatalog.RevisionId}}', 'active');
                """);
            var immutableTicket = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
                connectionString,
                $"UPDATE battle_tickets SET growth_revision = 'another-growth-revision' " +
                $"WHERE ticket_id = '{growthTicketId:D}';"));
            Assert.Contains("snapshot columns are immutable", immutableTicket.MessageText);

            Assert.Equal(
                1L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM schema_migrations " +
                    "WHERE version = 58 AND name = 'ordinary_battle_growth';"));
            Assert.Equal(
                2L,
                await ScalarInt64Async(
                    connectionString,
                    "SELECT COUNT(*) FROM information_schema.tables " +
                    "WHERE table_schema = current_schema() AND table_name IN " +
                    "('battle_player_growth_ledger', 'battle_unit_growth_ledger');"));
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

    private static async Task<long> ScalarInt64Async(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
