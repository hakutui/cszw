using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMissionRescueCounterTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BackfillAndCorrectionsKeepExactCurrencyWindowsSourcesAndNumericSums(bool upgrade, bool monthly)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(upgrade ? 199 : null);
        await scope.ExecuteAsync(Players + """
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT 1,'window:'||row_number() OVER(),kind,1,assortment,asset,amount,at_time
            FROM (VALUES(1031),(1032),(1040)) a(assortment)
            CROSS JOIN (VALUES(0),(16),(20),(24),(999)) b(asset)
            CROSS JOIN (VALUES('specialized-event'),('specialized-mission'),('other')) c(kind)
            CROSS JOIN (VALUES(3::bigint),(-7::bigint)) d(amount)
            CROSS JOIN (VALUES
                ('2026-11-08T00:00:17.123455Z'::timestamptz),('2026-11-08T00:00:17.123456Z'),
                ('2026-11-08T01:00:00Z'),('2026-11-08T01:00:17.123456Z'),('2026-11-08T01:30:00Z'),
                ('2026-11-08T02:23:41.654320Z'),('2026-11-08T02:23:41.654321Z'),
                ('2026-12-08T00:00:17.123455Z'),('2026-12-08T00:00:17.123456Z'),
                ('2027-01-08T00:00:17.123455Z'),('2027-01-08T00:00:17.123456Z')) e(at_time);
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT 1,'large:'||assortment||':'||n,'specialized-event',1,assortment,0,9223372036854775807,'2026-11-08T01:00:00Z'
            FROM generate_series(1,2) n CROSS JOIN (VALUES(1031),(1040)) a(assortment);
            """, 1);
        if (upgrade) await PostgresTestEnvironment.MigrateAsync(Configuration(scope), CancellationToken.None);
        await AssertContributionsAsync(scope, monthly);
        // Two partial boundaries in the same hour must count its rows once.
        var shortWindow = new GameplayPublicationOptions
        {
            StartsAtUtc = DateTimeOffset.Parse("2026-11-08T01:00:17.123456Z"),
            EndsAtUtc = DateTimeOffset.Parse("2026-11-08T01:45:00Z")
        };
        await AssertContributionsAsync(scope, false, shortWindow, shortWindow);
        var aligned = new GameplayPublicationOptions
        {
            StartsAtUtc = DateTimeOffset.Parse("2026-11-08T01:00:00Z"),
            EndsAtUtc = DateTimeOffset.Parse("2026-11-08T02:00:00Z")
        };
        await AssertContributionsAsync(scope, false, aligned, aligned);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            var value = await SpecializedGameplayMissionService.ReadContributionProgressAsync(c, null, 1,
                Options(monthly), TotalWarWindow(), [1, 2], CancellationToken.None);
            Assert.True(value.RescueEarned > long.MaxValue);
            Assert.True(value.Contribution[0] > long.MaxValue);
            var empty = await SpecializedGameplayMissionService.ReadContributionProgressAsync(c, null, long.MaxValue,
                Options(monthly), TotalWarWindow(), [], CancellationToken.None);
            Assert.Empty(empty.Contribution);
            Assert.Equal(BigInteger.Zero, empty.RescueEarned);
        }
        await scope.ExecuteAsync("""
            BEGIN;
            DELETE FROM player_asset_ledger WHERE source_key LIKE 'large:%';
            UPDATE player_asset_ledger SET delta=-delta,created_at=created_at+interval '1 hour' WHERE source_key LIKE 'window:%';
            ROLLBACK;
            """, 1);
        await AssertContributionsAsync(scope, monthly);
        await scope.ExecuteAsync("""
            UPDATE player_asset_ledger SET user_id=2,asset_id=999,created_at='2026-11-08T00:00:17.123456Z'
            WHERE source_key LIKE 'large:%:1';
            UPDATE player_asset_ledger SET delta=-delta,source_kind='specialized-mission',
                assortment_type=CASE WHEN assortment_type=1040 THEN 1032 ELSE 1040 END,asset_id=0,
                created_at=created_at+interval '37 minutes' WHERE source_key LIKE 'window:%';
            DELETE FROM player_asset_ledger WHERE source_key LIKE 'large:%:2';
            """, 1);
        await AssertContributionsAsync(scope, monthly);
        await scope.ExecuteAsync("DELETE FROM player_asset_ledger;", 1);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mission_contribution_hours;", 1));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM mission_rescue_earned_totals;", 1));
        await AssertContributionsAsync(scope, monthly);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RescueProfilesKeepCanceledRequestsCorrectionsLatestDeletionAndEmptyDates(bool upgrade)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(upgrade ? 199 : null);
        await scope.ExecuteAsync(Players + """
            INSERT INTO player_rescue_requests(rescue_code,requester_user_id,target_event_id,target_battle_category,
                target_battle_id,target_battle_level,status,created_at,updated_at)
            SELECT 'counter:'||n,1,17,3,9,1,CASE WHEN n=2 THEN 5 ELSE 1 END,
                '2026-11-08T00:00:00Z'::timestamptz+(4-n)*interval '1 hour','2026-11-09T00:00:00Z'
            FROM generate_series(1,3) n;
            INSERT INTO player_rescue_rewarded_requests(user_id,request_auth_id,target_battle_category,
                target_battle_id,target_battle_level,rewarded_at)
            SELECT 1,auth_id,3,9,1,created_at+interval '1 hour' FROM player_rescue_requests ORDER BY auth_id;
            """, 1);
        if (upgrade) await PostgresTestEnvironment.MigrateAsync(Configuration(scope), CancellationToken.None);
        await AssertProfilesAsync(scope);
        var original = await ProfileAsync(scope, 1);
        Assert.Equal("3", original["requested_count"]!.ToString());
        Assert.Equal("3", original["reward_received_count"]!.ToString());
        await scope.ExecuteAsync("""
            BEGIN;
            DELETE FROM player_rescue_rewarded_requests;
            DELETE FROM player_rescue_requests;
            ROLLBACK;
            """, 1);
        Assert.True(JsonNode.DeepEquals(original, await ProfileAsync(scope, 1)));
        await scope.ExecuteAsync("""
            UPDATE player_rescue_rewarded_requests SET user_id=2,rewarded_at='2026-11-10T00:00:00Z'
            WHERE request_auth_id=(SELECT auth_id FROM player_rescue_requests WHERE rescue_code='counter:1');
            UPDATE player_rescue_requests SET requester_user_id=2,target_event_id=18,
                created_at='2026-11-07T00:00:00Z' WHERE rescue_code='counter:1';
            UPDATE player_rescue_rewarded_requests SET rewarded_at='2026-11-06T00:00:00Z'
            WHERE request_auth_id=(SELECT auth_id FROM player_rescue_requests WHERE rescue_code='counter:2');
            DELETE FROM player_rescue_rewarded_requests
            WHERE request_auth_id=(SELECT auth_id FROM player_rescue_requests WHERE rescue_code='counter:3');
            DELETE FROM player_rescue_requests WHERE rescue_code='counter:3';
            """, 1);
        await AssertProfilesAsync(scope);
        await scope.ExecuteAsync("DELETE FROM player_rescue_rewarded_requests; DELETE FROM player_rescue_requests;", 1);
        await AssertProfilesAsync(scope);
        foreach (var user in new long[] { 1, 2 })
        {
            var empty = await ProfileAsync(scope, user);
            Assert.Equal("0", empty["requested_count"]!.ToString());
            Assert.Equal("0", empty["reward_received_count"]!.ToString());
            Assert.Equal(string.Empty, empty["last_requested_time"]!.ToString());
            Assert.Equal(string.Empty, empty["last_reward_received_time"]!.ToString());
        }
    }

    [Fact]
    public async Task TwentyThousandLedgerRowsOccupyOneHourlyBucketAndOneLifetimeTotal()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        await scope.ExecuteAsync(Players + """
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            SELECT 1,'scale:'||assortment||':'||n,'specialized-event',1,assortment,0,3,'2026-11-08T01:05:00Z'
            FROM generate_series(1,10000) n CROSS JOIN (VALUES(1031),(1040)) a(assortment);
            """, 1);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mission_contribution_hours;", 1));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM mission_rescue_earned_totals;", 1));
        await AssertContributionsAsync(scope, false);
    }

    private static async Task AssertContributionsAsync(MercenarySupportTestScope scope, bool monthly,
        GameplayPublicationOptions? raidWindow = null, GameplayPublicationOptions? totalWarWindow = null)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        var options = raidWindow ?? Options(monthly);
        var tw = totalWarWindow ?? TotalWarWindow();
        int[] groups = monthly ? [16, 20] : [];
        var starts = groups.Select((_, i) => options.ForRaidPeriod(i + 1).StartsAtUtc).ToArray();
        var ends = groups.Select((_, i) => options.ForRaidPeriod(i + 1).EndsAtUtc).ToArray();
        foreach (var user in new long[] { 1, 2 })
        {
            var expected = new Dictionary<int, BigInteger>();
            var rescue = BigInteger.Zero;
            await using (var q = new NpgsqlCommand("""
                WITH raid_windows AS (SELECT * FROM unnest(@groups::int[],@starts::timestamptz[],@ends::timestamptz[])
                    w(group_id,starts_at,ends_at))
                SELECT CASE WHEN l.assortment_type=1040 THEN 1040 ELSE 0 END,l.asset_id,SUM(l.delta)::text
                FROM player_asset_ledger l LEFT JOIN raid_windows w ON l.asset_id=w.group_id
                WHERE l.user_id=@user AND l.delta>0 AND ((l.assortment_type=1040 AND l.asset_id=0)
                    OR (l.assortment_type=1032 AND w.group_id IS NULL AND l.source_kind IN ('specialized-event','specialized-mission')
                        AND l.created_at>=@tw_start AND l.created_at<@tw_end)
                    OR (l.assortment_type=1031 AND l.source_kind='specialized-event' AND (
                        (w.group_id IS NOT NULL AND l.created_at>=w.starts_at AND l.created_at<w.ends_at)
                        OR (w.group_id IS NULL AND l.created_at>=@start AND l.created_at<@end))))
                GROUP BY CASE WHEN l.assortment_type=1040 THEN 1040 ELSE 0 END,l.asset_id;
                """, c))
            {
                q.Parameters.AddWithValue("user", user);
                q.Parameters.AddWithValue("groups", groups);
                q.Parameters.AddWithValue("starts", starts);
                q.Parameters.AddWithValue("ends", ends);
                q.Parameters.AddWithValue("start", options.StartsAtUtc);
                q.Parameters.AddWithValue("end", options.EndsAtUtc);
                q.Parameters.AddWithValue("tw_start", tw.StartsAtUtc);
                q.Parameters.AddWithValue("tw_end", tw.EndsAtUtc);
                await using var r = await q.ExecuteReaderAsync();
                while (await r.ReadAsync())
                    if (r.GetInt32(0) == 1040) rescue = BigInteger.Parse(r.GetString(2), CultureInfo.InvariantCulture);
                    else expected[checked((int)r.GetInt64(1))] = BigInteger.Parse(r.GetString(2), CultureInfo.InvariantCulture);
            }
            foreach (var group in groups) expected.TryAdd(group, BigInteger.Zero);
            var actual = await SpecializedGameplayMissionService.ReadContributionProgressAsync(c, null, user,
                options, tw, [1, 2], CancellationToken.None);
            Assert.Equal(rescue, actual.RescueEarned);
            Assert.Equal(expected.OrderBy(p => p.Key), actual.Contribution.OrderBy(p => p.Key));
        }
    }

    private static async Task AssertProfilesAsync(MercenarySupportTestScope scope)
    {
        foreach (var user in new long[] { 1, 2 })
        {
            var actual = await ProfileAsync(scope, user);
            await using var c = new NpgsqlConnection(scope.ConnectionString);
            await c.OpenAsync();
            await using var q = new NpgsqlCommand("""
                SELECT (SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user),
                    (SELECT MAX(created_at) FROM player_rescue_requests WHERE requester_user_id=@user),
                    (SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user),
                    (SELECT MAX(rewarded_at) FROM player_rescue_rewarded_requests WHERE user_id=@user);
                """, c);
            q.Parameters.AddWithValue("user", user);
            await using var r = await q.ExecuteReaderAsync();
            await r.ReadAsync();
            Assert.Equal(r.GetInt64(0).ToString(CultureInfo.InvariantCulture), actual["requested_count"]!.ToString());
            Assert.Equal(r.IsDBNull(1) ? string.Empty : ProtocolTime.Format(r.GetFieldValue<DateTimeOffset>(1)), actual["last_requested_time"]!.ToString());
            Assert.Equal(r.GetInt64(2).ToString(CultureInfo.InvariantCulture), actual["reward_received_count"]!.ToString());
            Assert.Equal(r.IsDBNull(3) ? string.Empty : ProtocolTime.Format(r.GetFieldValue<DateTimeOffset>(3)), actual["last_reward_received_time"]!.ToString());
        }
    }

    private static async Task<JsonObject> ProfileAsync(MercenarySupportTestScope scope, long user)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        return await RescueFlowService.ReadProfileAsync(c, t, user, CancellationToken.None);
    }

    private static GameplayPublicationOptions Options(bool monthly) => new()
    {
        StartsAtUtc = DateTimeOffset.Parse("2026-11-08T00:00:17.123456Z"),
        EndsAtUtc = DateTimeOffset.Parse("2026-11-08T02:23:41.654321Z"),
        EnableRaidMonthlyCalendar = monthly,
        RaidSequenceStartAtUtc = DateTimeOffset.Parse("2026-11-08T00:00:17.123456Z")
    };

    private static GameplayPublicationOptions TotalWarWindow() => new()
    {
        StartsAtUtc = DateTimeOffset.Parse("2026-11-08T01:00:00Z"),
        EndsAtUtc = DateTimeOffset.Parse("2026-11-08T01:45:00Z")
    };

    private static IConfiguration Configuration(MercenarySupportTestScope scope) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();

    private const string Players = """
        INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
        VALUES(1,'counter-user1','C1','Counter1','key1','token1','session1',true),
            (2,'counter-user2','C2','Counter2','key2','token2','session2',true);
        """;
}
