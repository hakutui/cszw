using LostFlag.Server.Storage;
using LostFlag.Server.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresExpeditionCapacityTests
{
    private const long User = 63901;
    private static readonly DateTimeOffset Now = new(2030, 5, 6, 3, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task BattleRewardAtCapacityPreservesDropAndReplayWithoutAnotherGrant(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        await SeedFor(scope, 3000, session.Id, DateTimeOffset.UtcNow);
        var battle = factory.Services.GetRequiredService<PostgresBattleSettlementStore>();
        var now = DateTimeOffset.UtcNow;
        var start = await battle.StartAsync(session.Id, session.SessionId, FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)], "full-drawing-start", now, default,
            dropSnapshotFactory: OrdinaryBattleDropRollServiceTests.CreateAssetAndExpeditionDropSnapshot);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        var ticket = await battle.GetTicketAsync(session.Id, session.SessionId, now, default);
        var first = await battle.FinishAsync(session.Id, session.SessionId, ticket!.TicketId,
            "full-drawing-finish", 1, now.AddSeconds(1), _ => "{}", default);
        Assert.Equal(PersistentBattleFinishStatus.Completed, first.Status);
        await battle.FinishAsync(session.Id, session.SessionId, ticket.TicketId,
            "full-drawing-finish", 1, now.AddSeconds(1), _ => throw new Exception("replay recomputed"), default);
        Assert.Equal(4L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND NOT capacity_overflow", session.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND capacity_overflow AND source_ticket_id IS NOT NULL", session.Id));
        Assert.Equal(3001L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id", session.Id));
    }

    [Fact]
    public async Task ConcurrentGrantsHoldOriginalsAndDiscardDoesNotAutoPromote()
    {
        await using var scope=await Create();
        await Seed(scope,3);
        var ids=await Task.WhenAll(Grant(scope,"concurrent-a"),Grant(scope,"concurrent-b"));
        Assert.Equal(4L,await Count(scope,"status IN(20,30,50) AND NOT capacity_overflow"));
        Assert.Equal(1L,await Count(scope,"capacity_overflow"));
        var reserved=await scope.ScalarAsync("SELECT auth_id FROM player_expeditions WHERE user_id=@user_id AND capacity_overflow",User);
        Assert.Contains(reserved,ids);
        var before=await Snapshot(scope,reserved);
        var store=Store(scope);
        var error=await Assert.ThrowsAsync<ExpeditionStateException>(()=>store.AcceptAsync(
            new(User,reserved,1,"[]","hidden",PermanentExpeditionRewardPolicy.RewardComponentRevision,Now),default));
        Assert.Equal("expedition_not_found",error.Code);
        var discard=new ExpeditionDiscardCommand(User,1100000001,false,Now,"free-slot",_=>"{}");
        await store.DiscardAsync(discard,default);await store.DiscardAsync(discard,default);
        Assert.Equal(1L,await Count(scope,"capacity_overflow"));
        Assert.Equal(before,await Snapshot(scope,reserved));
        Assert.DoesNotContain(await store.ListAsync(User,Now,default),x=>x.AuthId==reserved);
    }

    [Fact]
    public async Task HistoricalOverflowKeepsRunningTripsAndAllOriginalFields()
    {
        await using var scope = await Create(184);
        await Seed(scope, 3100);
        await scope.ExecuteAsync("UPDATE player_expeditions SET status=30,deck_id=1,accept_fingerprint='old-run' " +
            "WHERE user_id=@user_id AND auth_id=1100003100", User);
        var before = await Snapshot(scope);
        await PostgresTestEnvironment.MigrateAsync(Config(scope), default);
        Assert.Equal(4L, await Count(scope, "status IN (20,30,50) AND NOT capacity_overflow"));
        Assert.Equal(3096L, await Count(scope, "capacity_overflow"));
        Assert.Equal(0L, await Count(scope, "capacity_overflow AND status<>20"));
        Assert.Equal(before, await Snapshot(scope));
        Assert.Equal(1L,await Count(scope,"status=30 AND NOT capacity_overflow"));
    }

    [Fact]
    public async Task ThousandsOfExpiredNoticesAreBoundedAndAcknowledgedTogether()
    {
        await using var scope = await Create();
        await Seed(scope, 8677);
        var store = Store(scope);
        Assert.Equal(4, (await store.ListAsync(User, Now, default)).Count);
        var expired = await store.ListAsync(User, Now.AddDays(1), default);
        Assert.Equal(4, expired.Count);
        Assert.All(expired, r => Assert.True(r.IsExpired));
        Assert.Equal(4L, await Count(scope, "status=40 AND is_expired"));
        Assert.Equal(8673L, await Count(scope, "capacity_overflow"));
        var acknowledged = await store.CheckExpiredListAsync(User, Now.AddDays(1), default);
        Assert.Equal(4, acknowledged.Count);
        Assert.All(acknowledged, r => Assert.False(r.IsExpired));
        Assert.Equal(0L, await Count(scope, "is_expired"));
        Assert.Equal(8677L, await Count(scope, "TRUE"));
        Assert.Equal(acknowledged, await Store(scope).ListAsync(User, Now.AddDays(1), default));
        Assert.Equal(0L, await Count(scope, "order_available_at <> TIMESTAMPTZ '2030-05-07 03:00:00+00'"));
    }

    [Fact]
    public async Task ReservedGrantRollsBackWithItsOuterRewardTransaction()
    {
        await using var scope = await Create();
        await Seed(scope, 3000);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await PostgresPlayerAssetLock.AcquireAsync(c, t, User, default);
            await PostgresExpeditionStore.GrantSpecializedDrawingAsync(c, t, User, 13000001, "rollback-full", 1, Now, default);
            await t.RollbackAsync();
        }
        Assert.Equal(3000L, await Count(scope, "TRUE"));
        await Grant(scope, "rollback-full");
        Assert.Equal(3001L, await Count(scope, "TRUE"));
        Assert.Equal(2997L, await Count(scope, "capacity_overflow"));
    }

    private static IConfiguration Config(MercenarySupportTestScope scope) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
    private static PostgresExpeditionStore Store(MercenarySupportTestScope scope) => new(Config(scope));
    private static async Task<MercenarySupportTestScope> Create(int? version = null)
    {
        var scope = await MercenarySupportTestScope.CreateAsync(version);
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
            VALUES(@user_id,'capacity-device','capacity-alias','capacity','key','token','session',TRUE);
            """, User);
        return scope;
    }
    private static Task Seed(MercenarySupportTestScope scope, int count) => SeedFor(scope, count, User, Now);
    internal static Task SeedFor(MercenarySupportTestScope scope, int count, long user, DateTimeOffset now) => scope.ExecuteAsync($"""
        INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id,
            request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,reduced_time,
            is_expired,deck_json,updated_at,drawing_item_id,source_specialized_reward_key,source_drop_ordinal)
        SELECT @user_id,1100000000+n,md5('capacity-'||n)::uuid,'expedition-request-local/v2',20,n+1,0,
            1,0,0,TIMESTAMPTZ '{now.AddDays(1):O}',TIMESTAMPTZ '{now.AddHours(-1):O}',
            TIMESTAMPTZ '{now.AddHours(3):O}',10800,0,FALSE,'[]',TIMESTAMPTZ '{now.AddHours(-1):O}',
            13000001,'capacity-seed',n FROM generate_series(1,{count}) n;
        """, user);

    internal static async Task SeedFor(string connectionString, int count, long user, DateTimeOffset now)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        await using var q = new NpgsqlCommand("""
            INSERT INTO player_expeditions(user_id,auth_id,run_id,request_revision,status,position,event_id,
                request_id,deck_id,strength,order_available_at,received_at,end_at,duration_seconds,reduced_time,
                is_expired,deck_json,updated_at,drawing_item_id,source_specialized_reward_key,source_drop_ordinal)
            SELECT @user,1100000000+n,md5('capacity-'||n)::uuid,'expedition-request-local/v2',20,n+1,0,
                1,0,0,@deadline,@received,@end,10800,0,FALSE,'[]',@received,
                13000001,'capacity-seed',n FROM generate_series(1,@count) n;
            """, c);
        q.Parameters.AddWithValue("user", user);
        q.Parameters.AddWithValue("count", count);
        q.Parameters.AddWithValue("deadline", now.AddDays(1));
        q.Parameters.AddWithValue("received", now.AddHours(-1));
        q.Parameters.AddWithValue("end", now.AddHours(3));
        await q.ExecuteNonQueryAsync();
    }
    private static Task<long> Count(MercenarySupportTestScope scope, string predicate) => scope.ScalarAsync(
        $"SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND ({predicate})", User);
    private static async Task<long> Grant(MercenarySupportTestScope scope, string key)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(c, t, User, default);
        var auth = await PostgresExpeditionStore.GrantSpecializedDrawingAsync(c, t, User, 13000001, key, 1, Now, default);
        await t.CommitAsync();
        return auth;
    }
    private static async Task<string> Snapshot(MercenarySupportTestScope scope, long? auth = null)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var q = new NpgsqlCommand("SELECT jsonb_agg(to_jsonb(e)-'capacity_overflow' ORDER BY auth_id)::text " +
            "FROM player_expeditions e WHERE user_id=@user AND (@auth=0 OR auth_id=@auth)", c);
        q.Parameters.AddWithValue("user", User);
        q.Parameters.AddWithValue("auth", auth ?? 0L);
        return (string)(await q.ExecuteScalarAsync())!;
    }
}
