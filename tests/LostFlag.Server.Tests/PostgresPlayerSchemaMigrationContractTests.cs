using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPlayerSchemaMigrationContractTests
{
    [Fact]
    public void EmbeddedCatalogContainsContiguousPlayerCoreMigration()
    {
        var migrations = PostgresSchemaMigrator.LoadEmbeddedMigrations(
            typeof(PostgresSchemaMigrator).Assembly);

        Assert.Equal(
            Enumerable.Range(1, migrations.Count),
            migrations.Select(migration => migration.Version));

        var playerCore = Assert.Single(migrations, migration => migration.Version == 2);
        Assert.Equal("player_core", playerCore.Name);

        foreach (var requiredSql in new[]
                 {
                     "CREATE TABLE IF NOT EXISTS players",
                     "CREATE INDEX IF NOT EXISTS ix_players_access_token",
                     "CREATE TABLE IF NOT EXISTS player_home_background_entitlements",
                     "CREATE TABLE IF NOT EXISTS player_home_background_entitlement_seed_state",
                     "CREATE TABLE IF NOT EXISTS player_home_bgm_entitlements",
                     "CREATE TABLE IF NOT EXISTS player_home_bgm_entitlement_seed_state",
                     "CREATE TABLE IF NOT EXISTS player_units",
                     "CREATE TABLE IF NOT EXISTS player_decks",
                     "CREATE TABLE IF NOT EXISTS player_deck_positions",
                     "FOREIGN KEY (user_id, unit_id)",
                     "INSERT INTO player_home_background_entitlement_seed_state (user_id)",
                     "INSERT INTO player_home_bgm_entitlement_seed_state (user_id)",
                     "INSERT INTO player_units",
                     "UPDATE players AS player",
                     "DEFAULT 0",
                     "DEFAULT 201",
                     "DEFAULT 16000001",
                     "DEFAULT 17000003",
                     "ARRAY[101, 201]",
                     "skill_max_step",
                     "    3,\n    FALSE,",
                     "WITH seeded_decks AS",
                     "(1, 101)",
                     "(2, 201)"
                 })
        {
            Assert.Contains(requiredSql, playerCore.Sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PlayerStoreContainsNoRuntimeSchemaMutationStatements()
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            "PostgresPlayerStore.cs"));

        foreach (var schemaMutation in new[]
                 {
                     "CREATE TABLE",
                     "CREATE INDEX",
                     "ALTER TABLE",
                     "ALTER SEQUENCE",
                     "DROP CONSTRAINT",
                     "pg_advisory_xact_lock"
                 })
        {
            Assert.DoesNotContain(schemaMutation, source, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("LIMIT 0", source, StringComparison.Ordinal);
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
            "Could not find the PostgresPlayerStore source file from the test workspace.");
    }
}
