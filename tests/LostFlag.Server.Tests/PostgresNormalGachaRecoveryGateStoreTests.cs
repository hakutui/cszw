using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresNormalGachaRecoveryGateStoreTests
{
    [Fact]
    public async Task LegacyEvidenceCompleteCandidateWithoutResourcesMigratesToBlocked()
    {
        await using var scope = await PostgresNormalGachaRecoveryGateScope.CreateLegacyAsync();
        var candidateId = await scope.SeedLegacyEvidenceCompleteWithoutResourcesAsync();
        await scope.MigrateAsync();

        var reloaded = new PostgresNormalGachaRecoveryGateStore(scope.Configuration);
        await reloaded.InitializeAsync(CancellationToken.None);
        var candidate = await reloaded.GetAsync(candidateId, CancellationToken.None);

        Assert.NotNull(candidate);
        Assert.Equal(NormalGachaRecoveryGateState.Blocked, candidate!.State);
        Assert.Empty(candidate.RequiredResourcePaths);
        Assert.Equal(
            "At least one required resource path is required.",
            candidate.BlockingReason);
    }

    [Fact]
    public async Task PostgreSqlInitializesAndReadsDuplicateCandidatesAfterRestart()
    {
        await using var scope = await PostgresNormalGachaRecoveryGateScope.CreateAsync();
        var service = new NormalGachaRecoveryGateService(scope.Store, _ => true);
        var createdAt = new DateTimeOffset(2026, 8, 26, 10, 0, 0, TimeSpan.Zero);
        var first = await service.AssessAsync(
            40001,
            17,
            "capture/normal-gacha/40001/button-17/a",
            ["Gacha/40001/background.pack"],
            createdAt,
            CancellationToken.None);
        var second = await service.AssessAsync(
            40001,
            17,
            "capture/normal-gacha/40001/button-17/b",
            ["Gacha/40001/background.pack"],
            createdAt.AddMinutes(1),
            CancellationToken.None);

        var reloaded = new PostgresNormalGachaRecoveryGateStore(scope.Configuration);
        await reloaded.InitializeAsync(CancellationToken.None);
        var candidates = await reloaded.ListAsync(CancellationToken.None);
        var persistedFirst = await reloaded.GetAsync(first.CandidateId, CancellationToken.None);

        Assert.Equal("Postgres", reloaded.ProviderName);
        Assert.Equal(2, candidates.Count);
        Assert.Equal(
            [second.CandidateId, first.CandidateId],
            candidates.Select(candidate => candidate.CandidateId));
        Assert.All(candidates, candidate =>
        {
            Assert.Equal(40001, candidate.PoolId);
            Assert.Equal(17, candidate.ButtonId);
            Assert.Equal(NormalGachaRecoveryGateState.EvidenceComplete, candidate.State);
        });
        Assert.NotNull(persistedFirst);
        Assert.Equal(first.ProtocolEvidenceReference, persistedFirst!.ProtocolEvidenceReference);
    }

    private sealed class PostgresNormalGachaRecoveryGateScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresNormalGachaRecoveryGateScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration,
            PostgresNormalGachaRecoveryGateStore store)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
            Store = store;
        }

        public IConfiguration Configuration { get; }

        public PostgresNormalGachaRecoveryGateStore Store { get; }

        public async Task<Guid> SeedLegacyEvidenceCompleteWithoutResourcesAsync()
        {
            var candidateId = Guid.NewGuid();
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO normal_gacha_recovery_gate_candidates
                    (candidate_id, pool_id, button_id, state, protocol_evidence_reference,
                     required_resource_paths, missing_resource_paths, blocking_reason, created_at)
                VALUES
                    (@candidate_id, 40001, 17, 30, 'capture/legacy/40001/button-17',
                     '{}', '{}', NULL, '2026-08-26T10:00:00Z');
                """,
                connection);
            command.Parameters.AddWithValue("candidate_id", candidateId);
            await command.ExecuteNonQueryAsync();
            return candidateId;
        }

        public Task MigrateAsync() =>
            MigrateAsync(CancellationToken.None);

        public static Task<PostgresNormalGachaRecoveryGateScope> CreateAsync() =>
            CreateAsync(migrate: true);

        public static async Task<PostgresNormalGachaRecoveryGateScope> CreateLegacyAsync()
        {
            var scope = await CreateAsync(migrate: false);
            await scope.PrepareLegacySchemaAsync();
            return scope;
        }

        private static async Task<PostgresNormalGachaRecoveryGateScope> CreateAsync(bool migrate)
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_normal_gacha_recovery_gate_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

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
            var store = new PostgresNormalGachaRecoveryGateStore(configuration);
            var scope = new PostgresNormalGachaRecoveryGateScope(
                schemaName,
                schemaConnectionString,
                configuration,
                store);
            if (migrate)
            {
                await scope.MigrateAsync();
            }

            return scope;
        }

        private async Task MigrateAsync(CancellationToken cancellationToken)
        {
            await PostgresTestEnvironment.MigrateAsync(Configuration, cancellationToken);
            await Store.InitializeAsync(cancellationToken);
        }

        private async Task PrepareLegacySchemaAsync()
        {
            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                Configuration,
                12,
                CancellationToken.None);
            await using var connection = new NpgsqlConnection(
                Configuration.GetConnectionString("LostFlag"));
            await connection.OpenAsync();
            await using (var command = new NpgsqlCommand(
                             """
                             CREATE TABLE normal_gacha_recovery_gate_candidates (
                                 candidate_id UUID PRIMARY KEY,
                                 pool_id INTEGER NOT NULL CHECK (pool_id > 0),
                                 button_id INTEGER NOT NULL CHECK (button_id > 0),
                                 state INTEGER NOT NULL CHECK (state IN (10, 20, 30)),
                                 protocol_evidence_reference TEXT NULL,
                                 required_resource_paths TEXT[] NOT NULL,
                                 missing_resource_paths TEXT[] NOT NULL,
                                 blocking_reason TEXT NULL,
                                 created_at TIMESTAMPTZ NOT NULL,
                                 CONSTRAINT normal_gacha_recovery_gate_candidate_state_check CHECK (
                                     (state = 10 AND protocol_evidence_reference IS NULL AND
                                      cardinality(missing_resource_paths) = 0 AND blocking_reason IS NULL) OR
                                     (state = 20 AND blocking_reason IS NOT NULL) OR
                                     (state = 30 AND protocol_evidence_reference IS NOT NULL AND
                                     cardinality(missing_resource_paths) = 0 AND blocking_reason IS NULL)
                                 )
                             );
                             """,
                             connection))
            {
                await command.ExecuteNonQueryAsync();
            }
        }

        public async ValueTask DisposeAsync()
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
