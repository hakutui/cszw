using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using Scope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class NpcRescueEventPeriodTests
{
    [Fact]
    public void EveryRecoveredOrdinaryEventHasVeryHardRescueTargets()
    {
        var groups = LoadCatalog().Groups.Where(group => group.RootEvent.EventType == 10).ToArray();
        Assert.Equal(51, groups.Length);
        foreach (var group in groups)
        {
            Assert.True(EventReleasePolicy.IsPublishable(group.EventGroupId));
            var bosses = group.Stages.Where(stage => stage.StageType == 2).ToArray();
            Assert.NotEmpty(bosses);
            var veryHard = new List<int>();
            foreach (var boss in bosses)
            {
                Assert.True(FollowupEventBonusCatalog.Default.TryGetStage(boss.StageId, out var bonus),
                    $"Event {group.EventGroupId} boss {boss.StageId} is missing its difficulty Master.");
                Assert.Equal(group.EventGroupId, bonus!.EventGroupId);
                Assert.Equal(group.RootEvent.EventId, bonus.EventId);
                if (bonus.Difficulty == 3) veryHard.Add(boss.StageId);
            }
            Assert.NotEmpty(veryHard);
            var targets = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(true)
                .Where(setting => setting.BattleCategory == 1 && veryHard.Contains(setting.BattleId)).ToArray();
            Assert.NotEmpty(targets);
            Assert.All(targets, setting => Assert.Equal(group.RootEvent.EventId, setting.EventId));
        }
    }

    [Fact]
    public async Task NextHourlyBatchFollowsSwitchedPublicationAndOldEventCannotBeAccepted()
    {
        await using var scope = await Scope.CreateAsync();
        var catalog = LoadCatalog();
        var first = Assert.Single(catalog.Groups, group => group.EventGroupId == 9);
        // Event 8 uses root event 72, so the switch also exercises non-formula event identities.
        var second = Assert.Single(catalog.Groups, group => group.EventGroupId == 8);
        var clock = new Clock(DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds()));
        using var factory = scope.CreateLaunchFactory(9, first.EventTopGroupId,
            first.Stages.Select(stage => stage.StageId).ToArray()).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.UseSetting("GameplayPublication:EnableRescueCompatibility", "true");
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("NpcRescue:Enabled", "true");
            builder.UseSetting("NpcRescue:BatchSize", "7");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        var releases = factory.Services.GetRequiredService<IEventReleaseStore>();
        var content = factory.Services.GetRequiredService<IContentReleaseStore>();
        async Task<EventReleaseDeployment> Publish(RecoveredEventGroup group, DateTimeOffset startsAt, DateTimeOffset publishedAt)
        {
            var revision = await releases.CreateProtocolVerifiedRevisionAsync(group.EventGroupId,
                publishedAt.AddMinutes(-10), CancellationToken.None,
                publishedStageIds: group.Stages.Select(stage => stage.StageId).ToArray(),
                publishedExhibitionStageIds: group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToArray(),
                publishedEpisodeIds: group.Episodes.Select(episode => episode.EpisodeId).ToArray());
            var deployment = await releases.PublishAsync(revision.RevisionId, startsAt,
                publishedAt.AddDays(15), startsAt, CancellationToken.None);
            await content.PublishContentReleaseAsync("npc-event-period-" + group.EventGroupId,
                revision.RevisionId.ToString("D"), publishedAt, CancellationToken.None,
                rewardRevision: RewardReleaseCatalog.LaunchRevision,
                missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
                playerGrowthRevision: BattleGrowthCatalog.RevisionId);
            return deployment;
        }
        using var client = factory.CreateClient();
        var player = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var session = new FriendSession(player.Id, player.Token, player.SessionId, player.Uuid);
        var sequence = 0;
        Task<JsonObject> Run(string route, JsonObject body) => flow.ExecuteAsync(session, route, body,
            "npc-event-period-" + ++sequence, clock.GetUtcNow(), CancellationToken.None);
        async Task<JsonArray> List(RecoveredEventGroup group) => (await Run("acceptable_request_list", new JsonObject
        {
            ["target_event_id"] = group.RootEvent.EventId,
            ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject
            {
                ["public_types"] = new JsonArray(1),
                ["rescue_request_setting_ids"] = new JsonArray()
            }
        }))["rescue_requests"]!.AsArray();
        async Task<long> Count(string sql)
        {
            await using var db = new NpgsqlConnection(scope.ConnectionString);
            await db.OpenAsync();
            await using var command = new NpgsqlCommand(sql, db);
            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }
        void AssertTargets(JsonArray rows, RecoveredEventGroup group)
        {
            Assert.Equal(15, rows.Count);
            Assert.Equal(new[] { 1, 2, 3 }, rows.Select(row => row!["additional_info"]!["npc_commission"]!["quality"]!.GetValue<int>()).Distinct().Order());
            Assert.All(rows.GroupBy(row => row!["additional_info"]!["npc_commission"]!["quality"]!.GetValue<int>()), group => Assert.Equal(5, group.Count()));
            Assert.All(rows, row =>
            {
                Assert.Equal(group.RootEvent.EventId.ToString(CultureInfo.InvariantCulture), row!["target_event_id"]!.ToString());
                var stage = int.Parse(row["target_battle_id"]!.ToString(), CultureInfo.InvariantCulture);
                Assert.Contains(group.Stages, candidate => candidate.StageId == stage);
                Assert.True(FollowupEventBonusCatalog.Default.TryGetStage(stage, out var bonus));
                Assert.Equal(3, bonus!.Difficulty);
            });
        }

        var oldDeployment = await Publish(first, clock.GetUtcNow().AddDays(-7), clock.GetUtcNow().AddMinutes(-1));
        // A target scope without VeryHard must not fall back or freeze the hour.
        var easierTarget = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(true)
            .First(setting => setting.EventId == first.RootEvent.EventId && setting.BattleCategory == 1 &&
                FollowupEventBonusCatalog.Default.TryGetStage(setting.BattleId, out var rule) && rule!.Difficulty is 1 or 2);
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        configuration["NpcRescue:BattleIds:0"] = easierTarget.BattleId.ToString(CultureInfo.InvariantCulture);
        Assert.Empty(await List(first));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM npc_rescue_batches"));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM npc_rescue_commissions"));
        configuration["NpcRescue:BattleIds:0"] = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(true)
            .First(setting => setting.EventId == first.RootEvent.EventId && setting.BattleCategory == 1 &&
                FollowupEventBonusCatalog.Default.TryGetStage(setting.BattleId, out var rule) && rule!.Difficulty == 3)
            .BattleId.ToString(CultureInfo.InvariantCulture);
        var initial = await List(first);
        AssertTargets(initial, first);
        Assert.Empty(await List(second));
        var stale = new JsonObject
        {
            ["auth_id"] = initial[0]!["auth_id"]!.DeepClone(),
            ["request_user_id"] = initial[0]!["user_id"]!.DeepClone()
        };
        await releases.RetireAsync(oldDeployment.DeploymentId, clock.GetUtcNow(), CancellationToken.None);
        var newDeployment = await Publish(second, clock.GetUtcNow(), clock.GetUtcNow());
        Assert.Equal(second.EventGroupId,
            (await factory.Services.GetRequiredService<EventReleaseProjectionService>().GetActiveAsync(CancellationToken.None))!.EventGroupId);

        // Publication hides old offers immediately; the already-frozen shared hour is not regenerated.
        Assert.Empty(await List(first));
        Assert.Empty(await List(second));
        Assert.Equal(1, await Count("SELECT COUNT(*) FROM npc_rescue_batches"));
        var unavailable = await Assert.ThrowsAsync<ProtocolException>(() => Run("accept", stale.DeepClone().AsObject()));
        Assert.Equal("rescue_target_unavailable", unavailable.Code);

        clock.Now = DateTimeOffset.FromUnixTimeSeconds(clock.Now.ToUnixTimeSeconds() / 3600 * 3600 + 3600);
        configuration["NpcRescue:BattleIds:0"] = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(true)
            .First(setting => setting.EventId == second.RootEvent.EventId && setting.BattleCategory == 1 &&
                FollowupEventBonusCatalog.Default.TryGetStage(setting.BattleId, out var rule) && rule!.Difficulty == 3)
            .BattleId.ToString(CultureInfo.InvariantCulture);
        var next = await List(second);
        AssertTargets(next, second);
        Assert.Empty(await List(first));
        Assert.DoesNotContain(next, row => initial.Any(old => old!["auth_id"]!.ToString() == row!["auth_id"]!.ToString()));
        Assert.Equal(2, await Count("SELECT COUNT(*) FROM npc_rescue_batches"));
        Assert.Equal(30, await Count("SELECT COUNT(*) FROM npc_rescue_commissions"));
        var expired = await Assert.ThrowsAsync<ProtocolException>(() => Run("accept", stale.DeepClone().AsObject()));
        Assert.Equal("npc_rescue_expired", expired.Code);

        // Ending the second publication also removes its still-unexpired hourly offers.
        await releases.RetireAsync(newDeployment.DeploymentId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Empty(await List(second));
        clock.Now = clock.Now.AddHours(1);
        Assert.Empty(await List(second));
        Assert.Equal(2, await Count("SELECT COUNT(*) FROM npc_rescue_batches"));
    }

    private static RecoveredEventCatalog LoadCatalog() => RecoveredEventCatalog.LoadFromContentRoot(
        Path.Combine(AppContext.BaseDirectory, "Content"), "recovered-followup-events-740.json");

    private sealed class Clock(DateTimeOffset initial) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = initial;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
