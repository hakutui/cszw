using System.Globalization;
using System.Reflection;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueDeadlineProjectionTests
{
    [Theory]
    [InlineData(true, 0, true)]
    [InlineData(true, 1, true)]
    [InlineData(true, 2, true)]
    [InlineData(true, 3, true)]
    [InlineData(true, 4, true)]
    [InlineData(true, 5, true)]
    [InlineData(false, 0, true)]
    [InlineData(false, 1, true)]
    [InlineData(false, 2, true)]
    [InlineData(false, 3, true)]
    [InlineData(false, 4, true)]
    [InlineData(false, 5, true)]
    [InlineData(false, 1, false)]
    public async Task ActualProjectionUsesRequestLifetimeOrActiveNpcLease(bool human, int status, bool lease)
    {
        await using var connection = new NpgsqlConnection(PostgresTestEnvironment.RequireConnectionString());
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        const string setup = """
            CREATE TEMP TABLE players(user_id bigint,user_rank int,user_name text,favorite_unit_id int,is_favorite_unit_promotion bool);
            CREATE TEMP TABLE player_rescue_requests(auth_id bigint,native_rescue_code text,rescue_code text,
                requester_user_id bigint,npc_user_id bigint,target_event_id int,target_battle_category int,
                target_battle_id int,target_battle_level int,public_type int,rescue_battle_type int,status int,
                accepted_user_id bigint,result_json jsonb,reward_committed bool,updated_at timestamptz,
                requester_snapshot jsonb,created_at timestamptz);
            CREATE TEMP TABLE npc_rescue_commissions(request_auth_id bigint,expires_at timestamptz,lease_expires_at timestamptz);
            INSERT INTO players VALUES(549,1,'deadline-test',0,false);
            INSERT INTO player_rescue_requests VALUES(1234567890123,NULL,'ABCDEF',@owner,1900000001,661,3,107,60,1,2,@status,
                NULL,NULL,false,CURRENT_TIMESTAMP,'{}',CURRENT_TIMESTAMP-INTERVAL '1 hour');
            INSERT INTO npc_rescue_commissions VALUES(1234567890123,CURRENT_TIMESTAMP+INTERVAL '2 hours',@lease);
            """;
        await using (var command = new NpgsqlCommand(setup, connection, transaction))
        {
            command.Parameters.AddWithValue("owner", NpgsqlTypes.NpgsqlDbType.Bigint, human ? 549L : DBNull.Value);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("lease", NpgsqlTypes.NpgsqlDbType.TimestampTz,
                lease ? DateTimeOffset.UtcNow.AddMinutes(20) : DBNull.Value);
            await command.ExecuteNonQueryAsync();
        }
        var type = typeof(RescueFlowService);
        var one = type.GetMethod("ReadRequestAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var many = type.GetMethod("ReadRequestsAsync", BindingFlags.NonPublic | BindingFlags.Static)!;
        var row = await (Task<JsonObject?>)one.Invoke(null,
            [connection, transaction, 1234567890123L, CancellationToken.None])!;
        var rows = await (Task<Dictionary<long, JsonObject>>)many.Invoke(null,
            [connection, transaction, new long[] { 1234567890123L }, CancellationToken.None, DateTimeOffset.UtcNow])!;
        Assert.NotNull(row);
        Assert.Equal(row.ToJsonString(), rows[1234567890123L].ToJsonString());
        Assert.Equal("1234567890123", row["auth_id"]!.ToString());
        Assert.Equal(human ? "deadline-test" : "【NPC】", row["user_name"]!.ToString());
        var expectedSql = human ?
            "SELECT EXTRACT(EPOCH FROM created_at+INTERVAL '24 hours')::bigint FROM player_rescue_requests" :
            status is 1 or 2 or 4 ?
                "SELECT EXTRACT(EPOCH FROM COALESCE(lease_expires_at,expires_at))::bigint FROM npc_rescue_commissions" :
                "SELECT EXTRACT(EPOCH FROM expires_at)::bigint FROM npc_rescue_commissions";
        await using var expected = new NpgsqlCommand(expectedSql, connection, transaction);
        var expectedDeadline = Convert.ToInt64(await expected.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        var actualDeadline = long.Parse(row["expires_at"]!.ToString(), CultureInfo.InvariantCulture);
        Assert.InRange(actualDeadline - expectedDeadline, -1, 0);
        var server = long.Parse(row["server_time"]!.ToString(), CultureInfo.InvariantCulture);
        Assert.InRange(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - server, 0, 5);
        Assert.NotNull(row["updated_time"]);
        Assert.Equal(status.ToString(CultureInfo.InvariantCulture), row["database_status"]!.ToString());
        await transaction.RollbackAsync();
    }
}
