using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using Scope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

public sealed class PostgresAllEventRescueTests
{
    [Theory]
    [InlineData("/api", 9)]
    [InlineData("/api0000", 9)]
    [InlineData("/api", 8)]
    [InlineData("/api0000", 8)]
    [InlineData("/api", 65)]
    [InlineData("/api0000", 65)]
    [InlineData("/api", 93)]
    [InlineData("/api0000", 93)]
    public async Task PublishedBossesUseOneDirectoryAcrossNativeAndAddedTargets(string prefix, int groupId)
    {
        await using var scope = await Scope.CreateAsync();
        var content = Path.Combine(AppContext.BaseDirectory, "Content");
        var group = Assert.Single(RecoveredEventCatalog.LoadFromContentRoot(content,
            "recovered-followup-events-740.json").Groups, g => g.EventGroupId == groupId);
        var stageIds = group.Stages.Select(s => s.StageId).ToArray();
        var targets = groupId == 9 ? new[] { 5009117 }
            : groupId == 8 ? new[] { 5007217 }
            : groupId == 65 ? new[] { 5065107, 5065109 }
            : new[] { 5093102, 5093132 };
        var clock = new Clock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        using var factory = scope.CreateLaunchFactory(groupId, group.EventTopGroupId, stageIds)
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
                builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                builder.UseSetting("GameplayPublication:EnableRescue", "true");
                builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "true");
                builder.UseSetting("GameplayPublication:EnforceWindow", "false");
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                });
            });
        var releases = factory.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(groupId, clock.GetUtcNow().AddMinutes(-10),
            CancellationToken.None, publishedStageIds: stageIds,
            publishedExhibitionStageIds: group.ExhibitionStages.Select(s => s.ExhibitionStageId).ToArray(),
            publishedEpisodeIds: group.Episodes.Select(e => e.EpisodeId).ToArray());
        var start = Parse(group.RootEvent.Window.Start);
        var duration = Parse(group.RootEvent.Window.End) - start;
        var elapsed = groupId == 93 ? duration - TimeSpan.FromHours(1) : TimeSpan.FromDays(7);
        await releases.PublishAsync(revision.RevisionId, clock.GetUtcNow() - elapsed,
            clock.GetUtcNow() + duration - elapsed, clock.GetUtcNow() - elapsed, CancellationToken.None);
        await factory.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            "all-event-rescue-regression", revision.RevisionId.ToString("D"), clock.GetUtcNow() - elapsed + TimeSpan.FromMinutes(1),
            CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision, playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await using var db = new NpgsqlConnection(scope.ConnectionString);
        await db.OpenAsync();
        await using (var seed = new NpgsqlCommand("""
            UPDATE players SET introduction_checkpoint=20 WHERE user_id=@user;
            INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user,101,4)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4;
            INSERT INTO player_decks(user_id,deck_id) VALUES(@user,1) ON CONFLICT DO NOTHING;
            INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user,1,1,101)
            ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=101;
            INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,last_cleared_at,updated_at)
            SELECT @user,s,1,TRUE,7,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP FROM unnest(@stages) s ON CONFLICT DO NOTHING;
            """, db))
        {
            seed.Parameters.AddWithValue("user", requester.Id);
            seed.Parameters.AddWithValue("stages", stageIds.Except(targets).ToArray());
            await seed.ExecuteNonQueryAsync();
        }
        async Task<JsonObject> Call(SupportTestSession user, string route, JsonObject body, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/rescue/" + route, user.Key,
                body, user.UserId, user.Token, user.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, user.Key);
        }
        JsonObject Filter() => new()
        {
            ["target_event_id"] = group.RootEvent.EventId, ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject
            {
                ["public_types"] = new JsonArray(1), ["rescue_request_setting_ids"] = new JsonArray()
            }
        };
        foreach (var target in targets)
        {
            var post = await Call(requester, "post_request", new()
            {
                ["target_battle_category"] = 1, ["target_battle_id"] = target,
                ["target_battle_level"] = 99, ["public_type"] = 1
            }, "post-" + target);
            Assert.Equal(group.RootEvent.EventId.ToString(), post["rescue_request"]!["target_event_id"]!.ToString());
            Assert.Equal("0", post["rescue_request"]!["target_battle_level"]!.ToString());
            Assert.NotNull(post["user_rescue_request_record"]);
            var visible = await Call(helper, "acceptable_request_list", Filter());
            Assert.Contains(visible["rescue_requests"]!.AsArray(), x => x!["target_battle_id"]!.ToString() == target.ToString());
            var searched = await Call(helper, "search_request", new() { ["rescue_code"] = post["rescue_code"]!.DeepClone() });
            Assert.Single(searched["rescue_requests"]!.AsArray());
            if (groupId == 93 && target == 5093132)
            {
                var rewind = elapsed - TimeSpan.FromHours(1);
                clock.Now -= rewind;
                // Published VH stages are available for the full event window,
                // including before their original individual Master phase.
                Assert.Contains((await Call(helper, "acceptable_request_list", Filter()))["rescue_requests"]!.AsArray(),
                    row => row!["target_battle_id"]!.ToString() == target.ToString());
                Assert.Single((await Call(helper, "search_request", new() { ["rescue_code"] = post["rescue_code"]!.DeepClone() }))["rescue_requests"]!.AsArray());
                clock.Now += rewind;
            }
            await Call(requester, "cancel_request", new() { ["auth_id"] = post["auth_id"]!.DeepClone() }, "cancel-" + target);
        }
        var invalid = await protocol.PostEncryptedAsync(prefix + "/rescue/post_request", requester.Key,
            new JsonObject { ["target_event_id"] = group.RootEvent.EventId + 1000,
                ["target_battle_category"] = 1, ["target_battle_id"] = targets[0], ["public_type"] = 1 },
            requester.UserId, requester.Token, requester.SessionId, operationId: "wrong-event");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("rescue_target_unavailable", invalid.Envelope["error"]!["code"]!.ToString());
        var foreign = groupId == 9 ? 5065107 : 5009107;
        var closed = await protocol.PostEncryptedAsync(prefix + "/rescue/post_request", requester.Key,
            new JsonObject { ["target_battle_category"] = 1, ["target_battle_id"] = foreign, ["public_type"] = 1 },
            requester.UserId, requester.Token, requester.SessionId, operationId: "other-period");
        Assert.Equal(HttpStatusCode.BadRequest, closed.StatusCode);
        Assert.Equal("rescue_target_unavailable", closed.Envelope["error"]!["code"]!.ToString());
    }

    private static DateTimeOffset Parse(string value) => new(DateTime.ParseExact(value,
        "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), TimeSpan.FromHours(9));
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
