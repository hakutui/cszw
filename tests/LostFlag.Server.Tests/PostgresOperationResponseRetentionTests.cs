using LostFlag.Server.Storage;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresOperationResponseRetentionTests
{
    [Fact]
    public async Task ExpiredReceiptsCannotRestartOrReplayAndConflictAndOtherIdentitiesRemainUnchanged()
    {
        var setupDb = PostgresTestEnvironment.RequireConnectionString();
        var schema = "lostflag_operation_retention_" + Guid.NewGuid().ToString("N");
        await Execute(setupDb, $"CREATE SCHEMA {schema};");
        try
        {
            var connectionString = new NpgsqlConnectionStringBuilder(setupDb) { SearchPath = schema }.ConnectionString;
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
                { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
            await new PostgresSchemaMigrator(config, NullLogger<PostgresSchemaMigrator>.Instance).MigrateAsync(CancellationToken.None);
            await using var c = new NpgsqlConnection(connectionString);
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            const string route = "specialized/raid_battle_skip";
            var marker = OperationResponseRetentionPolicy.ExpiredResponse.Replace("'", "''");
            await using (var seed = new NpgsqlCommand($$$"""
                INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,completed_at)
                VALUES(42,'{{{route}}}','same-id','fingerprint','completed','{{{marker}}}',NOW()-INTERVAL '2 days'),
                      (43,'{{{route}}}','same-id','fingerprint','completed','{"kept":43}',NOW()-INTERVAL '2 days'),
                      (42,'shop/buy_item','same-id','fingerprint','completed','{"kept":42}',NOW()-INTERVAL '2 days'),
                      (42,'{{{route}}}','recent','fingerprint','completed','{"reward":{"point":7}}',NOW());
                """, c, t)) await seed.ExecuteNonQueryAsync();
            var before = await Snapshot(c,t);
            foreach (var retryFailed in new[] { false, true })
            {
                var error = await Assert.ThrowsAsync<ProtocolException>(() => PostgresPlayerOperationStore.ClaimAsync(
                    c,t,42,route,"same-id","fingerprint",DateTimeOffset.UtcNow,CancellationToken.None,retryFailed));
                Assert.Equal("operation_conflict",error.Code);
            }
            var conflict = await PostgresPlayerOperationStore.ClaimAsync(c,t,42,route,"same-id","different",
                DateTimeOffset.UtcNow,CancellationToken.None);
            Assert.Equal(PostgresPlayerOperationClaimStatus.Conflict,conflict.Status);
            await Assert.ThrowsAsync<ProtocolException>(() => PostgresPlayerOperationStore.ReadCompletedAsync(
                c,t,42,route,"same-id","fingerprint",CancellationToken.None));
            foreach (var identity in new[] { (User:43L,Route:route,Id:"same-id"), (User:42L,Route:"shop/buy_item",Id:"same-id"),
                (User:42L,Route:route,Id:"recent") })
            {
                var replay = await PostgresPlayerOperationStore.ClaimAsync(c,t,identity.User,identity.Route,identity.Id,
                    "fingerprint",DateTimeOffset.UtcNow,CancellationToken.None);
                Assert.Equal(PostgresPlayerOperationClaimStatus.Replayed,replay.Status);
                Assert.False(OperationResponseRetentionPolicy.IsExpiredResponse(replay.ResponseJson));
            }
            Assert.Equal(before,await Snapshot(c,t));
            await t.RollbackAsync();
        }
        finally { await Execute(setupDb,$"DROP SCHEMA IF EXISTS {schema} CASCADE;"); }
    }
    private static async Task Execute(string cs,string sql)
    {
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        await using var cmd=new NpgsqlCommand(sql,c);await cmd.ExecuteNonQueryAsync();
    }
    private static async Task<string?> Snapshot(NpgsqlConnection c,NpgsqlTransaction t)
    {
        await using var cmd=new NpgsqlCommand("SELECT jsonb_agg(to_jsonb(o) ORDER BY user_id,route,operation_id)::text FROM player_operations o;",c,t);
        return await cmd.ExecuteScalarAsync() as string;
    }
}
