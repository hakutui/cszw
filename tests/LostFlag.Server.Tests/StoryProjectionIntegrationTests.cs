using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryProjectionIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{

    [Fact]
    public async Task RestorationProfilePublishesOnlyVerifiedEpisodeOne()
    {
        using var restorationFactory = factory.WithWebHostBuilder(
            builder => builder.UseEnvironment("Restoration"));
        using var client = restorationFactory.CreateClient();

        var response = await client.GetAsync("/health");
        var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        var story = body["story"]!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(story["publication_enabled"]!.GetValue<bool>());
        Assert.Equal(
            [RecoveredStoryCatalog.ChapterOneEpisodeOneId],
            story["published_episode_ids"]!.AsArray()
                .Select(node => node!.GetValue<int>()));
    }

    [Fact]
    public async Task PreloadAndHomeProjectAnEmptyEpisodeListForANewPlayer()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var preloadBody = await GetPreloadBodyAsync(protocol, session, "/api");
        var homeBody = await GetHomeBodyAsync(protocol, session, "/api");

        Assert.Empty(preloadBody["user_episodes"]!.AsArray());
        Assert.Empty(homeBody["user_episodes"]!.AsArray());
        Assert.Empty(homeBody["released_episode_ids"]!.AsArray());
    }

    [Fact]
    public async Task StoryEventRootStaysHiddenAndCannotFinishOutsideItsActiveSchedule()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder =>
            {
                ConfigureEventSchedule(
                    builder,
                    eventGroupId: 1,
                    eventTopGroupId: 101,
                    publishedEpisodeIds: [RecoveredStoryCatalog.FirstStoryEventEpisodeOneId],
                    startsAt: "2026-09-01T00:00:00+08:00",
                    endsAt: "2026-10-01T00:00:00+08:00");
            });
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        Assert.Empty(
            (await GetHomeBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray());

        var finish = await protocol.PostEncryptedAsync(
            "/api/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, finish.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(finish.Envelope["error"]!.AsObject(), "code"));
        Assert.Null(await storyFactory.Services.GetRequiredService<IStoryStore>().GetProgressAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            RecoveredStoryCatalog.FirstStoryEventEpisodeOneId,
            CancellationToken.None));
    }

    [Theory]
    [InlineData(1, 101, RecoveredStoryCatalog.FirstStoryEventEpisodeOneId)]
    [InlineData(3, 303, RecoveredStoryCatalog.ThirdStoryEventEpisodeOneId)]
    [InlineData(5, 501, RecoveredStoryCatalog.FifthStoryEventEpisodeOneId)]
    public async Task ActiveScheduleProjectsOnlyItsMatchingStoryEventRoot(
        int eventGroupId,
        int eventTopGroupId,
        int expectedEpisodeId)
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder =>
            {
                ConfigureEventSchedule(
                    builder,
                    eventGroupId,
                    eventTopGroupId,
                    publishedEpisodeIds: [expectedEpisodeId]);
            });
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray(),
            (expectedEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));
    }

    [Theory]
    [InlineData(2, 201)]
    public async Task ActiveNonStoryEventDoesNotProjectAnyStoryEventRoot(
        int eventGroupId,
        int eventTopGroupId)
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder =>
            {
                ConfigureEventSchedule(builder, eventGroupId, eventTopGroupId);
            });
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        Assert.Empty(
            (await GetPreloadBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray());
    }

    [Fact]
    public async Task ActiveStoryEventPublishesOnlyItsConfiguredEpisodesAndReplaysIdempotently()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder =>
            {
                ConfigurePublishedEpisodes(
                    builder,
                    RecoveredStoryCatalog.ChapterOneEpisodeOneId);
                ConfigureEventSchedule(
                    builder,
                    eventGroupId: 1,
                    eventTopGroupId: 101,
                    publishedEpisodeIds:
                    [
                        RecoveredStoryCatalog.FirstStoryEventEpisodeOneId,
                        RecoveredStoryCatalog.FirstStoryEventEpisodeOneId + 1
                    ]);
                builder.UseSetting(
                    "Events:Definitions:0:PublishedExhibitionStageIds:0",
                    StoryExhibitionBattleStages.FirstRecoveredStageId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Events:EnableEventStageBattles", "true");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting(
                    "Quest:PublishedStageIds:0",
                    QuestOptions.FirstNormalStageId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
            });
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!
            .AsArray(),
            ("10010001", "1", "0"),
            ("30010001", "1", "0"));

        var eventFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var eventReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var ordinaryFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.ChapterOneEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, eventFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, eventReplay.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ordinaryFinish.StatusCode);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = await storyFactory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(ActivityStoryRewardPolicy.FirstEpisodeRewardAmount, assets.FreeCoin);
        var rewardLedger = await storyFactory.Services
            .GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None);
        var storyReward = Assert.Single(
            rewardLedger,
            entry => entry.SourceKind == "story_episode_reward");
        Assert.Equal(RecoveredStoryCatalog.FirstStoryEventEpisodeOneId, storyReward.SourceId);
        Assert.Equal(ActivityStoryRewardPolicy.FirstEpisodeRewardAmount, storyReward.Delta);
        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!
            .AsArray(),
            ("10010001", "1", "1"),
            ("30010001", "1", "1"),
            ("30010002", "1", "0"));

        var secondEpisodeFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId + 1
            },
            session.UserId,
                session.AccessToken,
                session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, secondEpisodeFinish.StatusCode);
        Assert.Equal(
            "story_exhibition_battle_required",
            RequiredString(secondEpisodeFinish.Envelope["error"]!.AsObject(), "code"));

        var thirdEpisodeFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId + 2
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, thirdEpisodeFinish.StatusCode);
        Assert.Equal(
            "unsupported_story_episode",
            RequiredString(thirdEpisodeFinish.Envelope["error"]!.AsObject(), "code"));

    }

    [Fact]
    public async Task HistoricalArchiveViewingDoesNotGrantTheCurrentEventReward()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(
                builder,
                directArchiveViewing: true,
                300100));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var finish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.FirstStoryEventEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = await storyFactory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(0, assets.FreeCoin);
        Assert.DoesNotContain(
            await storyFactory.Services
                .GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == "story_episode_reward");
    }

    [Fact]
    public async Task EventCutoverDoesNotProjectThePreviousDefinitionEpisodes()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:ScheduleTime", "2026-09-01T00:00:00+08:00");
                ConfigureEventDefinition(
                    builder,
                    index: 0,
                    eventGroupId: 1,
                    eventTopGroupId: 101,
                    startsAt: "2026-08-01T00:00:00+08:00",
                    endsAt: "2026-09-01T00:00:00+08:00",
                    publishedEpisodeId: RecoveredStoryCatalog.FirstStoryEventEpisodeOneId);
                ConfigureEventDefinition(
                    builder,
                    index: 1,
                    eventGroupId: 3,
                    eventTopGroupId: 303,
                    startsAt: "2026-09-01T00:00:00+08:00",
                    endsAt: "2026-10-01T00:00:00+08:00",
                    publishedEpisodeId: RecoveredStoryCatalog.ThirdStoryEventEpisodeOneId);
            });
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray(),
            ("30030001", "1", "0"));
    }

    [Fact]
    public async Task RestorationProfileProjectsEpisodeOneOpenedThenReadState()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder => builder.UseEnvironment("Restoration"));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var preloadBody = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            preloadBody["user_episodes"]!.AsArray(),
            ("10010001", "1", "0"));

        var finish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.ChapterOneEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);

        var replay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.ChapterOneEpisodeOneId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);

        var homeBody = await GetHomeBodyAsync(protocol, session, "/api0000");
        var completedPreloadBody = await GetPreloadBodyAsync(
            protocol,
            session,
            "/api0000");
        AssertEpisodeProjection(
            homeBody["user_episodes"]!.AsArray(),
            ("10010001", "1", "1"));
        AssertEpisodeProjection(
            completedPreloadBody["user_episodes"]!.AsArray(),
            ("10010001", "1", "1"));
        Assert.Empty(homeBody["released_episode_ids"]!.AsArray());
    }

    [Fact]
    public async Task DefaultNewPlayerDoesNotSeeEpisodeOneUntilCheckpointTwenty()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigurePublishedEpisodes(
                builder,
                RecoveredStoryCatalog.ChapterOneEpisodeOneId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        Assert.Empty(
            (await GetPreloadBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray());

        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 19);
        Assert.Empty(
            (await GetHomeBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray());

        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);
        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray(),
            ("10010001", "1", "0"));
    }

    [Fact]
    public async Task EpisodeTwoRemainsLockedWithoutPersistedStageClear()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigurePublishedEpisodes(builder, 10010001, 10010002));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);
        var store = storyFactory.Services.GetRequiredService<IStoryStore>();
        await store.SaveProgressAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            10010001,
            1,
            true,
            CancellationToken.None);

        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!
            .AsArray(),
            ("10010001", "1", "1"));

        var finish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = 10010002 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, finish.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(finish.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task PublishedPrologueProgressIsNotProjectedAsOrdinaryMainStory()
    {
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigurePublishedEpisodes(builder, 10000001));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var store = storyFactory.Services.GetRequiredService<IStoryStore>();
        await store.SaveProgressAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            10000001,
            3,
            true,
            CancellationToken.None);

        Assert.Empty(
            (await GetPreloadBodyAsync(protocol, session, "/api"))["user_episodes"]!
            .AsArray());
    }

    [Fact]
    public async Task Archived301600ProjectsAndFinishesSequentiallyWithoutRewards()
    {
        const int chapterId = 301600;
        const int firstEpisodeId = 30160001;
        const int secondEpisodeId = 30160002;
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var initialPreload = await GetPreloadBodyAsync(
            protocol,
            session,
            "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var firstFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstFinish.StatusCode);
        var firstFinishBody = protocol.DecryptResponseBody(
            firstFinish,
            session.CryptoKey);
        Assert.Empty(firstFinishBody["released_stage_ids"]!.AsArray());
        Assert.Equal(
            [secondEpisodeId.ToString(CultureInfo.InvariantCulture)],
            firstFinishBody["released_episode_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
        Assert.Empty(firstFinishBody["rewards"]!.AsArray());

        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!
            .AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));

        var secondFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var secondReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, secondFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondReplay.StatusCode);
        var secondFinishBody = protocol.DecryptResponseBody(
            secondFinish,
            session.CryptoKey);
        var secondReplayBody = protocol.DecryptResponseBody(
            secondReplay,
            session.CryptoKey);
        Assert.Empty(secondFinishBody["released_stage_ids"]!.AsArray());
        Assert.Empty(secondFinishBody["released_episode_ids"]!.AsArray());
        Assert.Empty(secondFinishBody["rewards"]!.AsArray());
        Assert.Equal(secondFinishBody.ToJsonString(), secondReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!
            .AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"));
    }

    [Fact]
    public async Task Archived302000ProjectsSequentialReviewWithoutRaidOrRewards()
    {
        const int chapterId = 302000;
        const int firstEpisodeId = 30200001;
        const int secondEpisodeId = 30200002;
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var initialPreload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var firstFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstFinish.StatusCode);
        var firstBody = protocol.DecryptResponseBody(firstFinish, session.CryptoKey);
        Assert.Empty(firstBody["released_stage_ids"]!.AsArray());
        Assert.Equal(
            [secondEpisodeId.ToString(CultureInfo.InvariantCulture)],
            firstBody["released_episode_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
        Assert.Empty(firstBody["rewards"]!.AsArray());

        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));

        var secondFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var secondReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, secondFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondReplay.StatusCode);
        var secondBody = protocol.DecryptResponseBody(secondFinish, session.CryptoKey);
        var replayBody = protocol.DecryptResponseBody(secondReplay, session.CryptoKey);
        Assert.Empty(secondBody["released_stage_ids"]!.AsArray());
        Assert.Empty(secondBody["released_episode_ids"]!.AsArray());
        Assert.Empty(secondBody["rewards"]!.AsArray());
        Assert.Equal(secondBody.ToJsonString(), replayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"));
    }

    [Fact]
    public async Task Archived302400ProjectsSequentialReviewWithoutSourceConditionOrEconomyWrites()
    {
        const int chapterId = 302400;
        const int firstEpisodeId = 30240001;
        const int secondEpisodeId = 30240002;
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var initialPreload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        var firstFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var firstReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstReplay.StatusCode);
        var firstBody = protocol.DecryptResponseBody(firstFinish, session.CryptoKey);
        var firstReplayBody = protocol.DecryptResponseBody(firstReplay, session.CryptoKey);
        Assert.Empty(firstBody["released_stage_ids"]!.AsArray());
        Assert.Equal(
            [secondEpisodeId.ToString(CultureInfo.InvariantCulture)],
            firstBody["released_episode_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
        Assert.Empty(firstBody["rewards"]!.AsArray());
        Assert.Equal(firstBody.ToJsonString(), firstReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));

        var secondFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var secondReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, secondFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondReplay.StatusCode);
        var secondBody = protocol.DecryptResponseBody(secondFinish, session.CryptoKey);
        var secondReplayBody = protocol.DecryptResponseBody(secondReplay, session.CryptoKey);
        Assert.Empty(secondBody["released_stage_ids"]!.AsArray());
        Assert.Empty(secondBody["released_episode_ids"]!.AsArray());
        Assert.Empty(secondBody["rewards"]!.AsArray());
        Assert.Equal(secondBody.ToJsonString(), secondReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"));
    }

    [Fact]
    public async Task Archived302800ProjectsSequentialReviewWithoutSourceConditionOrEconomyWrites()
    {
        const int chapterId = 302800;
        const int firstEpisodeId = 30280001;
        const int secondEpisodeId = 30280002;
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var initialPreload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        var firstFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var firstReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstReplay.StatusCode);
        var firstBody = protocol.DecryptResponseBody(firstFinish, session.CryptoKey);
        var firstReplayBody = protocol.DecryptResponseBody(firstReplay, session.CryptoKey);
        Assert.Empty(firstBody["released_stage_ids"]!.AsArray());
        Assert.Equal(
            [secondEpisodeId.ToString(CultureInfo.InvariantCulture)],
            firstBody["released_episode_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
        Assert.Empty(firstBody["rewards"]!.AsArray());
        Assert.Equal(firstBody.ToJsonString(), firstReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));

        var secondFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var secondReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, secondFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondReplay.StatusCode);
        var secondBody = protocol.DecryptResponseBody(secondFinish, session.CryptoKey);
        var secondReplayBody = protocol.DecryptResponseBody(secondReplay, session.CryptoKey);
        Assert.Empty(secondBody["released_stage_ids"]!.AsArray());
        Assert.Empty(secondBody["released_episode_ids"]!.AsArray());
        Assert.Empty(secondBody["rewards"]!.AsArray());
        Assert.Equal(secondBody.ToJsonString(), secondReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"));
    }

    [Fact]
    public async Task Archived302200ProjectsSequentialReviewWithoutSourceConditionOrEconomyWrites()
    {
        const int chapterId = 302200;
        const int firstEpisodeId = 30220001;
        const int secondEpisodeId = 30220002;
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var initialPreload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        var firstFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var firstReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = firstEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, firstReplay.StatusCode);
        var firstBody = protocol.DecryptResponseBody(firstFinish, session.CryptoKey);
        var firstReplayBody = protocol.DecryptResponseBody(firstReplay, session.CryptoKey);
        Assert.Empty(firstBody["released_stage_ids"]!.AsArray());
        Assert.Equal(
            [secondEpisodeId.ToString(CultureInfo.InvariantCulture)],
            firstBody["released_episode_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
        Assert.Empty(firstBody["rewards"]!.AsArray());
        Assert.Equal(firstBody.ToJsonString(), firstReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));

        var secondFinish = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var secondReplay = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = secondEpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, secondFinish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, secondReplay.StatusCode);
        var secondBody = protocol.DecryptResponseBody(secondFinish, session.CryptoKey);
        var secondReplayBody = protocol.DecryptResponseBody(secondReplay, session.CryptoKey);
        Assert.Empty(secondBody["released_stage_ids"]!.AsArray());
        Assert.Empty(secondBody["released_episode_ids"]!.AsArray());
        Assert.Empty(secondBody["rewards"]!.AsArray());
        Assert.Equal(secondBody.ToJsonString(), secondReplayBody.ToJsonString());
        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (firstEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"),
            (secondEpisodeId.ToString(CultureInfo.InvariantCulture), "1", "1"));
    }

    [Fact]
    public async Task Archived308300ProjectsAllFiveEpisodesSequentiallyWithoutRewards()
    {
        const int chapterId = 308300;
        int[] episodeIds = [30830001, 30830002, 30830003, 30830004, 30830005];
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        var initialPreload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            (episodeIds[0].ToString(CultureInfo.InvariantCulture), "1", "0"));
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = episodeIds[^1] },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        for (var index = 0; index < episodeIds.Length; index++)
        {
            var finish = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeIds[index] },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
            var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
            Assert.Empty(body["released_stage_ids"]!.AsArray());
            Assert.Empty(body["rewards"]!.AsArray());
            Assert.Equal(
                index + 1 < episodeIds.Length
                    ? [episodeIds[index + 1].ToString(CultureInfo.InvariantCulture)]
                    : [],
                body["released_episode_ids"]!.AsArray()
                    .Select(node => node!.GetValue<string>()));

            var replay = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeIds[index] },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                body.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var expected = episodeIds
                .Take(index + 1)
                .Select(id => (id.ToString(CultureInfo.InvariantCulture), "1", "1"))
                .Concat(
                    index + 1 < episodeIds.Length
                        ? [(episodeIds[index + 1].ToString(CultureInfo.InvariantCulture), "1", "0")]
                        : [])
                .ToArray();
            AssertEpisodeProjection(
                (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
                expected);
        }
    }

    [Fact]
    public async Task DirectArchived307700ProjectsAllSevenEpisodesFromInitialPreloadAndCompletesInArbitraryOrderWithoutRewards()
    {
        const int chapterId = 307700;
        int[] episodeIds = [30770001, 30770002, 30770003, 30770004, 30770005, 30770006, 30770007];
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, true, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var initialPreload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        AssertEpisodeProjection(
            initialPreload["user_episodes"]!.AsArray(),
            episodeIds
                .Select(id => (id.ToString(CultureInfo.InvariantCulture), "1", "0"))
                .ToArray());
        Assert.Equal(
            [chapterId.ToString(CultureInfo.InvariantCulture)],
            initialPreload["archived_chapter_ids"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        foreach (var episodeId in episodeIds.Reverse())
        {
            var finish = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeId },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
            var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
            Assert.Empty(body["released_stage_ids"]!.AsArray());
            Assert.Empty(body["released_episode_ids"]!.AsArray());
            Assert.Empty(body["rewards"]!.AsArray());

            var replay = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeId },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                body.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        }

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            episodeIds
                .Select(id => (id.ToString(CultureInfo.InvariantCulture), "1", "1"))
                .ToArray());
    }

    [Fact]
    public async Task PublicBetaArchivePreloadProjectsAll639EpisodesUnlockedForANewPlayer()
    {
        var contentRoot = factory.Services
            .GetRequiredService<IWebHostEnvironment>()
            .ContentRootPath;
        var archive = RecoveredEventStoryArchive.Load(
            Path.Combine(contentRoot, "Content", RecoveredEventStoryArchive.FileName));
        var playableChapters = archive.Chapters
            .Where(chapter => chapter.Episodes.Count > 0)
            .ToArray();
        var playableChapterIds = playableChapters
            .Select(chapter => chapter.ChapterId)
            .ToArray();
        var playableEpisodeIds = playableChapters
            .SelectMany(chapter => chapter.Episodes)
            .Select(episode => episode.EpisodeId)
            .ToHashSet();

        using var storyFactory = factory.WithWebHostBuilder(
            builder =>
            {
                ConfigureArchivedChapters(builder, true, playableChapterIds);
                builder.ConfigureAppConfiguration((_, configuration) =>
                    configuration.AddInMemoryCollection(
                        new Dictionary<string, string?>
                        {
                            ["Story:EnableAllEventStoryArchiveViewing"] = "true"
                        }));
            });
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var preload = await GetPreloadBodyAsync(protocol, session, "/api0000");
        var projectedEpisodes = preload["user_episodes"]!.AsArray();
        var projectedChapterIds = preload["archived_chapter_ids"]!.AsArray()
            .Select(node => int.Parse(
                node!.GetValue<string>(),
                CultureInfo.InvariantCulture))
            .ToHashSet();

        Assert.Equal(44, playableChapterIds.Length);
        Assert.Equal(639, playableEpisodeIds.Count);
        Assert.True(projectedChapterIds.SetEquals(playableChapterIds));
        Assert.Equal(639, projectedEpisodes.Count);
        Assert.True(
            playableEpisodeIds.SetEquals(
                projectedEpisodes
                    .Select(node => int.Parse(
                        node!["episode_id"]!.GetValue<string>(),
                        CultureInfo.InvariantCulture))));
        Assert.All(projectedEpisodes, episode =>
        {
            Assert.Equal("1", episode!["is_opened"]!.GetValue<string>());
            Assert.Equal("0", episode["is_read"]!.GetValue<string>());
        });
    }

    [Fact]
    public async Task Archived301300ProjectsAllSixEpisodesSequentiallyWithoutRewards()
    {
        const int chapterId = 301300;
        int[] episodeIds = [30130001, 30130002, 30130003, 30130004, 30130005, 30130006];
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (episodeIds[0].ToString(CultureInfo.InvariantCulture), "1", "0"));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = episodeIds[^1] },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        for (var index = 0; index < episodeIds.Length; index++)
        {
            var finish = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeIds[index] },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
            var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
            Assert.Empty(body["released_stage_ids"]!.AsArray());
            Assert.Empty(body["rewards"]!.AsArray());
            Assert.Equal(
                index + 1 < episodeIds.Length
                    ? [episodeIds[index + 1].ToString(CultureInfo.InvariantCulture)]
                    : [],
                body["released_episode_ids"]!.AsArray()
                    .Select(node => node!.GetValue<string>()));

            var replay = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeIds[index] },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                body.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var expected = episodeIds
                .Take(index + 1)
                .Select(id => (id.ToString(CultureInfo.InvariantCulture), "1", "1"))
                .Concat(
                    index + 1 < episodeIds.Length
                        ? [(episodeIds[index + 1].ToString(CultureInfo.InvariantCulture), "1", "0")]
                        : [])
                .ToArray();
            AssertEpisodeProjection(
                (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
                expected);
        }

    }

    [Fact]
    public async Task Archived300900ProjectsFourAutoCompletedExhibitionsWithoutRewards()
    {
        const int chapterId = 300900;
        int[] exhibitionEpisodeIds = [30090003, 30090007, 30090014, 30090019];
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        var contentRoot = storyFactory.Services
            .GetRequiredService<IWebHostEnvironment>()
            .ContentRootPath;
        var archive = RecoveredEventStoryArchive.Load(
            Path.Combine(contentRoot, "Content", RecoveredEventStoryArchive.FileName));
        var chapterEpisodes = archive.Chapters
            .Single(value => value.ChapterId == chapterId)
            .Episodes
            .OrderBy(value => value.SortNo)
            .ThenBy(value => value.EpisodeId)
            .ToArray();
        var normalEpisodes = chapterEpisodes
            .Where(value => value.ExhibitionStageId is null)
            .ToArray();
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (normalEpisodes[0].EpisodeId.ToString(CultureInfo.InvariantCulture), "1", "0"));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = normalEpisodes[^1].EpisodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        var completedEpisodeIds = new HashSet<int>();
        foreach (var normalEpisode in normalEpisodes)
        {
            var episodeIndex = Array.IndexOf(chapterEpisodes, normalEpisode);
            var expectedReleasedEpisodeIds = new List<int>();
            var autoCompletedExhibitions = new List<int>();
            var nextIndex = episodeIndex + 1;
            while (nextIndex < chapterEpisodes.Length &&
                   chapterEpisodes[nextIndex].ExhibitionStageId is not null)
            {
                expectedReleasedEpisodeIds.Add(chapterEpisodes[nextIndex].EpisodeId);
                autoCompletedExhibitions.Add(chapterEpisodes[nextIndex].EpisodeId);
                nextIndex++;
            }

            if (nextIndex < chapterEpisodes.Length)
            {
                expectedReleasedEpisodeIds.Add(chapterEpisodes[nextIndex].EpisodeId);
            }

            var finish = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = normalEpisode.EpisodeId },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
            var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
            Assert.Empty(body["released_stage_ids"]!.AsArray());
            Assert.Empty(body["rewards"]!.AsArray());
            Assert.Equal(
                expectedReleasedEpisodeIds.Select(value => value.ToString()),
                body["released_episode_ids"]!.AsArray()
                    .Select(node => node!.GetValue<string>()));

            var replay = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = normalEpisode.EpisodeId },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                body.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            completedEpisodeIds.Add(normalEpisode.EpisodeId);
            completedEpisodeIds.UnionWith(autoCompletedExhibitions);
            var nextNormalEpisodeId = nextIndex < chapterEpisodes.Length
                ? chapterEpisodes[nextIndex].EpisodeId
                : (int?)null;
            AssertEpisodeProjection(
                (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
                chapterEpisodes
                    .Where(value => completedEpisodeIds.Contains(value.EpisodeId) ||
                                    value.EpisodeId == nextNormalEpisodeId)
                    .Select(value => (
                        value.EpisodeId.ToString(CultureInfo.InvariantCulture),
                        "1",
                        completedEpisodeIds.Contains(value.EpisodeId) ? "1" : "0"))
                    .ToArray());

            foreach (var exhibitionEpisodeId in autoCompletedExhibitions)
            {
                Assert.Contains(exhibitionEpisodeId, exhibitionEpisodeIds);
                var direct = await protocol.PostEncryptedAsync(
                    "/api0000/story/episode_finish",
                    session.CryptoKey,
                    new JsonObject { ["episode_id"] = exhibitionEpisodeId },
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);
                Assert.Equal(HttpStatusCode.BadRequest, direct.StatusCode);
                Assert.Equal(
                    "unsupported_story_episode",
                    RequiredString(direct.Envelope["error"]!.AsObject(), "code"));
            }
        }
    }

    [Fact]
    public async Task Archived306500ProjectsAllTwentyFourEpisodesSequentiallyWithoutRewards()
    {
        const int chapterId = 306500;
        var episodeIds = Enumerable.Range(1, 24)
            .Select(index => chapterId * 100 + index)
            .ToArray();
        using var storyFactory = factory.WithWebHostBuilder(
            builder => ConfigureArchivedChapters(builder, chapterId));
        using var client = storyFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await SetIntroductionCheckpointAsync(storyFactory.Services, session, 20);

        AssertEpisodeProjection(
            (await GetPreloadBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
            (episodeIds[0].ToString(CultureInfo.InvariantCulture), "1", "0"));

        var locked = await protocol.PostEncryptedAsync(
            "/api0000/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = episodeIds[^1] },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(
            "story_episode_locked",
            RequiredString(locked.Envelope["error"]!.AsObject(), "code"));

        for (var index = 0; index < episodeIds.Length; index++)
        {
            var finish = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeIds[index] },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
            var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
            Assert.Empty(body["released_stage_ids"]!.AsArray());
            Assert.Empty(body["rewards"]!.AsArray());
            Assert.Equal(
                index + 1 < episodeIds.Length
                    ? [episodeIds[index + 1].ToString(CultureInfo.InvariantCulture)]
                    : [],
                body["released_episode_ids"]!.AsArray()
                    .Select(node => node!.GetValue<string>()));

            var replay = await protocol.PostEncryptedAsync(
                "/api0000/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = episodeIds[index] },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                body.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var expected = episodeIds
                .Take(index + 1)
                .Select(id => (id.ToString(CultureInfo.InvariantCulture), "1", "1"))
                .Concat(
                    index + 1 < episodeIds.Length
                        ? [(episodeIds[index + 1].ToString(CultureInfo.InvariantCulture), "1", "0")]
                        : [])
                .ToArray();
            AssertEpisodeProjection(
                (await GetHomeBodyAsync(protocol, session, "/api0000"))["user_episodes"]!.AsArray(),
                expected);
        }
    }

    [Fact]
    public async Task PlainStoryRoutesDoNotExposeCatalogOrAnonymousPlayerProgress()
    {
        using var client = factory.CreateClient();

        var chapters = await client.GetAsync("/story/chapters");
        var episode = await client.GetAsync(
            $"/story/episodes/{RecoveredStoryCatalog.ChapterOneEpisodeOneId}");
        var read = await client.GetAsync("/story/players/1/progress");
        var write = await client.PostAsJsonAsync(
            "/story/players/1/progress",
            new
            {
                episodeId = RecoveredStoryCatalog.ChapterOneEpisodeOneId,
                checkpoint = 1,
                completed = true
            });

        Assert.Equal(HttpStatusCode.NotFound, chapters.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, episode.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, write.StatusCode);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EpisodeFinishUsesSessionProtocolAndKeepsUnpublishedEpisodesClosed(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.ChapterOneEpisodeOneId.ToString()
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unsupported_story_episode",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));

        var withoutSession = await protocol.PostEncryptedAsync(
            $"{prefix}/story/episode_finish",
            session.CryptoKey,
            new JsonObject
            {
                ["episode_id"] = RecoveredStoryCatalog.ChapterOneEpisodeOneId.ToString()
            },
            session.UserId,
            session.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, withoutSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(withoutSession.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("not-an-episode")]
    [InlineData(0)]
    public async Task EpisodeFinishRejectsInvalidEpisodeIds(object episodeId)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var body = new JsonObject
        {
            ["episode_id"] = episodeId is string text
                ? JsonValue.Create(text)
                : JsonValue.Create((int)episodeId)
        };

        var response = await protocol.PostEncryptedAsync(
            "/api/story/episode_finish",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_episode_id",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    private static async Task<JsonObject> GetPreloadBodyAsync(
        ProtocolTestClient protocol,
        Session session,
        string prefix)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<JsonObject> GetHomeBodyAsync(
        ProtocolTestClient protocol,
        Session session,
        string prefix)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task SetIntroductionCheckpointAsync(
        IServiceProvider services,
        Session session,
        int checkpoint)
    {
        var store = services.GetRequiredService<IPlayerStore>();
        var player = await store.AdvanceIntroductionCheckpointAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            session.AccessToken,
            checkpoint,
            CancellationToken.None);
        Assert.NotNull(player);
        Assert.Equal(checkpoint, player!.IntroductionCheckpoint);
    }

    private static void ConfigurePublishedEpisodes(
        IWebHostBuilder builder,
        params int[] episodeIds)
    {
        builder.UseSetting("Story:EnablePublishedEpisodes", "true");
        for (var index = 0; index < episodeIds.Length; index++)
        {
            builder.UseSetting(
                $"Story:PublishedEpisodeIds:{index}",
                episodeIds[index].ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void ConfigureArchivedChapters(
        IWebHostBuilder builder,
        params int[] chapterIds) =>
        ConfigureArchivedChapters(builder, false, chapterIds);

    private static void ConfigureArchivedChapters(
        IWebHostBuilder builder,
        bool directArchiveViewing,
        params int[] chapterIds)
    {
        if (chapterIds.Length == 0)
        {
            throw new ArgumentException(
                "At least one archive chapter is required.",
                nameof(chapterIds));
        }

        builder.UseSetting("Runtime:Tier", "PublicBeta");
        builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
        builder.UseSetting("Story:EnableEventStoryArchive", "true");
        builder.UseSetting(
            "Story:EnableDirectEventStoryArchiveViewing",
            directArchiveViewing.ToString().ToLowerInvariant());
        builder.ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Story:EnableAllEventStoryArchiveViewing"] = "false"
                }));
        const int publicBetaArchiveChapterSlots = 44;
        for (var index = 0; index < publicBetaArchiveChapterSlots; index++)
        {
            builder.UseSetting(
                $"Story:PublishedEventArchiveChapterIds:{index}",
                chapterIds[Math.Min(index, chapterIds.Length - 1)]
                    .ToString(CultureInfo.InvariantCulture));
        }
    }

    private static void ConfigureEventSchedule(
        IWebHostBuilder builder,
        int eventGroupId,
        int eventTopGroupId,
        int[]? publishedEpisodeIds = null,
        string startsAt = "2026-08-01T00:00:00+08:00",
        string endsAt = "2026-09-01T00:00:00+08:00")
    {
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        builder.UseSetting("Events:ScheduleTime", "2026-08-10T12:00:00+08:00");
        builder.UseSetting("Events:Definitions:0:EventTopGroupId", eventTopGroupId.ToString());
        builder.UseSetting("Events:Definitions:0:EventGroupId", eventGroupId.ToString());
        builder.UseSetting("Events:Definitions:0:Key", $"event-{eventGroupId}");
        builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
        builder.UseSetting("Events:Definitions:0:StartsAt", startsAt);
        builder.UseSetting("Events:Definitions:0:EndsAt", endsAt);
        builder.UseSetting("Events:Definitions:0:Enabled", "true");
        foreach (var (episodeId, index) in (publishedEpisodeIds ?? []).Select(
                     (episodeId, index) => (episodeId, index)))
        {
            builder.UseSetting(
                $"Events:Definitions:0:PublishedEpisodeIds:{index}",
                episodeId.ToString(CultureInfo.InvariantCulture));
        }

    }

    private static void ConfigureEventDefinition(
        IWebHostBuilder builder,
        int index,
        int eventGroupId,
        int eventTopGroupId,
        string startsAt,
        string endsAt,
        int publishedEpisodeId)
    {
        var prefix = $"Events:Definitions:{index}";
        builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        builder.UseSetting($"{prefix}:EventTopGroupId", eventTopGroupId.ToString(CultureInfo.InvariantCulture));
        builder.UseSetting($"{prefix}:EventGroupId", eventGroupId.ToString(CultureInfo.InvariantCulture));
        builder.UseSetting($"{prefix}:Key", $"event-{eventGroupId}");
        builder.UseSetting($"{prefix}:Template", "StoryEvent");
        builder.UseSetting($"{prefix}:StartsAt", startsAt);
        builder.UseSetting($"{prefix}:EndsAt", endsAt);
        builder.UseSetting($"{prefix}:Enabled", "true");
        builder.UseSetting(
            $"{prefix}:PublishedEpisodeIds:0",
            publishedEpisodeId.ToString(CultureInfo.InvariantCulture));
    }

    private static void AssertEpisodeProjection(
        JsonArray episodes,
        params (string EpisodeId, string IsOpened, string IsRead)[] expected)
    {
        Assert.Equal(expected.Length, episodes.Count);
        foreach (var (episode, value) in episodes.Zip(expected))
        {
            var body = episode!.AsObject();
            Assert.Equal(value.EpisodeId, body["episode_id"]!.GetValue<string>());
            Assert.Equal(value.IsOpened, body["is_opened"]!.GetValue<string>());
            Assert.Equal(value.IsRead, body["is_read"]!.GetValue<string>());
        }
    }

    private static async Task<Session> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix,
        string? deviceUuid = null,
        bool createPlayer = false)
    {
        var uuid = deviceUuid ?? $"story-projection-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        if (createPlayer)
        {
            var create = await protocol.PostEncryptedAsync(
                $"{prefix}/user/create",
                ProtocolCrypto.FixedKey,
                new JsonObject { ["uuid"] = uuid },
                userId,
                accessToken);
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        }

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);

        return new Session(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static string RequiredString(JsonObject body, string name) =>
        body[name]?.GetValue<string>()
        ?? throw new Xunit.Sdk.XunitException($"Missing required string '{name}'.");

    private sealed record Session(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
