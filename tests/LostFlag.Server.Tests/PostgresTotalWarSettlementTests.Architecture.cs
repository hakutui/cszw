using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RankingWithoutPhaseNeverLocksPlayerOrInitializesGlobalScore(bool existingGlobal)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: new PhaseClock(now));
        var player = await SeedPlayerAsync(scope, 61981);
        if (existingGlobal)
            await scope.ExecuteAsync("INSERT INTO specialized_totalwar_global_status(totalwar_id,alliance_score,event_phase,updated_at) VALUES(5,0,1,NOW());", player.UserId);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var locked = new NpgsqlCommand("""
            UPDATE players SET user_name=user_name WHERE user_id=@user;
            UPDATE specialized_totalwar_global_status SET updated_at=NOW() WHERE totalwar_id=5;
            """, connection, transaction);
        locked.Parameters.AddWithValue("user", player.UserId);
        await locked.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var response = await fixture.Flow.ExecuteAsync(player, "totalwar_high_score_ranking_list",
            new JsonObject { ["totalwar_id"] = 5, ["rank_top"] = 1, ["rank_bottom"] = 10 }, null, now, timeout.Token);
        Assert.NotNull(response["ranking_user_infos"]);
        Assert.Equal(existingGlobal ? 1 : 0, await scope.ScalarAsync("SELECT count(*) FROM specialized_totalwar_global_status;", player.UserId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentGlobalScoreAddsAreAtomicAndOverflowRollsBackTheLosingCommit(bool nearLimit)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PhaseClock(DateTimeOffset.UtcNow);
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: clock, withJackpot: true);
        var first = await SeedPlayerAsync(scope, 61982);
        var second = await SeedPlayerAsync(scope, 61983);
        foreach (var player in new[] { first, second })
            await FinishStageAsync(fixture.Flow, player, 42, 101, clock.Now);
        var initial = nearLimit ? "999999999999999999999999999999999950" : "0";
        await scope.ExecuteAsync($"UPDATE specialized_totalwar_global_status SET alliance_score={initial} WHERE totalwar_id=5;", first.UserId);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("UPDATE specialized_totalwar_global_status SET updated_at=updated_at WHERE totalwar_id=5;", connection, transaction))
            await hold.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        var commits = new[] { first, second }.Select(player => Record.ExceptionAsync(async () =>
            await fixture.Flow.ExecuteAsync(player, "totalwar_commit_score", CommitBody(), "architecture-commit", clock.Now, timeout.Token))).ToArray();
        try { await ArchitecturePostgresWait.ForBlockedAsync(scope.ConnectionString, connection.ProcessID, 2); }
        finally { await transaction.CommitAsync(); }
        var errors = await Task.WhenAll(commits);
        Assert.Equal(nearLimit ? 1 : 2, errors.Count(error => error is null));
        if (nearLimit) Assert.Equal("totalwar_score_overflow", Assert.IsType<ProtocolException>(Assert.Single(errors.Where(error => error is not null))).Code);
        Assert.Equal(nearLimit ? 1 : 2, await scope.ScalarAsync("SELECT count(*) FROM player_operations WHERE route='specialized/totalwar_commit_score' AND state='completed';", first.UserId));
        Assert.Equal(nearLimit ? 1 : 2, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", first.UserId));
        Assert.Equal(nearLimit ? 42 : 84, await scope.ScalarAsync("SELECT sum(total_score_12_1) FROM player_totalwar_statuses WHERE totalwar_id=5;", first.UserId));
        await using var check = new NpgsqlCommand("SELECT alliance_score::text FROM specialized_totalwar_global_status WHERE totalwar_id=5;", connection);
        Assert.Equal(nearLimit ? "999999999999999999999999999999999992" : "84", await check.ExecuteScalarAsync());
    }
}
