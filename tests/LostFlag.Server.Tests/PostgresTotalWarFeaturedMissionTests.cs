using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTotalWarFeaturedMissionTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeFeaturedBattlesGrowthAndStoryClaimsRespectWindowIdentityAndReplay(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(new Clock());
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var before = await Ok("mission/list");
        Assert.Equal("0", Mission(before, 707010101)["progress"]!.ToString());
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,promotion_level)
            VALUES(@user_id,16004,4,0),(@user_id,16601,4,15) ON CONFLICT DO NOTHING;
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                deck_json,started_at,updated_at,completed_at,outcome)
            SELECT gen_random_uuid(),@user_id,1,1,1,1,
                '{"deck_id":"1","positions":[{"pos":"1","unit_id":"16004","equipments":[]}]}'::jsonb,
                '2026-10-03T00:00:00Z','2026-10-03T00:01:00Z','2026-10-03T00:01:00Z','finished'
            FROM generate_series(1,10);
            -- Old battles and a different unit must not count toward this event task.
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                deck_json,started_at,updated_at,completed_at,outcome)
            VALUES(gen_random_uuid(),@user_id,1,1,1,1,
                '{"positions":[{"unit_id":"16004"}]}'::jsonb,'2026-09-03','2026-09-03','2026-09-03','finished'),
                (gen_random_uuid(),@user_id,1,1,1,1,
                '{"positions":[{"unit_id":"101"}]}'::jsonb,'2026-10-03','2026-10-03','2026-10-03','finished');
            INSERT INTO story_chapters(chapter_id,title,is_released)
            VALUES(307000,'native first-war story',true) ON CONFLICT DO NOTHING;
            INSERT INTO story_episodes(episode_id,chapter_id,story_data_key,sort_order,title,is_released)
            VALUES(30700012,307000,'30700012',12,'native first-war final episode',true) ON CONFLICT DO NOTHING;
            INSERT INTO story_progress(user_id,episode_id,is_completed,completed_at)
            VALUES(@user_id,30700012,true,'2026-10-19T00:00:00Z');
            """, session.Id);
        var listed = await Ok("mission/list");
        Assert.Equal("10", Mission(listed, 707010101)["progress"]!.ToString());
        Assert.Equal("2", Mission(listed, 707010101)["status"]!.ToString());
        Assert.Equal("4", Mission(listed, 707010110)["progress"]!.ToString());
        Assert.Equal("15", Mission(listed, 707010203)["progress"]!.ToString());
        Assert.Equal("1", Mission(listed, 807010501)["progress"]!.ToString());
        var body = new JsonObject { ["mission_ids"] = new JsonArray(707010101, 707010110, 707010203, 807010501) };
        var claimed = await Ok("mission/reward_gain", body);
        Assert.True(JsonNode.DeepEquals(claimed, await Ok("mission/reward_gain", body)));
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.Equal("3", Mission(await Ok("mission/list"), 807010501)["status"]!.ToString());

        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body ?? new JsonObject(),
                session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private static JsonObject Mission(JsonObject body, int id) => body["missions"]!.AsObject()
        .SelectMany(p => p.Value!.AsArray()).OfType<JsonObject>().Single(m => m["mission_id"]!.ToString() == id.ToString());

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero);
    }
}
