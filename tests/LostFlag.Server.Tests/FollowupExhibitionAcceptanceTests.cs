using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class FollowupExhibitionAcceptanceTests
{
    private const string CatalogFileName = "recovered-followup-events-740.json";
    private const string ClosureFileName = "launch-event-stage-closure-followup-v1.json";

    // Reused exhibitions are exercised once, in their first follow-up group.
    // Each theory row owns one schema, factory and session for the whole group.
    public static IEnumerable<object[]> ExhibitionGroupCases =>
        FirstBindings(LoadCatalog(), LoadClosure())
            .Select(binding => binding.Group.EventGroupId).Distinct()
            .Select(groupId => new object[] { groupId });

    [Fact]
    public void FollowupBindingsCoverAll51OriginalExhibitionsWithNativeNinePositionLayouts()
    {
        var catalog = LoadCatalog();
        var closure = LoadClosure();
        var followupIds = closure.Groups.Where(group => group.EventGroupId >= 7)
            .Select(group => group.EventGroupId).ToHashSet();
        Assert.Equal(48, followupIds.Count);
        var groups = catalog.Groups.Where(group => followupIds.Contains(group.EventGroupId)).ToArray();
        Assert.Equal(48, groups.Length);
        var bindings = groups.SelectMany(group => group.ExhibitionStages).ToArray();
        Assert.Equal(67, bindings.Length);
        var first = FirstBindings(catalog, closure);
        Assert.Equal(51, first.Count);
        Assert.Equal(Enumerable.Range(300001, 51), first.Select(binding => binding.Stage.ExhibitionStageId).Order());
        Assert.Equal(new[] { 7, 8, 9, 11, 14, 15, 17, 19, 21, 25, 29, 31, 33, 41, 45, 49, 88 },
            first.Select(binding => binding.Group.EventGroupId).Distinct().Order());
        foreach (var repeated in bindings.GroupBy(stage => stage.ExhibitionStageId))
            Assert.All(repeated, stage => Assert.Equal(JsonSerializer.Serialize(repeated.First()),
                JsonSerializer.Serialize(stage)));

        // This immutable archive is independent of the follow-up candidate and
        // retains original Master unit levels/ranks and all nine enemy slots.
        var original = RecoveredEventStoryArchive.LoadFromContentRoot(ContentRoot);
        foreach (var binding in first)
            AssertNativeLayout(binding.Stage, Assert.Single(original.Exhibitions,
                stage => stage.ExhibitionStageId == binding.Stage.ExhibitionStageId));
    }

    [Theory]
    [MemberData(nameof(ExhibitionGroupCases))]
    public async Task ActiveFollowupExhibitionsUseNativeEncryptedBattleAndPersistStoryAndRecord(int eventGroupId)
    {
        RecordProgress(eventGroupId, 0, "initializing");
        var catalog = LoadCatalog();
        var closure = LoadClosure();
        var group = Assert.Single(catalog.Groups, item => item.EventGroupId == eventGroupId);
        var closureGroup = Assert.Single(closure.Groups, item => item.EventGroupId == eventGroupId);
        var battles = FirstBindings(catalog, closure).Where(binding => binding.Group.EventGroupId == eventGroupId)
            .Select(binding => binding.Stage).OrderBy(stage => stage.EpisodeId).ToArray();
        Assert.NotEmpty(battles);
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateFactory(scope, closureGroup);
        var services = factory.Services;
        Assert.Same(TimeProvider.System, services.GetRequiredService<TimeProvider>());
        Assert.False(services.GetRequiredService<IOptions<EventOptions>>().Value.EnableStaticDefinitionFallback);
        Assert.False(services.GetRequiredService<IOptions<StoryOptions>>().Value.EnableEventStoryArchiveBattles);
        var now = TimeProvider.System.GetUtcNow();
        var releases = services.GetRequiredService<IEventReleaseStore>();
        Assert.Equal("Postgres", releases.ProviderName);
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(eventGroupId, now.AddMinutes(-10),
            CancellationToken.None, publishedStageIds: closureGroup.StageIds,
            publishedExhibitionStageIds: group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).ToArray(),
            publishedEpisodeIds: group.Episodes.Select(episode => episode.EpisodeId).ToArray());
        var deployment = await releases.PublishAsync(revision.RevisionId, now.AddDays(-1), now.AddDays(1),
            now.AddMinutes(-5), CancellationToken.None);
        await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"followup-exhibitions-{eventGroupId}", revision.RevisionId.ToString("D"), now.AddMinutes(-5),
            CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision, playerGrowthRevision: BattleGrowthCatalog.RevisionId);
        var active = await services.GetRequiredService<EventReleaseProjectionService>().GetActiveAsync(CancellationToken.None);
        Assert.NotNull(active);
        Assert.Equal(deployment.DeploymentId, active!.DeploymentId);
        Assert.Equal(eventGroupId, active.EventGroupId);
        Assert.Equal(EventUnlockPolicy.Prerequisites, active.UnlockPolicy);
        Assert.Equal(group.Episodes.Select(episode => episode.EpisodeId).Order(), active.PublishedEpisodeIds.Order());
        Assert.Equal(group.ExhibitionStages.Select(stage => stage.ExhibitionStageId).Order(),
            active.PublishedExhibitionStageIds.Order());

        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(userId, session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint, CancellationToken.None));
        var story = services.GetRequiredService<IStoryStore>();
        var exhibitions = services.GetRequiredService<IStoryExhibitionBattleStore>();
        Assert.Equal("Postgres", story.ProviderName);
        Assert.Equal("Postgres", exhibitions.ProviderName);
        var assets = services.GetRequiredService<IPlayerAssetReader>();
        var beforeAssets = await assets.GetAssetsAsync(userId, CancellationToken.None);
        long expectedStoryCoin = 0;
        var beforeUnits = JsonSerializer.Serialize((await players.GetByUserIdAsync(userId, CancellationToken.None))!.Units);
        var completed = new Dictionary<int, (StoryExhibitionBattleRecord Record, StoryProgress Progress, string Response)>();
        var episodes = group.Episodes.OrderBy(episode => episode.SortNo).ThenBy(episode => episode.EpisodeId).ToArray();
        var original = services.GetRequiredService<RecoveredEventStoryArchive>();

        foreach (var battle in battles)
        {
            RecordProgress(eventGroupId, battle.ExhibitionStageId, "starting");
            var native = Assert.Single(original.Exhibitions, stage => stage.ExhibitionStageId == battle.ExhibitionStageId);
            AssertNativeLayout(battle, native);
            var prefix = battle.ExhibitionStageId % 2 == 0 ? "/api0000" : "/api";
            var episodeIndex = Array.FindIndex(episodes, episode => episode.EpisodeId == battle.EpisodeId);
            Assert.True(episodeIndex > 0, $"Exhibition {battle.ExhibitionStageId} has no preceding episode.");
            var prerequisite = episodes[episodeIndex - 1].EpisodeId;
            if ((await story.GetProgressAsync(userId, prerequisite, CancellationToken.None))?.IsCompleted != true)
            {
                AssertError(await Post(protocol, session, prefix, "/quest/battle_start", StartBody(session, battle)),
                    "battle_start_stage_locked");
                // Fixture only: complete this prerequisite through the story
                // store, with no reward transaction or player-asset edit.
                await story.SaveProgressAsync(userId, prerequisite, 1, true, CancellationToken.None);
            }
            Assert.Null(await exhibitions.GetAsync(userId, battle.EpisodeId, battle.ExhibitionStageId, CancellationToken.None));
            AssertError(await Post(protocol, session, prefix, "/story/episode_finish",
                new JsonObject { ["episode_id"] = battle.EpisodeId }), "story_exhibition_battle_required");

            var wrongRoster = StartBody(session, battle);
            wrongRoster["deck"]!.AsArray()[0]!["pos"] = Enumerable.Range(1, 9)
                .First(position => battle.FixedRoster.All(unit => unit.Position != position));
            AssertError(await Post(protocol, session, prefix, "/quest/battle_start", wrongRoster), "invalid_battle_start_deck");
            var start = await Post(protocol, session, prefix, "/quest/battle_start", StartBody(session, battle));
            AssertSuccess(start, battle.ExhibitionStageId);
            var ally = protocol.DecryptResponseBody(start, session.CryptoKey)["prologues"]!["ally"]!.AsObject();
            Assert.Equal(battle.ProloguePosition.ToString(CultureInfo.InvariantCulture), ally["pos"]!.GetValue<string>());
            Assert.Equal(battle.PrologueUnitId.ToString(CultureInfo.InvariantCulture), ally["unit_id"]!.GetValue<string>());
            Assert.Equal(battle.ProloguePerformanceId.ToString(CultureInfo.InvariantCulture),
                ally["prologue_performance_id"]!.GetValue<string>());
            var pending = await exhibitions.GetAsync(userId, battle.EpisodeId, battle.ExhibitionStageId, CancellationToken.None);
            Assert.NotNull(pending);
            Assert.False(pending!.HasVictory);
            Assert.Equal(StoryExhibitionBattleState.Pending, pending.CurrentAttempt.State);
            Assert.Equal(battle.FixedRoster.OrderBy(unit => unit.Position).Select(unit => (unit.Position, unit.UnitId)),
                pending.CurrentAttempt.Deck.Select(unit => (unit.Position, unit.UnitId)));
            RecordProgress(eventGroupId, battle.ExhibitionStageId, "started-native-prologue-passed");

            var emptyEnemyPosition = native.EnemySlots.First(slot => slot.EnemyId == 0).Position;
            var wrongEnemies = FinishBody(session, battle);
            wrongEnemies["enemies"]!.AsArray().Add(new JsonObject { ["pos"] = emptyEnemyPosition, ["hp"] = 0 });
            AssertError(await Post(protocol, session, prefix, "/quest/battle_finish", wrongEnemies), "invalid_battle_finish_enemies");
            Assert.False((await exhibitions.GetAsync(userId, battle.EpisodeId, battle.ExhibitionStageId, CancellationToken.None))!.HasVictory);
            var finishBody = FinishBody(session, battle);
            var beforeBattleAssets = JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None));
            var finish = await Post(protocol, session, prefix, "/quest/battle_finish", finishBody);
            AssertSuccess(finish, battle.ExhibitionStageId);
            var result = protocol.DecryptResponseBody(finish, session.CryptoKey);
            AssertZeroChangeSettlement(result);
            var victory = await exhibitions.GetAsync(userId, battle.EpisodeId, battle.ExhibitionStageId, CancellationToken.None);
            Assert.NotNull(victory);
            Assert.True(victory!.HasVictory);
            Assert.Equal(StoryExhibitionBattleState.Victory, victory.CurrentAttempt.State);
            Assert.NotNull(victory.FirstVictoryAtUtc);
            Assert.NotNull(victory.CurrentAttempt.FinishedAtUtc);
            Assert.False(string.IsNullOrEmpty(victory.CurrentAttempt.FinishRequestFingerprint));
            AssertStoredResponseMatches(result, victory.CurrentAttempt.StoredResponseJson!);
            var replay = await Post(protocol, session, prefix, "/quest/battle_finish", finishBody);
            AssertSuccess(replay, battle.ExhibitionStageId);
            Assert.Equal(result.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            var replayedRecord = await exhibitions.GetAsync(userId, battle.EpisodeId, battle.ExhibitionStageId, CancellationToken.None);
            Assert.Equal(JsonSerializer.Serialize(victory), JsonSerializer.Serialize(replayedRecord));
            Assert.Equal(beforeBattleAssets, JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None)));
            Assert.Equal(beforeUnits, JsonSerializer.Serialize((await players.GetByUserIdAsync(userId, CancellationToken.None))!.Units));
            Assert.False((await story.GetProgressAsync(userId, battle.EpisodeId, CancellationToken.None))?.IsCompleted ?? false);
            var storyFinish = await Post(protocol, session, prefix, "/story/episode_finish",
                new JsonObject { ["episode_id"] = battle.EpisodeId });
            AssertSuccess(storyFinish, battle.ExhibitionStageId);
            // Original episodes Master awards 50 free jewels for each of these
            // 51 exhibition episodes, separately from the zero-reward battle.
            Assert.True(services.GetRequiredService<EventStoryRewardCatalog>().TryGet(battle.EpisodeId, out var nativeReward));
            Assert.Equal(new LaunchMissionReward(1002, 0, 50), Assert.Single(nativeReward!.Rewards));
            var storyResponse = protocol.DecryptResponseBody(storyFinish, session.CryptoKey);
            var reward = Assert.Single(storyResponse["rewards"]!.AsArray())!;
            Assert.Equal("1002", reward["any_type"]!.GetValue<string>());
            Assert.Equal("0", reward["any_id"]!.GetValue<string>());
            Assert.Equal("50", reward["any_num"]!.GetValue<string>());
            expectedStoryCoin += 50;
            var expectedAssets = beforeAssets with { FreeCoin = beforeAssets.FreeCoin + expectedStoryCoin };
            Assert.Equal(JsonSerializer.Serialize(expectedAssets), JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None)));
            var storyReplay = await Post(protocol, session, prefix, "/story/episode_finish",
                new JsonObject { ["episode_id"] = battle.EpisodeId });
            AssertSuccess(storyReplay, battle.ExhibitionStageId);
            Assert.True(JsonNode.DeepEquals(storyResponse["rewards"], protocol.DecryptResponseBody(storyReplay, session.CryptoKey)["rewards"]));
            Assert.Equal(JsonSerializer.Serialize(expectedAssets), JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None)));
            var progress = await story.GetProgressAsync(userId, battle.EpisodeId, CancellationToken.None);
            Assert.NotNull(progress);
            Assert.True(progress!.IsCompleted);
            Assert.NotNull(progress.CompletedAt);
            completed.Add(battle.ExhibitionStageId, (victory, progress, victory.CurrentAttempt.StoredResponseJson!));
            RecordProgress(eventGroupId, battle.ExhibitionStageId, "finish-replay-story-passed");
        }

        // New store objects open new PostgreSQL connections, so these reads
        // cannot be satisfied by the factory's service instances or a cache.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        var reloadedStory = new PostgresStoryStore(configuration, eventStoryArchive: original);
        var reloadedExhibitions = new PostgresStoryExhibitionBattleStore(configuration);
        foreach (var battle in battles)
        {
            var expected = completed[battle.ExhibitionStageId];
            var record = await reloadedExhibitions.GetAsync(userId, battle.EpisodeId, battle.ExhibitionStageId, CancellationToken.None);
            Assert.NotNull(record);
            Assert.True(record!.HasVictory);
            Assert.Equal(StoryExhibitionBattleState.Victory, record.CurrentAttempt.State);
            Assert.Equal(expected.Record.FirstVictoryAtUtc, record.FirstVictoryAtUtc);
            Assert.Equal(expected.Record.CurrentAttempt.StartedAtUtc, record.CurrentAttempt.StartedAtUtc);
            Assert.Equal(expected.Record.CurrentAttempt.FinishedAtUtc, record.CurrentAttempt.FinishedAtUtc);
            Assert.Equal(expected.Record.CurrentAttempt.StartRequestFingerprint, record.CurrentAttempt.StartRequestFingerprint);
            Assert.Equal(expected.Record.CurrentAttempt.FinishRequestFingerprint, record.CurrentAttempt.FinishRequestFingerprint);
            Assert.Equal(expected.Record.CurrentAttempt.Deck.Select(unit => (unit.Position, unit.UnitId)),
                record.CurrentAttempt.Deck.Select(unit => (unit.Position, unit.UnitId)));
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected.Response), JsonNode.Parse(record.CurrentAttempt.StoredResponseJson!)));
            var progress = await reloadedStory.GetProgressAsync(userId, battle.EpisodeId, CancellationToken.None);
            Assert.NotNull(progress);
            Assert.True(progress!.IsCompleted);
            Assert.Equal(expected.Progress.CompletedAt, progress.CompletedAt);
            RecordProgress(eventGroupId, battle.ExhibitionStageId, "independent-postgres-read-passed");
        }
        Assert.Equal(battles.Length, completed.Count);
        Assert.Equal(JsonSerializer.Serialize(beforeAssets with { FreeCoin = beforeAssets.FreeCoin + expectedStoryCoin }),
            JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, CancellationToken.None)));
        Assert.Equal(beforeUnits, JsonSerializer.Serialize((await players.GetByUserIdAsync(userId, CancellationToken.None))!.Units));
        RecordProgress(eventGroupId, 0, "group-passed");
    }

    private static void AssertStoredResponseMatches(JsonObject response, string storedJson)
    {
        var stored = JsonNode.Parse(storedJson)!.AsObject();
        // ProtocolEndpointExecutor projects the current play-tab entries after
        // the settlement body is frozen. Verify every frozen field and the only
        // permitted public addition separately.
        Assert.Equal(stored.Select(pair => pair.Key).Append("opened_event_ids").Order(), response.Select(pair => pair.Key).Order());
        Assert.IsType<JsonArray>(response["opened_event_ids"]);
        var frozen = response.DeepClone().AsObject();
        frozen.Remove("opened_event_ids");
        Assert.True(JsonNode.DeepEquals(stored, frozen));
    }

    private static WebApplicationFactory<Program> CreateFactory(
        EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope scope, LaunchEventStageGroup group) =>
        scope.CreateLaunchFactory(group.EventGroupId, group.EventTopGroupId, group.StageIds.ToArray())
            .WithWebHostBuilder(builder =>
            {
                builder.UseSetting("Events:RecoveredCatalogFileName", CatalogFileName);
                builder.UseSetting("Events:LaunchStageClosureFileName", ClosureFileName);
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                builder.UseSetting("Story:EnableEventStoryArchive", "false");
                builder.UseSetting("Story:EnableDirectEventStoryArchiveViewing", "false");
                builder.UseSetting("Story:EnableAllEventStoryArchiveViewing", "false");
                builder.UseSetting("Story:EnableEventStoryArchiveBattles", "false");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(TimeProvider.System);
                });
            });

    private static void AssertNativeLayout(RecoveredExhibitionStage stage, RecoveredEventStoryExhibition original)
    {
        Assert.Equal(original.EpisodeId, stage.EpisodeId);
        Assert.Equal(original.FieldBackgroundId, stage.FieldBackgroundId);
        Assert.Equal(original.BgmPath, stage.BgmPath);
        Assert.Equal(original.TimeLimitSeconds, stage.TimeLimitSeconds);
        Assert.Equal(original.EnemyDeckId, stage.EnemyDeckId);
        var expectedAlly = Enumerable.Range(1, 9).Select(position =>
        {
            var unit = original.FixedRoster.SingleOrDefault(unit => unit.Position == position);
            return (position, unit?.UnitId ?? 0, unit?.Level ?? 0, unit?.UnitRank ?? 0);
        }).ToArray();
        var actualAlly = Enumerable.Range(1, 9).Select(position =>
        {
            var unit = stage.FixedRoster.SingleOrDefault(unit => unit.Position == position);
            return (position, unit?.UnitId ?? 0, unit?.Level ?? 0, unit?.UnitRank ?? 0);
        }).ToArray();
        Assert.Equal(9, actualAlly.Length);
        Assert.Equal(expectedAlly, actualAlly);
        Assert.Equal(original.FixedRoster.Count, stage.FixedRoster.Count);
        Assert.Equal(Enumerable.Range(1, 9), original.EnemySlots.Select(slot => slot.Position));
        Assert.Equal(original.EnemySlots.Where(slot => slot.EnemyId != 0).Select(slot => slot.Position), stage.EnemyPositions);
        Assert.Equal(original.EnemySlots.Where(slot => slot.EnemyId == 0).Select(slot => slot.Position),
            Enumerable.Range(1, 9).Except(stage.EnemyPositions));
        Assert.Equal(original.ProloguePosition, stage.ProloguePosition);
        Assert.Equal(original.ProloguePerformanceId, stage.ProloguePerformanceId);
        Assert.Equal(original.FixedRoster.SingleOrDefault(unit => unit.Position == original.ProloguePosition)?.UnitId ?? 0,
            stage.PrologueUnitId);
    }

    private static void AssertZeroChangeSettlement(JsonObject body)
    {
        Assert.All(body["reward"]!.AsObject(), reward => Assert.Equal("0", reward.Value!.GetValue<string>()));
        Assert.Empty(body["rewards"]!.AsArray());
        Assert.Empty(body["user_items"]!.AsArray());
        Assert.Equal(body["before_user_status"]!.ToJsonString(), body["user_status"]!.ToJsonString());
        Assert.Equal(body["before_user_units"]!.ToJsonString(), body["user_units"]!.ToJsonString());
        Assert.Equal("0", body["is_first_clear"]!.GetValue<string>());
    }

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SessionCredentials session,
        string prefix, string route, JsonObject body) => protocol.PostEncryptedAsync(prefix + route, session.CryptoKey,
            body, session.UserId, session.AccessToken, session.SessionId);

    private static JsonObject StartBody(SessionCredentials session, RecoveredExhibitionStage battle) => new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture), ["uuid"] = session.DeviceUuid,
        ["stage_id"] = battle.ExhibitionStageId, ["prologue_unit_id"] = battle.PrologueUnitId,
        ["deck"] = new JsonArray(battle.FixedRoster.Select(unit => (JsonNode)new JsonObject
        {
            ["pos"] = unit.Position, ["unit_id"] = unit.UnitId, ["mercenary"] = null,
            ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot => (JsonNode)new JsonObject
                { ["slot"] = slot, ["auth_id"] = 0 }).ToArray())
        }).ToArray())
    };

    private static JsonObject FinishBody(SessionCredentials session, RecoveredExhibitionStage battle) => new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture), ["uuid"] = session.DeviceUuid,
        ["battle_result_type"] = 1, ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
        ["units"] = new JsonArray(battle.FixedRoster.Select(unit => (JsonNode)new JsonObject
            { ["unit_id"] = unit.UnitId, ["pos"] = unit.Position, ["hp"] = 1, ["life"] = 0 }).ToArray()),
        ["enemies"] = new JsonArray(battle.EnemyPositions.Select(position => (JsonNode)new JsonObject
            { ["pos"] = position, ["hp"] = 0 }).ToArray()), ["summoned_units"] = new JsonArray()
    };

    private static void AssertSuccess(ProtocolHttpResponse response, int stageId) =>
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Exhibition {stageId}: {response.Envelope}");

    private static void AssertError(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private static IReadOnlyList<ExhibitionBinding> FirstBindings(RecoveredEventCatalog catalog, LaunchEventStageCatalog closure)
    {
        // The loader also appends launch groups 1-5 to preserve old tickets.
        var groupIds = closure.Groups.Where(group => group.EventGroupId >= 7)
            .Select(group => group.EventGroupId).ToHashSet();
        return catalog.Groups.Where(group => groupIds.Contains(group.EventGroupId))
            .SelectMany(group => group.ExhibitionStages.Select(stage => new ExhibitionBinding(group, stage)))
            .GroupBy(binding => binding.Stage.ExhibitionStageId).Select(bindings => bindings.First()).ToArray();
    }

    private static RecoveredEventCatalog LoadCatalog() => RecoveredEventCatalog.LoadFromContentRoot(ContentRoot, CatalogFileName);
    private static LaunchEventStageCatalog LoadClosure() => LaunchEventStageCatalog.LoadFromContentRoot(ContentRoot, ClosureFileName);
    private static string ContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server", "Content");

    private static string FindProjectRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(configured) && File.Exists(Path.Combine(configured, "LostFlag.sln"))) return configured;
        for (var current = new DirectoryInfo(AppContext.BaseDirectory); current is not null; current = current.Parent)
            if (File.Exists(Path.Combine(current.FullName, "LostFlag.sln"))) return current.FullName;
        throw new DirectoryNotFoundException("Lost Flag project root was not found.");
    }

    private static void RecordProgress(int eventGroupId, int stageId, string phase)
    {
        if (Environment.GetEnvironmentVariable("LOSTFLAG_TEST_ACTIVITY_EVIDENCE") is not { Length: > 0 } evidence) return;
        Directory.CreateDirectory(evidence);
        File.AppendAllText(Path.Combine(evidence, $"exhibition-{eventGroupId}.jsonl"),
            JsonSerializer.Serialize(new { eventGroupId, stageId, phase, atUtc = DateTimeOffset.UtcNow }) + Environment.NewLine);
    }

    private sealed record ExhibitionBinding(RecoveredEventGroup Group, RecoveredExhibitionStage Stage);
}
