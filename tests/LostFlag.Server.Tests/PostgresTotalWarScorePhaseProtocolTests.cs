using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresTotalWarScorePhaseProtocolTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ScorePhasesDriveNativeProgressHomeNoticeAndDefaultRanking(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "5");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var home = await Read("user/home");
        Assert.Equal("1", home["totalwar_info"]!["event_phases"]![0]!["event_phase"]!.ToString());
        Assert.Equal("0", home["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=20000000000000000 WHERE totalwar_id=1;", session.Id);
        home = await Read("user/home");
        Assert.Equal("1", home["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        var info = (await Read("totalwar/top", new JsonObject { ["totalwar_id"] = 1 }))["totalwar_info"]!;
        Assert.Equal("2", info["event_phase"]!.ToString());
        Assert.Equal("20000", info["current_event_phase_condition"]!["condition_value"]!["chunk_24_13"]!.ToString());
        Assert.Equal("40000", info["next_event_phase_condition"]!["condition_value"]!["chunk_24_13"]!.ToString());
        Assert.Equal(ProtocolTime.Format(start.AddMonths(1)), info["next_event_phase_condition"]!["condition_time"]!.ToString());
        Assert.Equal("0", (await Read("user/home"))["totalwar_info"]!["is_event_phase_updated"]!.ToString());
        // A ranking without event_phase must follow score progress rather than
        // choosing phase 1 from the first week's calendar.
        var ranking = await Read("totalwar/total_score_ranking_list", new JsonObject
            { ["totalwar_id"] = 1, ["rank_top"] = 1, ["rank_bottom"] = 10, ["is_self_record"] = 0 });
        Assert.NotNull(ranking["total_score_ranking"]);
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=40000000000000000 WHERE totalwar_id=1;", session.Id);
        Assert.Equal("3", (await Read("user/home"))["totalwar_info"]!["event_phases"]![0]!["event_phase"]!.ToString());
        // Previously opened phases and other periods are not reset on rollout.
        await scope.ExecuteAsync("""
            UPDATE specialized_totalwar_global_status SET alliance_score=1,event_phase=3 WHERE totalwar_id=1;
            INSERT INTO specialized_totalwar_global_status(totalwar_id,alliance_score,event_phase,updated_at)
            VALUES(5,0,1,NOW()) ON CONFLICT(totalwar_id) DO UPDATE SET alliance_score=0,event_phase=1;
            """, session.Id);
        Assert.Equal("3", (await Read("totalwar/top", new JsonObject { ["totalwar_id"] = 1 }))["totalwar_info"]!["event_phase"]!.ToString());
        Assert.Equal(1, await scope.ScalarAsync("SELECT event_phase FROM specialized_totalwar_global_status WHERE totalwar_id=5;", session.Id));
        using var futureFactory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "5");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", start.AddMonths(-4).ToString("O"));
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
        });
        using var futureClient = futureFactory.CreateClient();
        protocol = new ProtocolTestClient(futureClient);
        // Future periods publish their own absolute goals and ignore calendar age.
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=40000000000000000 WHERE totalwar_id=5;", session.Id);
        info = (await Read("totalwar/top", new JsonObject { ["totalwar_id"] = 5 }))["totalwar_info"]!;
        Assert.Equal("1", info["event_phase"]!.ToString());
        Assert.Equal("50000", info["next_event_phase_condition"]!["condition_value"]!["chunk_24_13"]!.ToString());
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=50000000000000000 WHERE totalwar_id=5;", session.Id);
        info = (await Read("totalwar/top", new JsonObject { ["totalwar_id"] = 5 }))["totalwar_info"]!;
        Assert.Equal("2", info["event_phase"]!.ToString());
        Assert.Equal("50000", info["current_event_phase_condition"]!["condition_value"]!["chunk_24_13"]!.ToString());
        Assert.Equal("100000", info["next_event_phase_condition"]!["condition_value"]!["chunk_24_13"]!.ToString());
        await Read("totalwar/total_score_ranking_list", new JsonObject
            { ["totalwar_id"] = 5, ["rank_top"] = 1, ["rank_bottom"] = 10, ["is_self_record"] = 0 });
        await scope.ExecuteAsync("UPDATE specialized_totalwar_global_status SET alliance_score=100000000000000000 WHERE totalwar_id=5;", session.Id);
        Assert.Equal("3", (await Read("totalwar/top", new JsonObject { ["totalwar_id"] = 5 }))["totalwar_info"]!["event_phase"]!.ToString());

        async Task<JsonObject> Read(string route, JsonObject? body = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key,
                body ?? new JsonObject(), session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }
}
