using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace LostFlag.Server.Storage;

internal sealed record PostgresSchemaMigration(
    int Version,
    string Name,
    string Checksum,
    string Sql);

internal sealed record AppliedPostgresSchemaMigration(
    int Version,
    string Name,
    string Checksum);

internal sealed partial class PostgresSchemaMigrator(
    IConfiguration configuration,
    ILogger<PostgresSchemaMigrator> logger)
{
    private const string ResourceMarker = ".Storage.Migrations.";
    private const int EventReleaseRetirementTimeMigrationVersion = 87;
    private const string EventReleaseRetirementTimeMigrationName =
        "event_release_retirement_time";
    private const string EventReleaseRetirementTimeRepairChecksum =
        "8748e34ad5e1ae2f076a0f4b6fdd652ea445d39e5fb9710249c981141570d1fa";
    private const string EventReleaseRetirementTimeValidatedConstraintChecksum =
        "b5921f68a4ba3318650584de611fd98094319847695a61accf9b02e5335a7684";

    private readonly string connectionString =
        configuration.GetConnectionString("LostFlag")
        ?? throw new InvalidOperationException("ConnectionStrings:LostFlag is required.");

    public async Task MigrateAsync(CancellationToken cancellationToken)
    {
        var migrations = LoadEmbeddedMigrations(typeof(PostgresSchemaMigrator).Assembly);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var migrationLock = new NpgsqlCommand(
                         "SELECT pg_advisory_xact_lock(1280132698, 1);",
                         connection,
                         transaction))
        {
            await migrationLock.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (var bootstrap = new NpgsqlCommand(
                         """
                         CREATE TABLE IF NOT EXISTS schema_migrations (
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

        var applied = await ReadAppliedMigrationsAsync(
            connection,
            transaction,
            cancellationToken);
        ValidateAppliedMigrations(migrations, applied);

        var appliedVersions = applied.Select(item => item.Version).ToHashSet();
        var appliedCount = 0;
        foreach (var migration in migrations.Where(item => !appliedVersions.Contains(item.Version)))
        {
            await using (var command = new NpgsqlCommand(migration.Sql, connection, transaction))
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
            appliedCount++;
        }

        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation(
            "PostgreSQL schema migrations ready: packaged={Packaged}, already_applied={Existing}, newly_applied={Applied}",
            migrations.Count,
            applied.Count,
            appliedCount);
    }

    internal static IReadOnlyList<PostgresSchemaMigration> LoadEmbeddedMigrations(
        Assembly assembly)
    {
        ArgumentNullException.ThrowIfNull(assembly);

        var migrations = new List<PostgresSchemaMigration>();
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var resourceName in assembly.GetManifestResourceNames()
                     .Where(name => name.Contains(ResourceMarker, StringComparison.Ordinal))
                     .Order(StringComparer.Ordinal))
        {
            var fileName = resourceName[(resourceName.IndexOf(ResourceMarker, StringComparison.Ordinal) +
                                         ResourceMarker.Length)..];
            var match = MigrationFileNamePattern().Match(fileName);
            if (!match.Success)
            {
                throw new InvalidDataException(
                    $"Embedded PostgreSQL migration has an invalid name: {fileName}");
            }

            using var stream = assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidDataException(
                    $"Embedded PostgreSQL migration cannot be opened: {resourceName}");
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            var bytes = buffer.ToArray();
            var sql = NormalizeSql(utf8.GetString(bytes));
            if (string.IsNullOrWhiteSpace(sql))
            {
                throw new InvalidDataException(
                    $"Embedded PostgreSQL migration is empty: {fileName}");
            }

            migrations.Add(new PostgresSchemaMigration(
                int.Parse(match.Groups["version"].Value, System.Globalization.CultureInfo.InvariantCulture),
                match.Groups["name"].Value,
                ComputeChecksum(sql),
                sql));
        }

        ValidateCatalog(migrations);
        return migrations;
    }

    internal static void ValidateCatalog(IReadOnlyList<PostgresSchemaMigration> migrations)
    {
        ArgumentNullException.ThrowIfNull(migrations);
        if (migrations.Count == 0)
        {
            throw new InvalidDataException("No embedded PostgreSQL migrations were found.");
        }

        var expectedVersion = 1;
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var migration in migrations.OrderBy(item => item.Version))
        {
            if (migration.Version != expectedVersion)
            {
                throw new InvalidDataException(
                    $"PostgreSQL migrations must be contiguous from 0001; expected {expectedVersion:D4}, found {migration.Version:D4}.");
            }

            if (!names.Add(migration.Name))
            {
                throw new InvalidDataException(
                    $"PostgreSQL migration name is duplicated: {migration.Name}");
            }

            expectedVersion++;
        }
    }

    internal static string NormalizeSql(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        if (sql.Length > 0 && sql[0] == '\uFEFF')
        {
            sql = sql[1..];
        }

        return sql.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
    }

    internal static string ComputeChecksum(string sql)
    {
        ArgumentNullException.ThrowIfNull(sql);
        return Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(sql)))
            .ToLowerInvariant();
    }

    internal static void ValidateAppliedMigrations(
        IReadOnlyList<PostgresSchemaMigration> packaged,
        IReadOnlyList<AppliedPostgresSchemaMigration> applied)
    {
        ArgumentNullException.ThrowIfNull(packaged);
        ArgumentNullException.ThrowIfNull(applied);

        var packagedByVersion = packaged.ToDictionary(item => item.Version);
        foreach (var existing in applied)
        {
            if (!packagedByVersion.TryGetValue(existing.Version, out var migration))
            {
                throw new InvalidOperationException(
                    $"Database migration {existing.Version:D4} is newer than or absent from this server build.");
            }

            if (!string.Equals(existing.Name, migration.Name, StringComparison.Ordinal) ||
                !IsCompatibleChecksum(migration, existing.Checksum))
            {
                throw new InvalidOperationException(
                    $"Database migration {existing.Version:D4} no longer matches the immutable packaged migration.");
            }
        }

        if (applied.Count == 0)
        {
            return;
        }

        var appliedVersions = applied.Select(item => item.Version).ToHashSet();
        var highestApplied = appliedVersions.Max();
        var missingHistorical = packaged.FirstOrDefault(
            item => item.Version <= highestApplied && !appliedVersions.Contains(item.Version));
        if (missingHistorical is not null)
        {
            throw new InvalidOperationException(
                $"Database migration history has a gap at {missingHistorical.Version:D4}.");
        }
    }

    internal static bool IsCompatibleChecksum(
        PostgresSchemaMigration migration,
        string appliedChecksum)
    {
        ArgumentNullException.ThrowIfNull(migration);
        ArgumentNullException.ThrowIfNull(appliedChecksum);
        if (string.Equals(appliedChecksum, migration.Checksum, StringComparison.Ordinal))
        {
            return true;
        }

        // A short-lived local build applied 0087 with the chronology repair
        // that now lives in 0088. Accept only that exact known checksum so
        // those databases can advance without weakening migration integrity
        // checks for any other version or payload.
        if (migration.Version == EventReleaseRetirementTimeMigrationVersion &&
            string.Equals(
                migration.Name,
                EventReleaseRetirementTimeMigrationName,
                StringComparison.Ordinal) &&
            (string.Equals(
                 appliedChecksum,
                 EventReleaseRetirementTimeRepairChecksum,
                 StringComparison.Ordinal) ||
             string.Equals(
                 appliedChecksum,
                 EventReleaseRetirementTimeValidatedConstraintChecksum,
                 StringComparison.Ordinal)))
        {
            return true;
        }

        var normalizedSql = NormalizeSql(migration.Sql);
        var canonicalChecksum = ComputeChecksum(normalizedSql);
        if (!string.Equals(migration.Checksum, canonicalChecksum, StringComparison.Ordinal))
        {
            return false;
        }

        var crlfSql = normalizedSql.Replace("\n", "\r\n", StringComparison.Ordinal);
        return string.Equals(
                   appliedChecksum,
                   ComputeChecksum("\uFEFF" + normalizedSql),
                   StringComparison.Ordinal) ||
               string.Equals(
                   appliedChecksum,
                   ComputeChecksum(crlfSql),
                   StringComparison.Ordinal) ||
               string.Equals(
                   appliedChecksum,
                   ComputeChecksum("\uFEFF" + crlfSql),
                   StringComparison.Ordinal);
    }

    private static async Task<IReadOnlyList<AppliedPostgresSchemaMigration>>
        ReadAppliedMigrationsAsync(
            NpgsqlConnection connection,
            NpgsqlTransaction transaction,
            CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            "SELECT version, name, checksum FROM schema_migrations ORDER BY version;",
            connection,
            transaction);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var migrations = new List<AppliedPostgresSchemaMigration>();
        while (await reader.ReadAsync(cancellationToken))
        {
            migrations.Add(new AppliedPostgresSchemaMigration(
                reader.GetInt32(0),
                reader.GetString(1),
                reader.GetString(2)));
        }

        return migrations;
    }

    [GeneratedRegex(
        "^(?<version>[0-9]{4})__(?<name>[a-z0-9_]+)\\.sql$",
        RegexOptions.CultureInvariant)]
    private static partial Regex MigrationFileNamePattern();
}
