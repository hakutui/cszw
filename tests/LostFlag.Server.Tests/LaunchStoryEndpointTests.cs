using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchStoryEndpointTests
{
    private static readonly string[] PrologueReplayIds =
    [
        "10000001", "10000002", "10000003", "10000005",
        "10000006", "10000007", "10000011", "10000012"
    ];

    private static readonly string[] KoikoiReplayIds = ["40010001", "40010002"];

    [Theory]
    [InlineData("/api", 0)]
    [InlineData("/api", 19)]
    [InlineData("/api", 20)]
    [InlineData("/api", 27)]
    [InlineData("/api0000", 0)]
    [InlineData("/api0000", 19)]
    [InlineData("/api0000", 20)]
    [InlineData("/api0000", 27)]
    public async Task PostgresPrologueReplayHydratesAfterTutorialWithoutPublishingOrWritingProgress(
        string prefix, int checkpoint)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        using (var app = CreateApp(scope))
        {
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var player = await app.Services.GetRequiredService<IPlayerStore>()
                .AdvanceIntroductionCheckpointAsync(long.Parse(session.UserId),
                    session.AccessToken, checkpoint, CancellationToken.None);
            Assert.Equal(checkpoint, player!.IntroductionCheckpoint);
            await AssertPrologueProjectionAsync(app, protocol, session, prefix, checkpoint);
        }

        // Projection must survive a fresh process and authentication without
        // manufacturing durable story completion or new publication.
        using var rebuilt = CreateApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var replayProtocol = new ProtocolTestClient(rebuiltClient);
        var resumed = await ReauthenticateAsync(replayProtocol, prefix, session.DeviceUuid);
        Assert.Equal(session.UserId, resumed.UserId);
        await AssertPrologueProjectionAsync(rebuilt, replayProtocol, resumed, prefix, checkpoint);
    }

    private static async Task AssertPrologueProjectionAsync(WebApplicationFactory<Program> app,
        ProtocolTestClient protocol, SessionCredentials session, string prefix, int checkpoint)
    {
        var story = app.Services.GetRequiredService<IStoryStore>();
        var userId = long.Parse(session.UserId);
        Assert.Empty(await story.ListProgressAsync(userId, CancellationToken.None));
        foreach (var route in new[] { "/user/preload", "/user/home" })
        {
            var response = await Post(protocol, session, prefix, route, new JsonObject());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            var episodes = body["user_episodes"]!.AsArray();
            var replay = episodes.Where(e => PrologueReplayIds.Contains(
                e!["episode_id"]!.GetValue<string>())).ToArray();
            Assert.Equal(checkpoint >= 20 ? PrologueReplayIds : Array.Empty<string>(),
                replay.Select(e => e!["episode_id"]!.GetValue<string>()));
            Assert.All(replay, e =>
            {
                // Native ConnectEpisodeFinish looks up this row before issuing
                // a request; already-read tutorial replay must remain local.
                Assert.Equal("1", e!["is_opened"]!.GetValue<string>());
                Assert.Equal("1", e["is_read"]!.GetValue<string>());
            });

            var koikoiReplay = episodes.Where(e => KoikoiReplayIds.Contains(
                e!["episode_id"]!.GetValue<string>())).ToArray();
            Assert.Equal(checkpoint >= 20 ? KoikoiReplayIds : Array.Empty<string>(),
                koikoiReplay.Select(e => e!["episode_id"]!.GetValue<string>()));
            Assert.All(koikoiReplay, e =>
            {
                Assert.Equal("1", e!["is_opened"]!.GetValue<string>());
                Assert.Equal("1", e["is_read"]!.GetValue<string>());
            });
            // Later Koi-Koi chapters carry rewards and separate unlock rules;
            // tutorial replay must not manufacture those completions.
            Assert.DoesNotContain(episodes, e => e!["episode_id"]!.GetValue<string>() == "40010003");

            var first = episodes.SingleOrDefault(e => e!["episode_id"]!.GetValue<string>() == "10010001");
            Assert.Equal(checkpoint >= 20, first is not null);
            if (first is not null) Assert.Equal("0", first["is_read"]!.GetValue<string>());
            Assert.DoesNotContain(episodes, e => e!["episode_id"]!.GetValue<string>() == "10010002");
            var characterIds = RecoveredCharacterStoryCatalog.CompleteEntries.Select(e => e.EpisodeId).ToHashSet();
            Assert.Equal(514, episodes.Count(e => characterIds.Contains(int.Parse(e!["episode_id"]!.GetValue<string>()))));

            if (route == "/user/home")
            {
                var ordinaryIds = episodes.Except(replay).Except(koikoiReplay)
                    .Select(e => e!["episode_id"]!.GetValue<string>()).ToArray();
                Assert.Equal(ordinaryIds, body["released_episode_ids"]!.AsArray().Select(e => e!.GetValue<string>()));
            }
        }

        Assert.Empty(await story.ListProgressAsync(userId, CancellationToken.None));
        foreach (var id in PrologueReplayIds)
            Assert.False((await story.GetEpisodeAsync(int.Parse(id), CancellationToken.None))!.IsReleased);
        Assert.Equal(checkpoint, (await app.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None))!.IntroductionCheckpoint);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresAllCharacterEpisodesReadWithoutOwnershipAndSurviveRebuild(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        int[] ownedUnits;
        int[] completedEpisodes;
        using (var app = CreateApp(scope))
        {
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var players = app.Services.GetRequiredService<IPlayerStore>();
            var player = (await players.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None))!;
            ownedUnits = player.Units.Select(u => u.UnitId).Order().ToArray();
            var directory = await HomeEpisodes(protocol, session, prefix);
            var allIds = RecoveredCharacterStoryCatalog.CompleteEntries.Select(e => e.EpisodeId).ToHashSet();
            Assert.Equal(514, directory.Count(e => allIds.Contains(int.Parse(e!["episode_id"]!.GetValue<string>()))));
            var archive = app.Services.GetRequiredService<RecoveredEventStoryArchive>();
            var archiveIds = archive.Chapters
                .Where(chapter => chapter.Episodes.Count > 0)
                .SelectMany(chapter => chapter.Episodes)
                .Select(episode => episode.EpisodeId)
                .ToHashSet();
            Assert.Equal(639, directory.Count(e => archiveIds.Contains(int.Parse(e!["episode_id"]!.GetValue<string>()))));
            // Last episode of each recovered chapter length verifies no previous-episode/ownership gate.
            completedEpisodes = RecoveredCharacterStoryCatalog.CompleteEntries.GroupBy(e => e.ChapterId)
                .GroupBy(chapter => chapter.Count()).Select(shape => shape.First().OrderBy(e => e.EpisodeSortOrder).Last().EpisodeId).ToArray();
            Assert.Equal(4, completedEpisodes.Length);
            foreach (var episodeId in completedEpisodes)
                Assert.Equal(HttpStatusCode.OK, (await Post(protocol, session, prefix, "/story/episode_finish",
                    new JsonObject { ["episode_id"] = episodeId })).StatusCode);
        }
        using var rebuilt = CreateApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var replayProtocol = new ProtocolTestClient(rebuiltClient);
        foreach (var episodeId in completedEpisodes)
        {
            Assert.Equal(HttpStatusCode.OK, (await Post(replayProtocol, session, prefix, "/story/episode_finish",
                new JsonObject { ["episode_id"] = episodeId })).StatusCode);
            Assert.True((await rebuilt.Services.GetRequiredService<IStoryStore>().GetProgressAsync(
                long.Parse(session.UserId), episodeId, CancellationToken.None))!.IsCompleted);
        }
        var after = (await rebuilt.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(
            long.Parse(session.UserId), CancellationToken.None))!;
        Assert.Equal(ownedUnits, after.Units.Select(u => u.UnitId).Order());
        Assert.Equal(514, (await HomeEpisodes(replayProtocol, session, prefix)).Count(e =>
            RecoveredCharacterStoryCatalog.CompleteEntries.Any(c => c.EpisodeId.ToString() == e!["episode_id"]!.GetValue<string>())));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresAllArchiveExhibitionsUseNativeBattleAndPersistWithoutActiveEvent(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        int[] ownedUnits;
        int[] episodeIds;
        using (var app = CreateApp(scope))
        {
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var userId = long.Parse(session.UserId);
            var archive = app.Services.GetRequiredService<RecoveredEventStoryArchive>();
            await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(
                userId, session.AccessToken, TutorialProgression.CompatibilityInitialCheckpoint, CancellationToken.None);
            var player = (await app.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(userId, CancellationToken.None))!;
            ownedUnits = player.Units.Select(u => u.UnitId).Order().ToArray();
            var beforeAssets = await scope.ReadAssetsAsync(userId);
            episodeIds = archive.Exhibitions.Select(e => e.EpisodeId).ToArray();
            Assert.Equal(51, episodeIds.Length);
            foreach (var battle in archive.Exhibitions)
            {
                var episode = new JsonObject { ["episode_id"] = battle.EpisodeId };
                var locked = await Post(protocol, session, prefix, "/story/episode_finish", episode);
                Assert.Equal("story_exhibition_battle_required", locked.Envelope["error"]!["code"]!.GetValue<string>());
                var start = await Post(protocol, session, prefix, "/quest/battle_start", StartBody(session, battle));
                Assert.True(start.StatusCode == HttpStatusCode.OK, $"Stage {battle.ExhibitionStageId}: {start.Envelope}");
                var result = await Post(protocol, session, prefix, "/quest/battle_finish", FinishBody(session, battle));
                Assert.True(result.StatusCode == HttpStatusCode.OK, $"Stage {battle.ExhibitionStageId}: {result.Envelope}");
                var body = protocol.DecryptResponseBody(result, session.CryptoKey);
                Assert.Empty(body["rewards"]!.AsArray());
                var replay = await Post(protocol, session, prefix, "/quest/battle_finish", FinishBody(session, battle));
                Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
                Assert.Equal(HttpStatusCode.OK, (await Post(protocol, session, prefix, "/story/episode_finish", episode)).StatusCode);
            }
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(beforeAssets),
                System.Text.Json.JsonSerializer.Serialize(await scope.ReadAssetsAsync(userId)));
        }
        using var rebuilt = CreateApp(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        var story = rebuilt.Services.GetRequiredService<IStoryStore>();
        Assert.Equal(51, (await story.ListProgressAsync(long.Parse(session.UserId), CancellationToken.None))
            .Count(e => e.IsCompleted && episodeIds.Contains(e.EpisodeId)));
        var after = (await rebuilt.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(
            long.Parse(session.UserId), CancellationToken.None))!;
        Assert.Equal(ownedUnits, after.Units.Select(u => u.UnitId).Order());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresKoikoiStoryChainAwardsOnceAndRestoresWithCompletedTutorial(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        SessionCredentials session;
        long initialBalance;
        using (var app = CreateApp(scope, koikoi: true))
        {
            using var client = app.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var user = long.Parse(session.UserId);
            var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
            initialBalance = (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin;
            var locked = await Post(protocol, session, prefix, "/story/episode_finish",
                new JsonObject { ["episode_id"] = 40010003 });
            Assert.Equal("story_episode_locked", locked.Envelope["error"]!["code"]!.GetValue<string>());
            await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(
                user, session.AccessToken, 20, CancellationToken.None);
            var checkpoint = await Post(protocol, session, prefix, "/minigamekoikoi/checkpoint",
                new JsonObject { ["tutorial_type"] = 1, ["checkpoint"] = 2 });
            Assert.Equal(HttpStatusCode.OK, checkpoint.StatusCode);
            await AssertKoikoiProjection(protocol, session, prefix, completed: 0);
            locked = await Post(protocol, session, prefix, "/story/episode_finish",
                new JsonObject { ["episode_id"] = 40010004 });
            Assert.Equal("story_episode_locked", locked.Envelope["error"]!["code"]!.GetValue<string>());

            var completed = 0;
            foreach (var id in RecoveredStoryCatalog.KoikoiStoryEpisodeIds)
            {
                var request = new JsonObject { ["episode_id"] = id };
                var response = await Post(protocol, session, prefix, "/story/episode_finish", request);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var body = protocol.DecryptResponseBody(response, session.CryptoKey);
                var reward = Assert.Single(body["rewards"]!.AsArray())!;
                Assert.Equal("1002", reward["any_type"]!.GetValue<string>());
                Assert.Equal("50", reward["any_num"]!.GetValue<string>());
                Assert.Equal("0", reward["is_skipped"]!.GetValue<string>());
                Assert.NotNull(body["user_status"]);
                Assert.Equal(id < 40010013 ? new[] { (id + 1).ToString() } : Array.Empty<string>(),
                    body["released_episode_ids"]!.AsArray().Select(e => e!.GetValue<string>()));
                completed++;
                Assert.Equal(initialBalance + completed * 50,
                    (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
                var replay = await Post(protocol, session, prefix, "/story/episode_finish", request);
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.Equal("1", protocol.DecryptResponseBody(replay, session.CryptoKey)
                    ["rewards"]![0]!["is_skipped"]!.GetValue<string>());
                Assert.Equal(initialBalance + completed * 50,
                    (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
            }
            Assert.Equal(11, (await app.Services.GetRequiredService<IStoryStore>()
                .ListProgressAsync(user, CancellationToken.None)).Count(e => e.IsCompleted));
            Assert.Equal(11, (await app.Services.GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(user, CancellationToken.None)).Count(e => e.SourceKind == "story_episode_reward"));
        }
        using var rebuilt = CreateApp(scope, koikoi: true);
        using var rebuiltClient = rebuilt.CreateClient();
        var resumed = new ProtocolTestClient(rebuiltClient);
        var newSession = await ReauthenticateAsync(resumed, prefix, session.DeviceUuid);
        Assert.Equal(session.UserId, newSession.UserId);
        await AssertKoikoiProjection(resumed, newSession, prefix, completed: 11);
        Assert.Equal(HttpStatusCode.OK, (await Post(resumed, newSession, prefix, "/story/episode_finish",
            new JsonObject { ["episode_id"] = 40010013 })).StatusCode);
        Assert.Equal(initialBalance + 550, (await rebuilt.Services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(long.Parse(session.UserId), CancellationToken.None)).FreeCoin);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresKoikoiStoryFailureRollsBackRewardAndProgressAndCanRetry(string prefix)
    {
        await using var scope = await PostgresNormalShopEndpointScope.CreateAsync();
        using var app = CreateApp(scope, koikoi: true);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        await app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(
            user, session.AccessToken, 20, CancellationToken.None);
        var assets = app.Services.GetRequiredService<IPlayerAssetReader>();
        var before = (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin;
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "ALTER TABLE story_progress ADD CONSTRAINT test_koikoi_failure CHECK(episode_id<>40010003);", connection);
        await command.ExecuteNonQueryAsync();
        await Assert.ThrowsAsync<PostgresException>(() => Post(protocol, session, prefix, "/story/episode_finish",
            new JsonObject { ["episode_id"] = 40010003 }));
        Assert.Equal(before, (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
        Assert.Null(await app.Services.GetRequiredService<IStoryStore>()
            .GetProgressAsync(user, 40010003, CancellationToken.None));
        Assert.DoesNotContain(await app.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(user, CancellationToken.None), e => e.SourceKind == "story_episode_reward");
        command.CommandText = "ALTER TABLE story_progress DROP CONSTRAINT test_koikoi_failure;";
        await command.ExecuteNonQueryAsync();
        Assert.Equal(HttpStatusCode.OK, (await Post(protocol, session, prefix, "/story/episode_finish",
            new JsonObject { ["episode_id"] = 40010003 })).StatusCode);
        Assert.Equal(before + 50, (await assets.GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
    }

    private static async Task AssertKoikoiProjection(ProtocolTestClient protocol,
        SessionCredentials session, string prefix, int completed)
    {
        foreach (var route in new[] { "/user/preload", "/user/home" })
        {
            var response = await Post(protocol, session, prefix, route, new JsonObject());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            if (route == "/user/preload")
                Assert.Equal("2", body["user_sub_tutorial"]!["checkpoint"]!.GetValue<string>());
            var episodes = body["user_episodes"]!.AsArray();
            foreach (var id in KoikoiReplayIds)
                Assert.Equal("1", episodes.Single(e => e!["episode_id"]!.GetValue<string>() == id)!["is_read"]!.GetValue<string>());
            var stories = episodes.Where(e => RecoveredStoryCatalog.KoikoiStoryEpisodeIds.Contains(
                int.Parse(e!["episode_id"]!.GetValue<string>()))).ToArray();
            Assert.Equal(Math.Min(completed + 1, 11), stories.Length);
            Assert.Equal(completed, stories.Count(e => e!["is_read"]!.GetValue<string>() == "1"));
            if (completed < 11)
                Assert.Equal("0", stories.Single(e => e!["episode_id"]!.GetValue<string>() ==
                    (40010003 + completed).ToString())!["is_read"]!.GetValue<string>());
        }
    }

    private static WebApplicationFactory<Program> CreateApp(PostgresNormalShopEndpointScope scope, bool koikoi = false) =>
        scope.CreateFactory().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("LaunchCandidate");
            builder.UseSetting("Runtime:Tier", "PublicBeta");
            builder.UseSetting("PublicBeta:Enabled", "true");
            builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "false");
            builder.UseSetting("PublicBeta:RequireResourceSnapshot", "false");
            builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            builder.UseSetting("Localization:Enabled", "false");
            builder.UseSetting("Resources:OverrideContentRoot", string.Empty);
            builder.UseSetting("Resources:OverrideSnapshotPath", string.Empty);
            builder.UseSetting("Events:EnablePublishedEvents", "false");
            builder.UseSetting("Story:EnableKoikoiStoryViewing", koikoi.ToString());
            builder.UseSetting("Events:EnableReadOnlyEventTop", "false");
            builder.UseSetting("Events:EnableEventStageBattles", "false");
            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
        });

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SessionCredentials session,
        string prefix, string route, JsonObject body) => protocol.PostEncryptedAsync(prefix + route,
            session.CryptoKey, body, session.UserId, session.AccessToken, session.SessionId);

    private static async Task<JsonArray> HomeEpisodes(ProtocolTestClient protocol, SessionCredentials session, string prefix)
    {
        var response = await Post(protocol, session, prefix, "/user/home", new JsonObject());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey)["user_episodes"]!.AsArray();
    }

    private static JsonObject StartBody(SessionCredentials session, RecoveredEventStoryExhibition battle) => new()
    {
        ["user_id"] = long.Parse(session.UserId), ["uuid"] = session.DeviceUuid,
        ["stage_id"] = battle.ExhibitionStageId,
        ["prologue_unit_id"] = battle.FixedRoster.FirstOrDefault(u => u.Position == battle.ProloguePosition)?.UnitId ?? 0,
        ["deck"] = new JsonArray(battle.FixedRoster.Select(u => (JsonNode)new JsonObject
        {
            ["pos"] = u.Position, ["unit_id"] = u.UnitId, ["mercenary"] = null,
            ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot => (JsonNode)new JsonObject
                { ["slot"] = slot, ["auth_id"] = 0 }).ToArray())
        }).ToArray())
    };

    private static JsonObject FinishBody(SessionCredentials session, RecoveredEventStoryExhibition battle) => new()
    {
        ["user_id"] = long.Parse(session.UserId), ["uuid"] = session.DeviceUuid,
        ["battle_result_type"] = 1, ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
        ["units"] = new JsonArray(battle.FixedRoster.Select(u => (JsonNode)new JsonObject
            { ["unit_id"] = u.UnitId, ["pos"] = u.Position, ["hp"] = 1, ["life"] = 0 }).ToArray()),
        ["enemies"] = new JsonArray(battle.EnemyPositions.Select(pos => (JsonNode)new JsonObject
            { ["pos"] = pos, ["hp"] = 0 }).ToArray()),
        ["summoned_units"] = new JsonArray()
    };
}
