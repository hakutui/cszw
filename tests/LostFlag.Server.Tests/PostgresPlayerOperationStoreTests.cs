using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPlayerOperationStoreTests
{
    [Theory]
    [InlineData("contains space")]
    [InlineData("slash/value")]
    [InlineData("中文编号")]
    public async Task StoreRejectsOperationIdsOutsideTheSharedProtocolAlphabet(string operationId)
    {
        await using var connection = new NpgsqlConnection();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            PostgresPlayerOperationStore.ClaimAsync(
                connection,
                null!,
                42,
                "gacha/play",
                operationId,
                "button:10001002",
                new DateTimeOffset(2026, 8, 27, 8, 0, 0, TimeSpan.Zero),
                CancellationToken.None));
    }

    [Fact]
    public async Task OperationCompletesOrFailsAndReplaysTheFirstTerminalResult()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_player_operations_{Guid.NewGuid():N}";
        try
        {
            await ExecuteSchemaSqlAsync(
                schemaConnectionString,
                $"CREATE SCHEMA \"{schemaName}\";");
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
            await new PostgresSchemaMigrator(
                    configuration,
                    NullLogger<PostgresSchemaMigrator>.Instance)
                .MigrateAsync(CancellationToken.None);

            var now = new DateTimeOffset(2026, 8, 27, 8, 0, 0, TimeSpan.Zero);
            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var started = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "draw-001",
                    "button:10001002",
                    now,
                    CancellationToken.None);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Started, started.Status);
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "draw-001",
                    "button:10001002",
                    "{\"prizes\":[]}",
                    now,
                    CancellationToken.None);

                var failedStarted = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "shop/buy_item",
                    "shop-001",
                    "item:810001:quantity:1",
                    now,
                    CancellationToken.None);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Started, failedStarted.Status);
                await PostgresPlayerOperationStore.FailAsync(
                    connection,
                    transaction,
                    42,
                    "shop/buy_item",
                    "shop-001",
                    "item:810001:quantity:1",
                    "{\"code\":\"insufficient\"}",
                    "insufficient",
                    now,
                    CancellationToken.None);
                await transaction.CommitAsync();
            }

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var replay = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "draw-001",
                    "button:10001002",
                    now.AddDays(1),
                    CancellationToken.None);
                var conflict = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "draw-001",
                    "button:10001001",
                    now.AddDays(1),
                    CancellationToken.None);
                var failedReplay = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "shop/buy_item",
                    "shop-001",
                    "item:810001:quantity:1",
                    now.AddDays(1),
                    CancellationToken.None);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Replayed, replay.Status);
                Assert.Equal("{\"prizes\":[]}", replay.ResponseJson);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Conflict, conflict.Status);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Failed, failedReplay.Status);
                Assert.Equal("{\"code\":\"insufficient\"}", failedReplay.ResponseJson);
                Assert.Equal("insufficient", failedReplay.ErrorCode);
                await transaction.CommitAsync();
            }

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var started = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "rolled-back-001",
                    "button:10001002",
                    now,
                    CancellationToken.None);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Started, started.Status);
                await transaction.RollbackAsync();
            }

            await using (var connection = new NpgsqlConnection(connectionString))
            {
                await connection.OpenAsync();
                await using var transaction = await connection.BeginTransactionAsync();
                var retried = await PostgresPlayerOperationStore.ClaimAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "rolled-back-001",
                    "button:10001002",
                    now.AddMinutes(1),
                    CancellationToken.None);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Started, retried.Status);
                await PostgresPlayerOperationStore.CompleteAsync(
                    connection,
                    transaction,
                    42,
                    "gacha/play",
                    "rolled-back-001",
                    "button:10001002",
                    "{\"prizes\":[]}",
                    now.AddMinutes(1),
                    CancellationToken.None);
                await transaction.CommitAsync();
            }
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            try
            {
                await ExecuteSchemaSqlAsync(
                    schemaConnectionString,
                    $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }
        }
    }

    private static async Task ExecuteSchemaSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
