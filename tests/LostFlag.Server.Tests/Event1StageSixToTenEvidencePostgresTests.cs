using Microsoft.AspNetCore.Hosting;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class Event1StageSixToTenEvidencePostgresTests
{
    [Fact]
    public async Task MissingRequiredSnapshotFailsBeforeSchemaWrites()
    {
        var connectionString = PostgresTestEnvironment.RequireConnectionString();
        using var factory = new LostFlagFactory().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Runtime:Tier", "PublicBeta");
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Resources:RequireSnapshot", "false");
            builder.UseSetting("Resources:RequireNativeCombatClosure", "true");
            builder.UseSetting(
                "Resources:SnapshotPath",
                Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "missing.json"));
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains(
            "does not use the native-combat source archive",
            exception.GetBaseException().Message,
            StringComparison.Ordinal);

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public';",
            connection);
        var tableCount = Convert.ToInt32(await command.ExecuteScalarAsync());
        Assert.Equal(0, tableCount);
    }
}
