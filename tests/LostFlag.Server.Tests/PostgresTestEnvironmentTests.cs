using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTestEnvironmentTests
{
    [Theory]
    [InlineData("Host=localhost;Port=55432;Database=lostflag_test_0123456789abcdef0123456789abcdef")]
    [InlineData("Host=::1;Port=55432;Database=lostflag_test_0123456789ab;Password=\"semi;colon\"")]
    public void ValidateConnectionStringAllowsDisposableLoopbackDatabase(string connectionString)
    {
        Assert.Equal(
            connectionString,
            PostgresTestEnvironment.ValidateConnectionString(connectionString));
    }

    [Theory]
    [InlineData("Host=postgres.example.test;Port=55432;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost,postgres.example.test;Port=55432;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost;Port=5432;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost;Port=15000;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost;Port=15001;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost;Port=15002;Database=lostflag_lfp7a_test_0123456789ab")]
    [InlineData("Host=localhost;Port=15003;Database=lostflag_test_0123456789ab")]
    [InlineData("Host=localhost;Port=55432;Database=lostflag")]
    [InlineData("Host=localhost;Port=55432;Database=LoStFlAg")]
    [InlineData("Host=localhost;Port=55432;Database=lostflag_runtime")]
    [InlineData("Host=localhost;Port=55432;Database=lostflag_test_disposable")]
    [InlineData("Host=localhost;Port=55432;Database=\"lostflag_test_0123456789ab\n\"")]
    [InlineData("Host=localhost;Port=55432")]
    [InlineData("Host=localhost;Port=55432;Database= ")]
    public void ValidateConnectionStringRejectsUnsafeTarget(string connectionString)
    {
        Assert.Throws<InvalidOperationException>(
            () => PostgresTestEnvironment.ValidateConnectionString(connectionString));
    }

    [Fact]
    public async Task MigrationHelpersRejectUnsafeConfigurationBeforeOpeningAConnection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:LostFlag"] =
                    "Host=postgres.example.test;Port=55432;Database=lostflag_test_0123456789ab"
            })
            .Build();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => PostgresTestEnvironment.ApplyMigrationsThroughAsync(
                configuration,
                maximumVersion: 1,
                CancellationToken.None));
    }
}
