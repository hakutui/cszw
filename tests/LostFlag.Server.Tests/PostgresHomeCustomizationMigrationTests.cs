using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresHomeCustomizationMigrationTests
{
    [Fact]
    public async Task MigrationBackfillsExistingPlayersAndIsIdempotent()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_home_media_{Guid.NewGuid():N}";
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
                27,
                CancellationToken.None);
            await ExecuteAsync(
                connectionString,
                """
                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key, access_token)
                VALUES
                    (700000001, 'legacy-home-device', 'L700000001', 'Legacy Home',
                     'legacy-home-key', 'legacy-home-token');
                INSERT INTO player_home_background_entitlement_seed_state (user_id)
                VALUES (700000001);
                INSERT INTO player_home_bgm_entitlement_seed_state (user_id)
                VALUES (700000001);
                INSERT INTO player_home_background_entitlements (user_id, item_id)
                VALUES (700000001, 16000001);
                INSERT INTO player_home_bgm_entitlements (user_id, item_id)
                VALUES (700000001, 17000003);
                """);

            var migrator = new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance);
            await migrator.MigrateAsync(CancellationToken.None);
            await migrator.MigrateAsync(CancellationToken.None);

            await using var connection = new NpgsqlConnection(connectionString);
            await connection.OpenAsync();
            Assert.Equal(
                117L,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM player_home_background_entitlements WHERE user_id = 700000001;"));
            Assert.Equal(
                119L,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM player_home_bgm_entitlements WHERE user_id = 700000001;"));
            Assert.Equal(
                0L,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM player_home_bgm_entitlements WHERE user_id = 700000001 AND item_id = 17000002;"));
            Assert.Equal(
                1L,
                await ScalarAsync(
                    connection,
                    "SELECT COUNT(*) FROM schema_migrations WHERE version = 28 AND name = 'public_home_customization_entitlements';"));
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

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return (long)(await command.ExecuteScalarAsync()
            ?? throw new InvalidOperationException("Expected a scalar PostgreSQL result."));
    }
}
