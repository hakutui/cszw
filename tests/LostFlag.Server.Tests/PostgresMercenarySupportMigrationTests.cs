using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenarySupportMigrationTests
{
    [Fact]
    public async Task MigrationRerunPreservesIdentityAndEnforcesOwnershipSlotsAndCascade()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var player = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var other = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var ids = await scope.SeedAsync(player.Id);
        var foreign = await scope.SeedAsync(other.Id);
        const string insert = "INSERT INTO player_mercenary_supports(user_id,mercenary_id,unit_id,revision,updated_at) " +
            "VALUES(@user_id,1,101,'mercenary-support-selection-local/v1',NOW()) RETURNING auth_id;";
        var auth = await scope.ScalarAsync(insert, player.Id);
        const string gear = "INSERT INTO player_mercenary_support_equipments(user_id,mercenary_id,slot,equipment_auth_id) " +
            "VALUES(@user_id,1,1,@auth_id);";
        await scope.ExecuteAsync(gear, player.Id, ids[0]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(auth, await scope.ScalarAsync("SELECT auth_id FROM player_mercenary_supports WHERE user_id=@user_id", player.Id));
        Assert.Equal(PostgresErrorCodes.UniqueViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync(insert, player.Id))).SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync(
                "UPDATE player_mercenary_supports SET mercenary_id=4 WHERE user_id=@user_id", player.Id))).SqlState);
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync(
                "UPDATE player_mercenary_support_equipments SET equipment_auth_id=@auth_id WHERE user_id=@user_id",
                player.Id, foreign[0]))).SqlState);
        Assert.Equal(PostgresErrorCodes.CheckViolation,
            (await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync(
                "UPDATE player_mercenary_support_equipments SET slot=5 WHERE user_id=@user_id", player.Id))).SqlState);
        await scope.ExecuteAsync("DELETE FROM player_mercenary_supports WHERE user_id=@user_id", player.Id);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_mercenary_support_equipments WHERE user_id=@user_id", player.Id));
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id", player.Id));
    }
}
