using System.Text.Json;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresPermanentExpeditionDropsTests
{
    [Theory]
    [InlineData(0, 2201, 4000101)]
    [InlineData(300, 2501, 22001)]
    [InlineData(310, 2202, 13000001)]
    public async Task RandomDropIsPersistedOnceAndReplaysWithoutReroll(int ticket, int type, long id)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 63123;
        await CreatePlayer(scope, user);
        var calls = 0;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresExpeditionStore(configuration, expeditionDropRandom: _ => { calls++; return ticket; });
        var now = DateTimeOffset.UtcNow;
        var accepted = await store.AcceptAsync(new(user, user, 1, "[]", "accept",
            RewardReleaseCatalog.Revision, now), default);
        var command = new ExpeditionFinishCommand(user, user, "finish", RewardReleaseCatalog.Revision,
            now.AddDays(1), outcome => JsonSerializer.Serialize(new { outcome.ExtraRewards, outcome.Grants }));
        var result = await store.FinishAsync(command, default);
        Assert.False(result.Replayed);
        Assert.Equal(1, calls);
        using var receipt = JsonDocument.Parse(result.ResponseJson);
        var drop = Assert.Single(receipt.RootElement.GetProperty("ExtraRewards").EnumerateArray());
        Assert.Equal(type, drop.GetProperty("AnyType").GetInt32());
        Assert.Equal(id, drop.GetProperty("AnyId").GetInt64());
        Assert.Equal(type == 2202 ? 3 : 4, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", user));
        if (type == 2202)
        {
            Assert.True(drop.GetProperty("GrantedAuthId").GetInt64() > 0);
            Assert.Equal(1L, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND drawing_item_id=13000001;", user));
        }
        else
        {
            Assert.Equal(1L, await scope.ScalarAsync(
                $"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={type} AND asset_id={id};", user));
        }
        var rebuilt = new PostgresExpeditionStore(configuration,
            expeditionDropRandom: _ => throw new Exception("Replay tried to reroll"));
        var replay = await rebuilt.FinishAsync(command with { ResponseFactory = _ => throw new Exception("Replay recomputed") }, default);
        Assert.True(replay.Replayed);
        Assert.Equal(result.ResponseJson, replay.ResponseJson);
    }

    [Fact]
    public async Task FailedReceiptRollsBackDrawingAndLedgerTogether()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 63124;
        await CreatePlayer(scope, user);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var store = new PostgresExpeditionStore(configuration, expeditionDropRandom: _ => 310);
        var now = DateTimeOffset.UtcNow;
        await store.AcceptAsync(new(user, user, 1, "[]", "accept", RewardReleaseCatalog.Revision, now), default);
        var finish = new ExpeditionFinishCommand(user, user, "finish", RewardReleaseCatalog.Revision,
            now.AddDays(1), _ => throw new InvalidOperationException("forced receipt failure"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.FinishAsync(finish, default));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND drawing_item_id IS NOT NULL;", user));
        var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            store.FinishAsync(finish with { ResponseFactory = outcome => JsonSerializer.Serialize(outcome.ExtraRewards) }, default)));
        Assert.Single(results, r => !r.Replayed);
        Assert.Single(results, r => r.Replayed);
        Assert.Equal(results[0].ResponseJson, results[1].ResponseJson);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND drawing_item_id IS NOT NULL;", user));
    }

    private static Task CreatePlayer(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync(
        "INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created) " +
        "VALUES(@user_id,'drop-test-device','drop-test-alias','drops','key','token','session',TRUE);", user);
}
