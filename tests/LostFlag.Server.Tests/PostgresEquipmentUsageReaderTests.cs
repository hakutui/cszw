using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentUsageReaderTests
{
    [Fact]
    public async Task TransactionLocalJitSettingPreservesUsageAndDoesNotLeak()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        var ids = await scope.SeedAsync(session.Id);
        PostgresEquipmentUsageLifecycleTests.Ok(protocol, session,
            await PostgresEquipmentUsageLifecycleTests.Post(protocol, "/api0000", session,
                "mercenary/start", PostgresMercenarySupportEndpointTests.Selection((1, 201, ids[0], 0))));
        var connectionString = new NpgsqlConnectionStringBuilder(scope.ConnectionString)
        {
            Options = "-c jit=on",
            MaxPoolSize = 1
        }.ConnectionString;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
        var reader = new PostgresEquipmentUsageReader(configuration, TimeProvider.System);
        var usage = await reader.ReadAsync(session.StoreSession, CancellationToken.None);
        Assert.Contains($"{ids[0]},2,0;", usage);
        var invalid = await reader.ReadAsync(session.StoreSession with { AccessToken = "invalid" }, CancellationToken.None);
        Assert.Empty(invalid.Split('|')[3]);
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var setting = new NpgsqlCommand("SHOW jit;", connection);
        Assert.Equal("on", await setting.ExecuteScalarAsync());
    }
}
