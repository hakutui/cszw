using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresStorySchemaMigrationContractTests
{
    [Fact]
    public void StoryMigrationsOwnStoryAndExhibitionBattleSchema()
    {
        var migrations = PostgresSchemaMigrator.LoadEmbeddedMigrations(
            typeof(PostgresSchemaMigrator).Assembly);

        var story = Assert.Single(migrations, migration => migration.Version == 7);
        Assert.Equal("story", story.Name);
        foreach (var requiredSql in new[]
                 {
                     "CREATE TABLE IF NOT EXISTS story_chapters",
                     "CREATE TABLE IF NOT EXISTS story_episodes",
                     "CREATE TABLE IF NOT EXISTS story_progress",
                     "DROP CONSTRAINT IF EXISTS story_episodes_chapter_id_sort_order_key"
                 })
        {
            Assert.Contains(requiredSql, story.Sql, StringComparison.Ordinal);
        }

        var exhibitionBattle = Assert.Single(migrations, migration => migration.Version == 8);
        Assert.Equal("story_exhibition_battle", exhibitionBattle.Name);
        foreach (var requiredSql in new[]
                 {
                     "CREATE TABLE IF NOT EXISTS story_exhibition_battles",
                     "ADD COLUMN IF NOT EXISTS has_victory",
                     "ADD COLUMN IF NOT EXISTS first_victory_at",
                     "UPDATE story_exhibition_battles",
                     "DROP CONSTRAINT IF EXISTS story_exhibition_battles_check",
                     "ADD CONSTRAINT story_exhibition_battles_attempt_check",
                     "ADD CONSTRAINT story_exhibition_battles_victory_check"
                 })
        {
            Assert.Contains(requiredSql, exhibitionBattle.Sql, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("PostgresStoryStore.cs")]
    [InlineData("PostgresStoryExhibitionBattleStore.cs")]
    public void MigratedStoryStoresContainNoRuntimeSchemaMutation(string fileName)
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            fileName));

        foreach (var schemaMutation in new[]
                 {
                     "CREATE TABLE",
                     "CREATE INDEX",
                     "ALTER TABLE",
                     "ALTER SEQUENCE",
                     "DROP TABLE",
                     "DROP CONSTRAINT"
                 })
        {
            Assert.DoesNotContain(
                schemaMutation,
                source,
                StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void StoryStoreKeepsCatalogSeedingOutsideTheSchemaMigration()
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            "PostgresStoryStore.cs"));

        Assert.Contains("SeedCatalogAsync", source, StringComparison.Ordinal);
        Assert.Contains("UPDATE story_episodes", source, StringComparison.Ordinal);
        Assert.Contains("FROM story_progress LIMIT 0", source, StringComparison.Ordinal);
    }

    [Fact]
    public void ExhibitionBattleStoreValidatesMigratedSchemaAtStartup()
    {
        var source = File.ReadAllText(FindRepositoryFile(
            "src",
            "LostFlag.Server",
            "Storage",
            "PostgresStoryExhibitionBattleStore.cs"));

        Assert.Contains(
            "FROM story_exhibition_battles LIMIT 0",
            source,
            StringComparison.Ordinal);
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
            "Could not find a migrated PostgreSQL Story Store source file from the test workspace.");
    }
}
