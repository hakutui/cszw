using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresTotalWarJackpotTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 8, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task OrdinaryRequestSharesPeriodLockWhileDrawWaitsForItsCommit()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = Start };
        using var factory = scope.Factory(b => Configure(b, clock));
        using var client = factory.CreateClient();
        var player = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var lottery = factory.Services.GetRequiredService<TotalWarJackpotService>();
        await Qualify(scope, lottery, player.Id, Start);
        await SetScore(scope, 100);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock_shared(195195,2);", connection, transaction))
            await hold.ExecuteNonQueryAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var committed = false;
        try
        {
            await using var requestConnection = new NpgsqlConnection(scope.ConnectionString);
            await requestConnection.OpenAsync();
            await using (var requestTransaction = await requestConnection.BeginTransactionAsync())
            {
                await lottery.InfoAsync(requestConnection, requestTransaction, player.Id, 2, 100, Start, timeout.Token)
                    .WaitAsync(TimeSpan.FromSeconds(3));
                await requestTransaction.CommitAsync();
            }
            clock.Now = Start.AddHours(6);
            var draw = lottery.ProcessDueAsync(clock.Now, timeout.Token);
            await ArchitecturePostgresWait.ForBlockedAsync(scope.ConnectionString, connection.ProcessID);
            Assert.False(draw.IsCompleted);
            await transaction.CommitAsync();
            committed = true;
            await draw;
        }
        finally { if (!committed) await transaction.RollbackAsync(); }
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots WHERE result_type=10;", player.Id));
    }

    [Theory]
    [InlineData("2026-11-08T05:59:59Z", "2026-11-08T06:00:00Z")]
    [InlineData("2026-11-08T06:00:00Z", "2026-11-09T06:00:00Z")]
    [InlineData("2026-12-31T18:00:00Z", "2027-01-01T06:00:00Z")]
    public void CutoffUsesBeijingAndExcludesTheExactDrawInstant(string value, string next) =>
        Assert.Equal(DateTimeOffset.Parse(next), TotalWarJackpotService.NextDraw(DateTimeOffset.Parse(value)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConcurrentDrawAndDeliveryFreezeExactlyOneDailyPrizeAndClaimOnce(bool allFriends)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = Start };
        using var factory = scope.Factory(b => Configure(b, clock));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var players = new List<SupportTestSession>();
        for (var i = 0; i < 3; i++) players.Add(await MercenarySupportTestScope.LoginAsync(protocol, "/api"));
        var lottery = factory.Services.GetRequiredService<TotalWarJackpotService>();
        foreach (var player in players) await Qualify(scope, lottery, player.Id, clock.Now);
        if (allFriends)
            for (var i = 0; i < players.Count; i++)
                for (var j = i + 1; j < players.Count; j++)
                    await scope.ExecuteAsync($"""
                        INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision)
                        VALUES({Math.Min(players[i].Id, players[j].Id)},{Math.Max(players[i].Id, players[j].Id)},true,'friend-relationships-local/v1');
                        """, players[0].Id);
        await SetScore(scope, 100);
        clock.Now = Start.AddHours(6);
        await Task.WhenAll(lottery.ProcessDueAsync(clock.Now, default), lottery.ProcessDueAsync(clock.Now, default));
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_draws WHERE step IS NOT NULL;", players[0].Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots WHERE result_type=10;", players[0].Id));
        Assert.Equal(2, await scope.ScalarAsync($"SELECT count(*) FROM player_totalwar_jackpots WHERE result_type={(allFriends ? 20 : 30)};", players[0].Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", players[0].Id));
        // Friendship and configured rewards changing later cannot change frozen results.
        await scope.ExecuteAsync("DELETE FROM friend_relationships;", players[0].Id);
        foreach (var player in players)
            await Task.WhenAll(lottery.DeliverAsync(player.Id, clock.Now, default), lottery.DeliverAsync(player.Id, clock.Now, default));
        Assert.Equal(3, await scope.ScalarAsync("SELECT count(*) FROM player_present_inbox WHERE source_kind='totalwar_jackpot';", players[0].Id));
        var inbox = factory.Services.GetRequiredService<IPresentboxStore>();
        foreach (var player in players)
        {
            var page = await inbox.ListAsync(player.Id, 0, false, $"jackpot-{player.Id}", clock.Now, default);
            var gift = Assert.Single(page.Items, g => g.SourceKind == "totalwar_jackpot");
            var command = new PresentboxReceiveCommand(player.Id, [gift.SlotId], gift.PostedAtUtc, clock.Now,
                "jackpot-claim", "jackpot-claim");
            Assert.Equal(PresentboxReceiveStatus.Completed, (await inbox.ReceiveAsync(command, default)).Status);
            Assert.Equal(PresentboxReceiveStatus.Replayed, (await inbox.ReceiveAsync(command, default)).Status);
        }
        Assert.Equal(3, await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE source_kind='presentbox' AND source_id IN (SELECT slot_id FROM player_present_inbox WHERE source_kind='totalwar_jackpot');", players[0].Id));
        Assert.Equal(allFriends ? 3600 : 3000, await scope.ScalarAsync("SELECT COALESCE(sum(amount),0) FROM player_present_inbox WHERE source_kind='totalwar_jackpot' AND assortment_type=1002;", players[0].Id));
    }

    [Fact]
    public async Task MissingScoreCarriesQualificationAndLateParticipationBelongsToTheNextDraw()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = Start };
        using var factory = scope.Factory(b => Configure(b, clock));
        using var client = factory.CreateClient();
        var player = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var lottery = factory.Services.GetRequiredService<TotalWarJackpotService>();
        await SetScore(scope, 99);
        await Qualify(scope, lottery, player.Id, Start);
        clock.Now = Start.AddHours(6);
        await lottery.ProcessDueAsync(clock.Now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
        await Qualify(scope, lottery, player.Id, clock.Now); // Exactly at cutoff: tomorrow.
        Assert.Equal(2, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
        await SetScore(scope, 200);
        clock.Now = Start.AddDays(1).AddHours(6);
        await lottery.ProcessDueAsync(clock.Now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
        // No renewed qualification: surplus score cannot award a second daily prize.
        clock.Now = clock.Now.AddDays(1);
        await lottery.ProcessDueAsync(clock.Now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
    }

    [Fact]
    public async Task DelayedSettlementKeepsFutureQualificationsAndExcludesLaterScores()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = Start };
        using var factory = scope.Factory(b => Configure(b, clock));
        using var client = factory.CreateClient();
        var player = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var lottery = factory.Services.GetRequiredService<TotalWarJackpotService>();
        await SetScore(scope, 200);
        await Qualify(scope, lottery, player.Id, Start);
        await Qualify(scope, lottery, player.Id, Start.AddHours(7));
        await scope.ExecuteAsync($"""
            INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,commit_count,single_score,committed_at)
            VALUES(@user_id,'late-score',2,1,100,'{Start.AddHours(7):O}');
            """, player.Id);
        clock.Now = Start.AddDays(1).AddHours(7);
        await lottery.ProcessDueAsync(clock.Now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
        await lottery.ProcessDueAsync(clock.Now, default);
        Assert.Equal(2, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
    }

    [Fact]
    public async Task FinalDrawCatchesUpAfterExchangeEndAndLateDeliveryKeepsOriginalExpiry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = Start };
        using var factory = scope.Factory(b => Configure(b, clock));
        using var client = factory.CreateClient();
        var player = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var lottery = factory.Services.GetRequiredService<TotalWarJackpotService>();
        // Move the fixture clock to the final daily draw before combat ends.
        await SetScore(scope, 100);
        await Qualify(scope, lottery, player.Id, Start.AddMonths(1).AddTicks(-1));
        await scope.ExecuteAsync($"UPDATE totalwar_jackpot_periods SET next_draw_at='{Start.AddMonths(1).AddHours(6):O}';", player.Id);
        clock.Now = Start.AddMonths(1).AddDays(15);
        await lottery.ProcessDueAsync(clock.Now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
        await Qualify(scope, lottery, player.Id, clock.Now);
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
        await lottery.ProcessDueAsync(clock.Now.AddDays(1), default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_jackpots;", player.Id));
        await lottery.DeliverAsync(player.Id, clock.Now, default);
        await lottery.DeliverAsync(player.Id, clock.Now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_present_inbox WHERE source_kind='totalwar_jackpot' AND state='expired' AND loss_reason='expired' AND expires_at=posted_at+INTERVAL '7 days';", player.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT count(*) FROM player_present_loss_notices WHERE user_id=@user_id AND reason='expired';", player.Id));
    }

    [Fact]
    public async Task FailedQualificationTransactionLeavesNoEligibilityOrPeriod()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock { Now = Start };
        using var factory = scope.Factory(b => Configure(b, clock));
        using var client = factory.CreateClient();
        var player = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var lottery = factory.Services.GetRequiredService<TotalWarJackpotService>();
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using (var t = await c.BeginTransactionAsync())
        {
            await lottery.QualifyAsync(c, t, player.Id, 2, Start, default);
            await t.RollbackAsync();
        }
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_qualifications;", player.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM totalwar_jackpot_periods;", player.Id));
    }

    private static void Configure(IWebHostBuilder b, Clock clock)
    {
        b.UseSetting("GameplayPublication:EnforceWindow", "true");
        b.UseSetting("GameplayPublication:EnableTotalWar", "true");
        b.UseSetting("GameplayPublication:EnableTotalWarMonthlyCalendar", "false");
        b.UseSetting("GameplayPublication:TotalWarId", "2");
        b.UseSetting("GameplayPublication:StartsAtUtc", Start.ToString("O"));
        b.UseSetting("GameplayPublication:EndsAtUtc", Start.AddMonths(1).ToString("O"));
        b.UseSetting("TotalWarJackpot:Enabled", "true");
        b.UseSetting("TotalWarJackpot:WorkerEnabled", "false");
        b.UseSetting("TotalWarJackpot:StartsAtUtc", Start.ToString("O"));
        b.UseSetting("TotalWarJackpot:ScorePerWinner", "100");
        b.UseSetting("TotalWarJackpot:MaxDailyWinners", "1");
        b.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); });
    }

    private static async Task Qualify(MercenarySupportTestScope scope, TotalWarJackpotService lottery,
        long user, DateTimeOffset at)
    {
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        await lottery.QualifyAsync(c, t, user, 2, at, default);
        await t.CommitAsync();
    }

    private static Task SetScore(MercenarySupportTestScope scope, long score) => scope.ExecuteAsync($"""
        INSERT INTO specialized_totalwar_global_status(totalwar_id,alliance_score,event_phase,updated_at)
        VALUES(2,{score},1,NOW()) ON CONFLICT(totalwar_id) DO UPDATE SET alliance_score={score};
        """, 0);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
