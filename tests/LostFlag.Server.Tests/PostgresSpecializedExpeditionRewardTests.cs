using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresSpecializedExpeditionRewardTests
{
    [Fact]
    public async Task DrawingKeepsItsSourceThroughDispatchSettlementAndExpiry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 63001;
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
            VALUES(@user_id,'drawing-device','drawing-alias','drawing test','key','token','session',TRUE);
            """, user);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresExpeditionStore(config);
        var now = DateTimeOffset.UtcNow;
        var dispatched = await GrantAsync(scope.ConnectionString, user, "totalwar:reward:test", now);
        var expired = await GrantAsync(scope.ConnectionString, user, "raid:reward:test", now);
        var offers = await store.ListAsync(user, now, CancellationToken.None);
        Assert.Equal("totalwar:reward:test", Assert.Single(offers, r => r.AuthId == dispatched).SourceSpecializedRewardKey);
        Assert.Equal("raid:reward:test", Assert.Single(offers, r => r.AuthId == expired).SourceSpecializedRewardKey);
        var command = new ExpeditionAcceptCommand(user, dispatched, 1, "[]", "drawing-dispatch",
            PermanentExpeditionRewardPolicy.RewardComponentRevision, now.AddSeconds(1));
        var accepted = await store.AcceptAsync(command, CancellationToken.None);
        Assert.NotNull(accepted.State);
        Assert.Equal("totalwar:reward:test", accepted.State!.SourceSpecializedRewardKey);
        var completed = await store.ListAsync(user, now.AddDays(1), CancellationToken.None);
        var running = Assert.Single(completed, r => r.AuthId == dispatched);
        Assert.Equal(ExpeditionLifecycleStatus.Claimable, running.Status);
        Assert.False(running.IsExpired);
        var notice = Assert.Single(completed, r => r.AuthId == expired);
        Assert.Equal(ExpeditionLifecycleStatus.Discarded, notice.Status);
        Assert.True(notice.IsExpired);
        Assert.Equal("raid:reward:test", notice.SourceSpecializedRewardKey);
        await store.CheckExpiredListAsync(user, now.AddDays(1), CancellationToken.None);
        Assert.Equal(0L, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND is_expired;", user));
        var rebuilt = new PostgresExpeditionStore(config);
        var reloaded = await rebuilt.ListAsync(user, now.AddDays(1), CancellationToken.None);
        Assert.Equal("totalwar:reward:test", Assert.Single(reloaded, r => r.AuthId == dispatched).SourceSpecializedRewardKey);
    }

    [Fact]
    public async Task OuterTransactionRollbackLeavesNoDrawingAndAllowsRetry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 63002;
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
            VALUES(@user_id,'rollback-device','rollback-alias','drawing test','key','token','session',TRUE);
            """, user);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await PostgresPlayerAssetLock.AcquireAsync(c, t, user, CancellationToken.None);
            await PostgresExpeditionStore.GrantSpecializedDrawingAsync(c, t, user, 13000001,
                "rollback-reward", 1, DateTimeOffset.UtcNow, CancellationToken.None);
            await t.RollbackAsync();
        }
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id;", user));
        await GrantAsync(scope.ConnectionString, user, "rollback-reward", DateTimeOffset.UtcNow);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id;", user));
    }

    private static async Task<long> GrantAsync(string connectionString, long user, string key, DateTimeOffset now)
    {
        await using var c = new NpgsqlConnection(connectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(c, t, user, CancellationToken.None);
        var auth = await PostgresExpeditionStore.GrantSpecializedDrawingAsync(c, t, user,
            13000001, key, 1, now, CancellationToken.None);
        await t.CommitAsync();
        return auth;
    }
}
