using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresHomeActivityNotificationTests
{
    [Fact]
    public async Task PublishedRuinBadgeUsesRealTimeFrozenCapsAndClearsAfterClaimOrStop()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var user = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,started_at,
              completed_at,result_type,start_request,start_response,snapshot,finish_response)
            VALUES('11111111-1111-1111-1111-111111111111',@user_id,'test',101,1,'test','2026-10-01Z',
              '2026-10-01Z',1,'{}','{}','{}','{}');
            INSERT INTO player_ruin_explorations(user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,
              revision,started_at,end_at,reward_at,stopped_at,deck_json,reward_json)
            SELECT @user_id,id,gen_random_uuid(),'11111111-1111-1111-1111-111111111111',1,1,'test',
              '2026-10-01Z',CASE WHEN id=102 THEN '2026-10-10Z'::timestamptz ELSE '2050-01-01Z'::timestamptz END,
              CASE WHEN id=104 THEN '2026-10-16Z'::timestamptz ELSE '2026-10-09Z'::timestamptz END,
              CASE WHEN id=103 THEN '2026-10-10Z'::timestamptz ELSE NULL END,'{}','{"MaxStack":3}'
            FROM generate_series(101,104) id;
            """, user.Id);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:LostFlag"] = scope.ConnectionString,
            ["GameplayPublication:EnforceWindow"] = "true",
            ["GameplayPublication:EnableRuin"] = "true"
        }).Build();
        var clock = new FixedClock();
        var service = new HomeActivityNotificationService(configuration, clock);
        var body = new JsonObject
        {
            ["notifications"] = new JsonArray(new JsonObject { ["type"] = "20", ["data"] = new JsonArray() })
        };
        var oldEventTime = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
        await service.AppendAsync(user.Id, oldEventTime, body, CancellationToken.None);
        var notifications = body["notifications"]!.AsArray();
        Assert.Single(notifications, row => row!["type"]!.ToString() == "20");
        var ruins = notifications.Single(row => row!["type"]!.ToString() == "80")!["data"]!.AsArray();
        Assert.Equal(new[] { "101", "102", "104" }, ruins.Select(row => row!["category"]!.ToString()));
        Assert.Equal(new[] { "3", "2", "0" }, ruins.Select(row => row!["count"]!.ToString()));

        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var claim = new NpgsqlCommand("UPDATE player_ruin_explorations SET reward_at=LEAST(end_at,@now) WHERE user_id=@user;", connection);
        claim.Parameters.AddWithValue("now", clock.GetUtcNow());
        claim.Parameters.AddWithValue("user", user.Id);
        await claim.ExecuteNonQueryAsync();
        await service.AppendAsync(user.Id, oldEventTime, body, CancellationToken.None);
        Assert.All(body["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "80")!["data"]!.AsArray(),
            row => Assert.Equal("0", row!["count"]!.ToString()));
        await scope.ExecuteAsync("UPDATE player_ruin_explorations SET stopped_at='2026-10-15Z' WHERE user_id=@user_id;", user.Id);
        await service.AppendAsync(user.Id, oldEventTime, body, CancellationToken.None);
        Assert.Equal("0", Assert.Single(body["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "80")!["data"]!.AsArray())!["count"]!.ToString());
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 15, 0, 0, 0, TimeSpan.Zero);
    }
}
