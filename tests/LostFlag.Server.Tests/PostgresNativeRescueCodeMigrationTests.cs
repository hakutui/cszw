using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresNativeRescueCodeMigrationTests
{
    [Fact]
    public async Task BackfillPreservesLegacyStateReservesCustomCodesAndLeavesNpcCodesAlone()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(208);
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token)
            VALUES(100001,'code-owner','code-owner','Owner','key','token');
            INSERT INTO player_rescue_requests(auth_id,rescue_code,requester_user_id,target_battle_category,
                target_battle_id,public_type,status,requester_snapshot,created_at,updated_at)
            VALUES(1,'ABCDEF012345',100001,1,5003115,2,0,'{"preserve":true}','2026-11-14','2026-11-14'),
                  (2,'222222223',100001,1,5003114,1,5,'{"preserve":true}','2026-11-14','2026-11-14');
            INSERT INTO player_rescue_requests(auth_id,rescue_code,npc_user_id,target_battle_category,
                target_battle_id,public_type,status,created_at,updated_at)
            VALUES(3,'NPC-ABCDEF012345',1900000001,1,5003115,1,0,'2026-11-14','2026-11-14');
            """, 100001);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND native_rescue_code ~ '^[23458defhjmnrtABDEFGHJLMNQRT]{9}$';", 100001));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE auth_id=2 AND native_rescue_code=rescue_code AND native_rescue_code='222222223';", 100001));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_rescue_requests WHERE auth_id=1 AND rescue_code='ABCDEF012345'
            AND native_rescue_code<>'222222223' AND public_type=2 AND status=0
            AND requester_snapshot='{"preserve":true}'::jsonb AND created_at='2026-11-14' AND updated_at='2026-11-14';
            """, 100001));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE auth_id=3 AND native_rescue_code IS NULL AND rescue_code='NPC-ABCDEF012345';", 100001));
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        string alias;
        await using (var read = new NpgsqlCommand("SELECT native_rescue_code FROM player_rescue_requests WHERE auth_id=1;", connection))
            alias = (string)(await read.ExecuteScalarAsync())!;
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        await using (var read = new NpgsqlCommand("SELECT native_rescue_code FROM player_rescue_requests WHERE auth_id=1;", connection))
            Assert.Equal(alias, (string)(await read.ExecuteScalarAsync())!);

        // Both namespaces conflict through one index, and ON CONFLICT leaves the
        // transaction usable for the next allocation rather than aborting it.
        await using var transaction = await connection.BeginTransactionAsync();
        await using var collision = new NpgsqlCommand("""
            INSERT INTO player_rescue_requests(auth_id,rescue_code,native_rescue_code,requester_user_id,
                target_battle_category,target_battle_id,created_at,updated_at)
            VALUES(4,@code,@code,100001,1,5003115,NOW(),NOW()) ON CONFLICT DO NOTHING RETURNING auth_id;
            """, connection, transaction);
        collision.Parameters.AddWithValue("code", alias);
        Assert.Null(await collision.ExecuteScalarAsync());
        await using var usable = new NpgsqlCommand("SELECT 1;", connection, transaction);
        Assert.Equal(1, await usable.ExecuteScalarAsync());
        await transaction.RollbackAsync();
    }
}
