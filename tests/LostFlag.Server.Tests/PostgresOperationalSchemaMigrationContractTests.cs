using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresOperationalSchemaMigrationContractTests
{
    [Fact]
    public void PublishedPool30199IsAcceptedByTheGachaOrderMigration()
    {
        var migrations = PostgresSchemaMigrator.LoadEmbeddedMigrations(
            typeof(PostgresSchemaMigrator).Assembly);

        var deployedRaidJackpot = Assert.Single(migrations, migration => migration.Version == 215);
        Assert.Equal("raid_jackpot", deployedRaidJackpot.Name);
        Assert.Equal(
            "55476a016d5edcd553652861ae7b2230e3716bf6f65a358681cd652c27afe8a7",
            deployedRaidJackpot.Checksum);

        var gacha = Assert.Single(migrations, migration => migration.Version == 216);
        Assert.Equal("gacha_pool_30199_button", gacha.Name);
        Assert.Contains("30199", gacha.Sql, StringComparison.Ordinal);
        Assert.Contains("pool_id * 100 + 1, pool_id * 100 + 2", gacha.Sql, StringComparison.Ordinal);
        Assert.Contains("pool_id * 100 + 3, pool_id * 100 + 4", gacha.Sql, StringComparison.Ordinal);
        Assert.Contains("30539", gacha.Sql, StringComparison.Ordinal);
    }

    private static string FindRepositoryFile(params string[] relativePath)
    {
        foreach (var startDirectory in new[]
                 {
                     Directory.GetCurrentDirectory(),
                     AppContext.BaseDirectory
                 })
        {
            for (DirectoryInfo? directory = new(startDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                var candidate = Path.Combine([directory.FullName, .. relativePath]);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        throw new FileNotFoundException(
            "Could not find a migrated PostgreSQL Store source file from the test workspace.");
    }
}
