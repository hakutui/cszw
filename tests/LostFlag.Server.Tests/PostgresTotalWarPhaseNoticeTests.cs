using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresTotalWarPhaseNoticeTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeConsumesEachAdvancedPhaseOnceWithoutBattleOrEconomicWrites(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var start = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var clock = new TestClock { Now = start };
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        Assert.Equal("0", (await Read("user/preload"))["user_totalwar_status"]!["checked_event_phase"]!.ToString());
        var initial = await Read("user/home");
        Assert.Equal("0", initial["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        Assert.Equal("1", initial["user_totalwar_status"]!["checked_event_phase"]!.ToString());
        await scope.ExecuteAsync("""
            UPDATE player_totalwar_statuses SET totalwar_point=11,total_totalwar_point=21,
                another_point=31,total_another_point=41,total_score_12_1=51 WHERE user_id=@user_id AND totalwar_id=1;
            """, session.Id);

        clock.Now = start.AddDays(7);
        Assert.Equal("1", (await Read("user/preload"))["user_totalwar_status"]!["checked_event_phase"]!.ToString());
        Assert.Equal(1, await Seen());
        var homes = await Task.WhenAll(Read("user/home"), Read("user/home"));
        Assert.Single(homes, h => h["totalwar_info"]!["is_event_phase_updated"]!.ToString() == "1");
        Assert.All(homes, h => Assert.Equal("2", h["user_totalwar_status"]!["checked_event_phase"]!.ToString()));
        Assert.Equal(2, await Seen());
        Assert.Equal("0", (await Read("user/home"))["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.Equal("0", (await Read("user/home"))["totalwar_info"]!["is_event_phase_updated"]!.ToString());

        clock.Now = start.AddDays(14);
        var third = await Read("user/home");
        Assert.Equal("1", third["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        Assert.Equal(3, await Seen());
        Assert.Equal("0", (await Read("user/home"))["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        Assert.Equal("11", third["user_totalwar_status"]!["totalwar_point"]!.ToString());
        Assert.Equal("21", third["user_totalwar_status"]!["total_totalwar_point"]!.ToString());
        Assert.Equal("31", third["user_totalwar_status"]!["another_point"]!.ToString());
        Assert.Equal("41", third["user_totalwar_status"]!["total_another_point"]!.ToString());
        Assert.Equal("51", third["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.ToString());
        foreach (var table in new[] { "player_totalwar_battles", "player_totalwar_stages", "player_totalwar_stage_deck_infos",
                     "player_totalwar_mission_commits", "player_kaleidoscope_assessments" })
            Assert.Equal(0, await scope.ScalarAsync($"SELECT COUNT(*) FROM {table} WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind LIKE 'specialized%';", session.Id));

        Task<long> Seen() => scope.ScalarAsync("SELECT checked_event_phase FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=1;", session.Id);
        async Task<JsonObject> Read(string route)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, new JsonObject(),
                session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
