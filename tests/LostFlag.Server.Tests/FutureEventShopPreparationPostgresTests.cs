using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FutureEventShopPreparationPostgresTests
{
    private static readonly DateTimeOffset Now =
        new(2026, 10, 1, 0, 30, 0, TimeSpan.Zero);

    [Fact]
    public async Task ConcurrentHostsReuseOnePublishedPreparationRevision()
    {
        await using var scope = await PostgresScope.CreateAsync();
        var firstHost = new PostgresEventShopStore(scope.Configuration);
        var secondHost = new PostgresEventShopStore(scope.Configuration);
        var configVersion = LaunchEventShopCatalog.GetSharedConfigVersion(5);
        var ready = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);

        async Task<EventShopRevision> PrepareAsync(PostgresEventShopStore store)
        {
            await ready.Task;
            return await store.GetOrCreatePublishedPreparationAsync(
                5,
                configVersion,
                Now,
                CancellationToken.None);
        }

        var firstTask = PrepareAsync(firstHost);
        var secondTask = PrepareAsync(secondHost);
        ready.SetResult();
        var prepared = await Task.WhenAll(firstTask, secondTask);

        Assert.Equal(prepared[0], prepared[1]);
        Assert.Equal(EventShopRevisionState.Published, prepared[0].State);
        Assert.Equal(
            prepared[0],
            await firstHost.GetPublishedAsync(5, CancellationToken.None));
        Assert.Equal(
            prepared[0],
            Assert.Single(await firstHost.ListRevisionsAsync(CancellationToken.None)));
    }

    private sealed class PostgresScope : IAsyncDisposable
    {
        private readonly string schemaName;
        private readonly string schemaConnectionString;

        private PostgresScope(
            string schemaName,
            string schemaConnectionString,
            IConfiguration configuration)
        {
            this.schemaName = schemaName;
            this.schemaConnectionString = schemaConnectionString;
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; }

        public static async Task<PostgresScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_future_shop_{Guid.NewGuid():N}";
            await using var setupConnection = new NpgsqlConnection(schemaConnectionString);
            try
            {
                await setupConnection.OpenAsync();
                await using var create = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    setupConnection);
                await create.ExecuteNonQueryAsync();
            }
            catch (NpgsqlException exception)
            {
                throw PostgresTestEnvironment.Unavailable(exception);
            }

            try
            {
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
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                return new PostgresScope(
                    schemaName,
                    schemaConnectionString,
                    configuration);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public ValueTask DisposeAsync() =>
            new(DropSchemaAsync(schemaConnectionString, schemaName));

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
