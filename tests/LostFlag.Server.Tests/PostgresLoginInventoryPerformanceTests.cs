using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using Xunit.Abstractions;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresLoginInventoryPerformanceTests(ITestOutputHelper output)
{
    private static readonly DateTimeOffset Start = new(2026, 10, 6, 13, 9, 24, TimeSpan.Zero);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleLedgerPassMatchesOriginalWindowsSourcesAndAssetCollisions(bool monthly)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT @user_id,'login-equivalence-'||n,
                CASE n%3 WHEN 0 THEN 'specialized-event' WHEN 1 THEN 'specialized-mission' ELSE 'other' END,
                1,CASE (n/3)%3 WHEN 0 THEN 1031 WHEN 1 THEN 1032 ELSE 1040 END,
                (ARRAY[0,16,20,24,28,91])[1+(n/9)%6],
                CASE WHEN n%11=0 THEN -7 ELSE 3 END,
                TIMESTAMPTZ '2026-10-06 13:09:24Z' +
                    (ARRAY[INTERVAL '-1 microsecond',INTERVAL '0',INTERVAL '1 month',
                           INTERVAL '2 months',INTERVAL '3 months'])[1+(n/54)%5]
            FROM generate_series(0,809) n;
            """, session.Id);
        if(monthly) await scope.ExecuteAsync("""
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT @user_id,'login-scale-'||n,'specialized-event',1,1031,16,3,
                TIMESTAMPTZ '2026-10-07 13:09:24Z' FROM generate_series(1,200000) n;
            ANALYZE player_asset_ledger;
            """,session.Id);
        var options = new GameplayPublicationOptions { StartsAtUtc=Start, EndsAtUtc=Start.AddMonths(1),
            EnableRaidMonthlyCalendar=monthly, RaidSequenceStartAtUtc=Start };
        var tw = new GameplayPublicationOptions { StartsAtUtc=Start.AddDays(1), EndsAtUtc=Start.AddMonths(2) };
        int[] periods = [1, 2, 3];
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        var expected = new Dictionary<int, BigInteger>();
        await using (var cmd = new NpgsqlCommand("""
            SELECT asset_id,SUM(delta)::text FROM player_asset_ledger WHERE user_id=@user AND delta>0
                AND (source_kind='specialized-event' OR source_kind='specialized-mission' AND assortment_type=1032)
                AND assortment_type IN(1031,1032)
                AND ((assortment_type=1031 AND created_at>=@start AND created_at<@end)
                    OR (assortment_type=1032 AND created_at>=@tw_start AND created_at<@tw_end)) GROUP BY asset_id;
            """, c))
        {
            cmd.Parameters.AddWithValue("user",session.Id);
            cmd.Parameters.AddWithValue("start",options.StartsAtUtc); cmd.Parameters.AddWithValue("end",options.EndsAtUtc);
            cmd.Parameters.AddWithValue("tw_start",tw.StartsAtUtc); cmd.Parameters.AddWithValue("tw_end",tw.EndsAtUtc);
            await using var reader=await cmd.ExecuteReaderAsync();
            while(await reader.ReadAsync()) expected[(int)reader.GetInt64(0)]=BigInteger.Parse(reader.GetString(1),CultureInfo.InvariantCulture);
        }
        if(monthly) foreach(var id in periods)
        {
            var w=options.ForRaidPeriod(id); var group=RaidCalendar.EventGroups[id-1];
            await using var cmd=new NpgsqlCommand("SELECT COALESCE(SUM(delta),0)::text FROM player_asset_ledger WHERE user_id=@user AND assortment_type=1031 AND asset_id=@group AND delta>0 AND source_kind='specialized-event' AND created_at>=@start AND created_at<@end",c);
            cmd.Parameters.AddWithValue("user",session.Id); cmd.Parameters.AddWithValue("group",group);
            cmd.Parameters.AddWithValue("start",w.StartsAtUtc); cmd.Parameters.AddWithValue("end",w.EndsAtUtc);
            expected[group]=BigInteger.Parse((string)(await cmd.ExecuteScalarAsync())!,CultureInfo.InvariantCulture);
        }
        await using var rescue=new NpgsqlCommand("SELECT COALESCE(SUM(delta),0)::text FROM player_asset_ledger WHERE user_id=@user AND assortment_type=1040 AND asset_id=0 AND delta>0",c);
        rescue.Parameters.AddWithValue("user",session.Id);
        var expectedRescue=BigInteger.Parse((string)(await rescue.ExecuteScalarAsync())!,CultureInfo.InvariantCulture);
        var timer=Stopwatch.StartNew();
        var actual=await SpecializedGameplayMissionService.ReadContributionProgressAsync(c,null,session.Id,options,tw,periods,CancellationToken.None);
        output.WriteLine($"monthly={monthly} ledger_rows={(monthly?200810:810)} single_pass_ms={timer.ElapsedMilliseconds}");
        Assert.Equal(expected.OrderBy(x=>x.Key),actual.Contribution.OrderBy(x=>x.Key));
        Assert.Equal(expectedRescue,actual.RescueEarned);
        var absent=await SpecializedGameplayMissionService.ReadContributionProgressAsync(c,null,long.MaxValue,options,tw,[],CancellationToken.None);
        Assert.Empty(absent.Contribution); Assert.Equal(BigInteger.Zero,absent.RescueEarned);
    }

    [Fact]
    public async Task MissionLedgerAggregatesUsePlayerScopedCoveringIndex()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var target = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var noise = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT @user_id,'mission-index-noise-'||n,'specialized-mission',1,10000,0,1,
                TIMESTAMPTZ '2026-10-06 13:09:24Z' FROM generate_series(1,100000) n;
            ANALYZE player_asset_ledger;
            """, noise.Id);
        await scope.ExecuteAsync("""
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            VALUES(@user_id,'mission-index-target','specialized-mission',1,10000,0,10,TIMESTAMPTZ '2026-10-06 13:09:24Z');
            """, target.Id);

        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            EXPLAIN (ANALYZE,BUFFERS,TIMING OFF,FORMAT TEXT)
            SELECT COALESCE(SUM(delta),0)::bigint FROM player_asset_ledger
            WHERE user_id=@user AND assortment_type=10000 AND delta>0;
            """, connection);
        command.Parameters.AddWithValue("user", target.Id);
        var plan = new List<string>();
        await using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) plan.Add(reader.GetString(0));
        var planText = string.Join('\n', plan);
        output.WriteLine(planText);
        Assert.Contains("Index Only Scan using ix_player_asset_ledger_mission_progress", planText, StringComparison.Ordinal);

        await using var sum = new NpgsqlCommand("""
            SELECT COALESCE(SUM(delta),0)::bigint FROM player_asset_ledger
            WHERE user_id=@user AND assortment_type=10000 AND delta>0;
            """, connection);
        sum.Parameters.AddWithValue("user", target.Id);
        Assert.Equal(10L, (long)(await sum.ExecuteScalarAsync())!);
    }

    [Theory]
    [InlineData("/api", 29392)]
    [InlineData("/api0000", 29392)]
    [InlineData("/api", 1000)]
    [InlineData("/api", 3000)]
    public async Task FullAndEmptyInventoryLoginKeepsEveryInstanceAndItsAttributes(string prefix, int count)
    {
        await using var scope=await MercenarySupportTestScope.CreateAsync();
        using var factory=scope.Factory(builder=>
        {
            builder.UseSetting("GameplayPublication:EnableRaid","true");
            builder.UseSetting("GameplayPublication:RaidId","1");
            builder.UseSetting("GameplayPublication:EnforceWindow","true");
            builder.UseSetting("GameplayPublication:StartsAtUtc",Start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc",Start.AddMonths(1).ToString("O"));
            builder.ConfigureServices(s=>{s.RemoveAll<TimeProvider>();s.AddSingleton<TimeProvider>(new LoginClock());});
        });
        using var client=factory.CreateClient();
        var protocol=new ProtocolTestClient(client);
        var session=await MercenarySupportTestScope.LoginAsync(protocol,prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_pieces(user_id,raid_id,status,is_locked,is_in_kaleidoscope,raid_piece_element_id,rarity,cost,raid_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
            SELECT @user_id,1,1,n%7=0,false,205,1+n%5,3,100101,120*(1+n%5),360*(1+n%5),1+n%5,NOW(),NOW() FROM generate_series(1,29392) n;
            INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) SELECT @user_id,11001,NOW(),NOW() FROM generate_series(1,2351);
            """,session.Id);
        if(count<29392) await scope.ExecuteAsync($"DELETE FROM player_raid_pieces WHERE user_id=@user_id AND auth_id NOT IN (SELECT auth_id FROM player_raid_pieces WHERE user_id=@user_id ORDER BY auth_id LIMIT {count});",session.Id);
        JsonArray? first=null;
        foreach(var route in new[]{"user/preload","user/home"})
        {
            var (body,ms)=await Read(route); var pieces=body["user_raid_pieces"]!.AsArray();
            Assert.Equal(count,pieces.Count); Assert.Equal(count,pieces.Select(p=>p!["auth_id"]!.ToString()).Distinct().Count());
            for(var i=0;i<pieces.Count;i++)
            {
                var n=i+1;var p=pieces[i]!;Assert.Equal("1",p["raid_id"]!.ToString());
                Assert.Equal((1+n%5).ToString(),p["rarity"]!.ToString());
                Assert.Equal((n%7==0?"1":"0"),p["is_locked"]!.ToString());
                Assert.Equal("0",p["is_in_kaleidoscope"]!.ToString());
                Assert.Equal("205",p["raid_piece_element_id"]!.ToString());
                Assert.Equal((120*(1+n%5)).ToString(),p["effect_size"]!.ToString());
                Assert.Equal((360*(1+n%5)).ToString(),p["effect_value"]!.ToString());
            }
            if(first is null)first=(JsonArray)pieces.DeepClone();else Assert.True(JsonNode.DeepEquals(first,pieces));
            output.WriteLine($"{prefix}/{route}: full={count} elapsed_ms={ms} json_chars={body.ToJsonString().Length}");
        }
        // Synthetic inventory in a disposable schema only; never player data.
        await using(var c=new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync(); await using var tx=await c.BeginTransactionAsync();
            await using(var cmd=new NpgsqlCommand("DELETE FROM player_raid_pieces WHERE user_id=@user",c,tx))
            {cmd.Parameters.AddWithValue("user",session.Id);Assert.Equal(count,await cmd.ExecuteNonQueryAsync());}
            await tx.CommitAsync();
        }
        foreach(var route in new[]{"user/preload","user/home"})
        {var(body,ms)=await Read(route);Assert.Empty(body["user_raid_pieces"]!.AsArray());output.WriteLine($"{prefix}/{route}: empty elapsed_ms={ms} json_chars={body.ToJsonString().Length}");}
        Assert.Equal(2351,await scope.ScalarAsync("SELECT count(*) FROM player_equipments WHERE user_id=@user_id",session.Id));
        async Task<(JsonObject,long)> Read(string route)
        {
            var sw=Stopwatch.StartNew();var r=await protocol.PostEncryptedAsync($"{prefix}/{route}",session.Key,new(),session.UserId,session.Token,session.SessionId);
            Assert.Equal(HttpStatusCode.OK,r.StatusCode);var body=protocol.DecryptResponseBody(r,session.Key);return(body,sw.ElapsedMilliseconds);
        }
    }
    private sealed class LoginClock:TimeProvider { public override DateTimeOffset GetUtcNow()=>Start.AddDays(2); }
}
