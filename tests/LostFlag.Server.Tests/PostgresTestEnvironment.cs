using System.Net;
using System.Text.RegularExpressions;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace LostFlag.Server.Tests;

internal static class PostgresTestEnvironment
{
    private const string ConnectionVariable = "LOSTFLAG_POSTGRES_TEST_CONNECTION";
    private static readonly Regex DisposableDatabaseName = new(
        "^lostflag_(?:lfp7a_)?test_[0-9a-f]{12,32}\\z",
        RegexOptions.CultureInvariant);

    public static string RequireConnectionString()
    {
        var connectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            throw new InvalidOperationException(
                $"PostgreSQL integration tests require {ConnectionVariable}; they must not silently pass without a database.");
        }

        return ValidateConnectionString(connectionString);
    }

    public static Task MigrateAsync(
        IConfiguration configuration,
        CancellationToken cancellationToken)
    {
        RequireConfiguredConnectionString(configuration);
        return new PostgresSchemaMigrator(
                configuration,
                NullLogger<PostgresSchemaMigrator>.Instance)
            .MigrateAsync(cancellationToken);
    }

    public static async Task ApplyMigrationsThroughAsync(
        IConfiguration configuration,
        int maximumVersion,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumVersion);
        var connectionString = RequireConfiguredConnectionString(configuration);
        var migrations = PostgresSchemaMigrator.LoadEmbeddedMigrations(
                typeof(PostgresSchemaMigrator).Assembly)
            .Where(migration => migration.Version <= maximumVersion)
            .ToArray();
        if (migrations.Length != maximumVersion)
        {
            throw new InvalidOperationException(
                $"Migration catalog does not contain versions 1 through {maximumVersion}.");
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (var bootstrap = new NpgsqlCommand(
                         """
                         CREATE TABLE schema_migrations (
                             version INTEGER PRIMARY KEY CHECK (version > 0),
                             name TEXT NOT NULL UNIQUE
                                 CHECK (length(btrim(name)) BETWEEN 1 AND 120),
                             checksum CHAR(64) NOT NULL
                                 CHECK (checksum ~ '^[0-9a-f]{64}$'),
                             applied_at TIMESTAMPTZ NOT NULL DEFAULT NOW()
                         );
                         """,
                         connection,
                         transaction))
        {
            await bootstrap.ExecuteNonQueryAsync(cancellationToken);
        }

        foreach (var migration in migrations)
        {
            await using (var command = new NpgsqlCommand(
                             migration.Sql,
                             connection,
                             transaction))
            {
                await command.ExecuteNonQueryAsync(cancellationToken);
            }

            await using var record = new NpgsqlCommand(
                """
                INSERT INTO schema_migrations (version, name, checksum)
                VALUES (@version, @name, @checksum);
                """,
                connection,
                transaction);
            record.Parameters.AddWithValue("version", migration.Version);
            record.Parameters.AddWithValue("name", migration.Name);
            record.Parameters.AddWithValue("checksum", migration.Checksum);
            await record.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    public static InvalidOperationException Unavailable(NpgsqlException exception) =>
        new(
            "The configured PostgreSQL integration-test database is unavailable; the test must not silently pass.",
            exception);

    internal static string ValidateConnectionString(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        var builder = new NpgsqlConnectionStringBuilder(connectionString);
        if (!IsLoopbackHost(builder.Host))
        {
            throw new InvalidOperationException(
                "PostgreSQL integration tests may connect only to a loopback host.");
        }

        if (!builder.ContainsKey("Port") ||
            builder.Port != 55432)
        {
            throw new InvalidOperationException(
                "PostgreSQL integration tests require an explicit disposable PostgreSQL port 55432.");
        }

        if (string.IsNullOrWhiteSpace(builder.Database))
        {
            throw new InvalidOperationException(
                "PostgreSQL integration tests require an explicit nonempty disposable database name.");
        }

        if (!DisposableDatabaseName.IsMatch(builder.Database))
        {
            throw new InvalidOperationException(
                "PostgreSQL integration tests require a runner-generated disposable database name.");
        }

        return connectionString;
    }

    private static string RequireConfiguredConnectionString(IConfiguration configuration) =>
        ValidateConnectionString(
            configuration.GetConnectionString("LostFlag")
            ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required."));

    private static bool IsLoopbackHost(string? host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address);
}
