using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class StoryExhibitionBattleIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const int ExhibitionStageId = 300001;
    private const int EventEpisodeOneId = 30010001;

    private static readonly IReadOnlyList<P1ExhibitionBattle> P1ExhibitionBattles =
    [
        new(
            StageId: 300001,
            EpisodeId: 30010002,
            PreviousEpisodeId: 30010001,
            NextEpisodeId: 30010003,
            Roster: [new(1, 201), new(2, 101), new(3, 901)],
            EnemyPositions: [2, 3],
            ProloguePosition: 2,
            PrologueUnitId: 101,
            ProloguePerformanceId: 100101),
        new(
            StageId: 300002,
            EpisodeId: 30010006,
            PreviousEpisodeId: 30010005,
            NextEpisodeId: 30010007,
            Roster: [new(1, 201), new(2, 101), new(3, 901)],
            EnemyPositions: [1, 2, 3],
            ProloguePosition: 2,
            PrologueUnitId: 101,
            ProloguePerformanceId: 100101),
        new(
            StageId: 300003,
            EpisodeId: 30010008,
            PreviousEpisodeId: 30010007,
            NextEpisodeId: 30010009,
            Roster: [new(1, 101), new(2, 901), new(3, 201)],
            EnemyPositions: [2],
            ProloguePosition: 2,
            PrologueUnitId: 901,
            ProloguePerformanceId: 909901),
        new(
            StageId: 300004,
            EpisodeId: 30010016,
            PreviousEpisodeId: 30010015,
            NextEpisodeId: 30010017,
            Roster: [new(1, 101), new(2, 901), new(3, 201)],
            EnemyPositions: [5],
            ProloguePosition: 2,
            PrologueUnitId: 901,
            ProloguePerformanceId: 909901)
    ];

    [Fact]
    public async Task P1ExhibitionBattlesFollowTheRecoveredFullStoryChain()
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await SetIntroductionCheckpointAsync(battleFactory.Services, session, 20);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var storyStore = battleFactory.Services.GetRequiredService<IStoryStore>();
        var exhibition = battleFactory.Services.GetRequiredService<IStoryExhibitionBattleStore>();
        var nextUnfinishedEpisodeId = EventEpisodeOneId;

        foreach (var battle in P1ExhibitionBattles)
        {
            var locked = await PostStartAsync(protocol, session, StartBody(session, battle));
            Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
            Assert.Equal("battle_start_stage_locked", ErrorCode(locked));

            await FinishEpisodesThroughAsync(
                protocol,
                session,
                nextUnfinishedEpisodeId,
                battle.PreviousEpisodeId);

            var beforeBattleEpisodeFinish = await FinishEpisodeAsync(
                protocol,
                session,
                battle.EpisodeId,
                HttpStatusCode.BadRequest);
            Assert.Equal("story_exhibition_battle_required", ErrorCode(beforeBattleEpisodeFinish));

            var start = await PostStartAsync(protocol, session, StartBody(session, battle));
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            AssertRecoveredAllyPrologue(
                protocol.DecryptResponseBody(start, session.CryptoKey),
                battle);

            var stored = await exhibition.GetAsync(
                userId,
                battle.EpisodeId,
                battle.StageId,
                CancellationToken.None);
            Assert.NotNull(stored);
            Assert.False(stored!.HasVictory);
            Assert.Equal(
                battle.Roster.Select(unit => (unit.Position, unit.UnitId)),
                stored.CurrentAttempt.Deck.Select(unit => (unit.Position, unit.UnitId)));

            var finish = await PostFinishAsync(protocol, session, FinishBody(session, battle));
            Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
            var finishBody = protocol.DecryptResponseBody(finish, session.CryptoKey);
            AssertZeroChangeSettlement(finishBody);

            var replay = await PostFinishAsync(protocol, session, FinishBody(session, battle));
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                finishBody.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var conflictingFinishBody = FinishBody(session, battle);
            conflictingFinishBody["total_bring_damage"] = 1;
            var conflictingFinish = await PostFinishAsync(protocol, session, conflictingFinishBody);
            Assert.Equal(HttpStatusCode.BadRequest, conflictingFinish.StatusCode);
            Assert.Equal("battle_already_finished", ErrorCode(conflictingFinish));

            Assert.True(await exhibition.HasVictoryAsync(
                userId,
                battle.EpisodeId,
                battle.StageId,
                CancellationToken.None));

            await FinishEpisodeAsync(protocol, session, battle.EpisodeId);
            var episodeProgress = await storyStore.GetProgressAsync(
                userId,
                battle.EpisodeId,
                CancellationToken.None);
            Assert.True(episodeProgress?.IsCompleted);
            AssertEpisodeIsReadable(
                await GetHomeBodyAsync(protocol, session),
                battle.NextEpisodeId);

            nextUnfinishedEpisodeId = battle.EpisodeId + 1;
        }

        await FinishEpisodesThroughAsync(protocol, session, nextUnfinishedEpisodeId, 30010018);
    }

    [Fact]
    public async Task P1ExhibitionBattleRejectsWrongFixedRosterAndEnemyPositions()
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await SetIntroductionCheckpointAsync(battleFactory.Services, session, 20);
        await FinishEpisodeAsync(protocol, session, EventEpisodeOneId);

        var wrongRoster = StartBody(session, P1ExhibitionBattles[0]);
        wrongRoster["deck"]!.AsArray()[2]!.AsObject()["unit_id"] = 201;
        var rejectedStart = await PostStartAsync(protocol, session, wrongRoster);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedStart.StatusCode);
        Assert.Equal("invalid_battle_start_deck", ErrorCode(rejectedStart));

        Assert.Equal(
            HttpStatusCode.OK,
            (await PostStartAsync(protocol, session, StartBody(session, P1ExhibitionBattles[0]))).StatusCode);

        var wrongEnemies = FinishBody(session, P1ExhibitionBattles[0]);
        wrongEnemies["enemies"]!.AsArray()[1]!.AsObject()["pos"] = 4;
        var rejectedFinish = await PostFinishAsync(protocol, session, wrongEnemies);
        Assert.Equal(HttpStatusCode.BadRequest, rejectedFinish.StatusCode);
        Assert.Equal("invalid_battle_finish_enemies", ErrorCode(rejectedFinish));
    }

    [Theory]
    [InlineData(3000000000L)]
    [InlineData(10000000000L)]
    [InlineData(long.MaxValue)]
    public async Task NumericExhibitionFinishAcceptsWideDamageAndReplays(long damage)
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await SetIntroductionCheckpointAsync(battleFactory.Services, session, 20);
        await FinishEpisodeAsync(protocol, session, EventEpisodeOneId);
        Assert.Equal(HttpStatusCode.OK, (await PostStartAsync(protocol, session, StartBody(session))).StatusCode);
        var body = FinishBody(session);
        body["total_bring_damage"] = damage;
        var first = await PostFinishAsync(protocol, session, body);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var replay = await PostFinishAsync(protocol, session, body);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
    }

    [Fact]
    public void ConfiguredP1RecoveredExhibitionStageIsAccepted()
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        Assert.NotNull(client);
    }

    [Fact]
    public async Task CompletedNormalBattleAndExhibitionBattleCanRunAndReplayInTheSameSession()
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await SetIntroductionCheckpointAsync(battleFactory.Services, session, 20);
        await FinishEpisodeAsync(protocol, session, EventEpisodeOneId);

        var normalStart = await PostStartAsync(protocol, session, NormalStartBody(session));
        Assert.Equal(HttpStatusCode.OK, normalStart.StatusCode);
        var normalFinish = await PostFinishAsync(protocol, session, NormalFinishBody(session));
        Assert.Equal(HttpStatusCode.OK, normalFinish.StatusCode);
        var normalResponse = protocol.DecryptResponseBody(normalFinish, session.CryptoKey);

        var exhibitionStart = await PostStartAsync(protocol, session, StartBody(session));
        Assert.Equal(HttpStatusCode.OK, exhibitionStart.StatusCode);
        var exhibitionFinish = await PostFinishAsync(protocol, session, FinishBody(session));
        Assert.Equal(HttpStatusCode.OK, exhibitionFinish.StatusCode);
        var exhibitionResponse = protocol.DecryptResponseBody(exhibitionFinish, session.CryptoKey);

        var normalReplay = await PostFinishAsync(protocol, session, NormalFinishBody(session));
        Assert.Equal(HttpStatusCode.OK, normalReplay.StatusCode);
        Assert.Equal(
            normalResponse.ToJsonString(),
            protocol.DecryptResponseBody(normalReplay, session.CryptoKey).ToJsonString());

        var exhibitionReplay = await PostFinishAsync(protocol, session, FinishBody(session));
        Assert.Equal(HttpStatusCode.OK, exhibitionReplay.StatusCode);
        Assert.Equal(
            exhibitionResponse.ToJsonString(),
            protocol.DecryptResponseBody(exhibitionReplay, session.CryptoKey).ToJsonString());

        var normalRepeatStart = await PostStartAsync(protocol, session, NormalStartBody(session));
        Assert.Equal(HttpStatusCode.OK, normalRepeatStart.StatusCode);
        var normalRepeatFinish = await PostFinishAsync(protocol, session, NormalFinishBody(session));
        Assert.Equal(HttpStatusCode.OK, normalRepeatFinish.StatusCode);
    }

    [Fact]
    public async Task PendingBattleBlocksStartingTheOtherBattleKind()
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await SetIntroductionCheckpointAsync(battleFactory.Services, session, 20);
        await FinishEpisodeAsync(protocol, session, EventEpisodeOneId);

        var normalStart = await PostStartAsync(protocol, session, NormalStartBody(session));
        Assert.Equal(HttpStatusCode.OK, normalStart.StatusCode);
        var blockedExhibition = await PostStartAsync(protocol, session, StartBody(session));
        Assert.Equal(HttpStatusCode.BadRequest, blockedExhibition.StatusCode);
        Assert.Equal("battle_already_active", ErrorCode(blockedExhibition));

        Assert.Equal(
            HttpStatusCode.OK,
            (await PostFinishAsync(protocol, session, NormalFinishBody(session))).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostStartAsync(protocol, session, StartBody(session))).StatusCode);

        var blockedNormal = await PostStartAsync(protocol, session, NormalStartBody(session));
        Assert.Equal(HttpStatusCode.BadRequest, blockedNormal.StatusCode);
        Assert.Equal("battle_already_active", ErrorCode(blockedNormal));
    }

    [Fact]
    public async Task ConcurrentNormalAndExhibitionStartsCreateOnlyOneActiveBattle()
    {
        using var battleFactory = CreateBattleFactory();
        using var client = battleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await SetIntroductionCheckpointAsync(battleFactory.Services, session, 20);
        await FinishEpisodeAsync(protocol, session, EventEpisodeOneId);

        var starts = await Task.WhenAll(
            PostStartAsync(protocol, session, NormalStartBody(session)),
            PostStartAsync(protocol, session, StartBody(session)));

        Assert.Single(starts, response => response.StatusCode == HttpStatusCode.OK);
        var rejected = Assert.Single(starts, response => response.StatusCode == HttpStatusCode.BadRequest);
        Assert.Equal("battle_already_active", ErrorCode(rejected));
    }

    private WebApplicationFactory<Program> CreateBattleFactory(
        Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", QuestOptions.FirstNormalStageId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
                builder.UseSetting("Events:ScheduleTime", "2026-08-12T12:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-08-10T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-09-08T00:00:00+08:00");
                foreach (var (battle, index) in P1ExhibitionBattles.Select(
                             (battle, index) => (battle, index)))
                {
                    builder.UseSetting(
                        $"Events:Definitions:0:PublishedExhibitionStageIds:{index}",
                        battle.StageId.ToString(CultureInfo.InvariantCulture));
                }

                for (var episodeId = EventEpisodeOneId; episodeId <= 30010018; episodeId++)
                {
                    builder.UseSetting(
                        $"Events:Definitions:0:PublishedEpisodeIds:{episodeId - EventEpisodeOneId}",
                        episodeId.ToString(CultureInfo.InvariantCulture));
                }
                configure?.Invoke(builder);
            });

    private static Task<ProtocolHttpResponse> PostStartAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostFinishAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            "/api/quest/battle_finish",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> FinishEpisodeAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        int episodeId,
        HttpStatusCode expectedStatus = HttpStatusCode.OK) =>
        FinishEpisodeCoreAsync(protocol, session, episodeId, expectedStatus);

    private static async Task<ProtocolHttpResponse> FinishEpisodeCoreAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        int episodeId,
        HttpStatusCode expectedStatus)
    {
        var response = await protocol.PostEncryptedAsync(
            "/api/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = episodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(expectedStatus, response.StatusCode);
        return response;
    }

    private static JsonObject StartBody(
        SessionCredentials session,
        P1ExhibitionBattle? battle = null) =>
    new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
        ["uuid"] = session.DeviceUuid,
        ["stage_id"] = (battle?.StageId ?? ExhibitionStageId),
        ["deck"] = new JsonArray(
                (battle?.Roster ?? P1ExhibitionBattles[0].Roster)
                .Select(unit => (JsonNode?)DeckPosition(unit.Position, unit.UnitId))
                .ToArray()),
        ["prologue_unit_id"] = battle?.PrologueUnitId ?? 901
    };

    private static JsonObject FinishBody(
        SessionCredentials session,
        P1ExhibitionBattle? battle = null) =>
    new()
    {
        ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
        ["uuid"] = session.DeviceUuid,
        ["battle_result_type"] = 1,
        ["elapsed_time"] = 1,
        ["total_bring_damage"] = 0,
        ["units"] = new JsonArray(
                (battle?.Roster ?? P1ExhibitionBattles[0].Roster)
                .Select(unit => (JsonNode?)new JsonObject
                {
                    ["unit_id"] = unit.UnitId,
                    ["pos"] = unit.Position,
                    ["hp"] = HpFor(unit.UnitId),
                    ["life"] = 0
                })
                .ToArray()),
        ["enemies"] = new JsonArray(
                (battle?.EnemyPositions ?? P1ExhibitionBattles[0].EnemyPositions)
                .Select(position => (JsonNode?)new JsonObject { ["pos"] = position, ["hp"] = 0 })
                .ToArray()),
        ["summoned_units"] = new JsonArray()
    };

    private static int HpFor(int unitId) =>
        unitId switch
        {
            101 => 288,
            201 => 336,
            901 => 1,
            _ => throw new ArgumentOutOfRangeException(nameof(unitId), unitId, null)
        };

    private static async Task FinishEpisodesThroughAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        int firstEpisodeId,
        int lastEpisodeId)
    {
        for (var episodeId = firstEpisodeId; episodeId <= lastEpisodeId; episodeId++)
        {
            await FinishEpisodeAsync(protocol, session, episodeId);
        }
    }

    private static void AssertRecoveredAllyPrologue(
        JsonObject startBody,
        P1ExhibitionBattle battle)
    {
        var ally = startBody["prologues"]!["ally"]!.AsObject();
        Assert.Equal(
            battle.ProloguePosition.ToString(CultureInfo.InvariantCulture),
            ally["pos"]!.GetValue<string>());
        Assert.Equal(
            battle.PrologueUnitId.ToString(CultureInfo.InvariantCulture),
            ally["unit_id"]!.GetValue<string>());
        Assert.Equal(
            battle.ProloguePerformanceId.ToString(CultureInfo.InvariantCulture),
            ally["prologue_performance_id"]!.GetValue<string>());
    }

    private static async Task<JsonObject> GetHomeBodyAsync(
        ProtocolTestClient protocol,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            "/api/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static void AssertEpisodeIsReadable(JsonObject homeBody, int episodeId)
    {
        var episode = Assert.Single(
            homeBody["user_episodes"]!.AsArray(),
            node => node!["episode_id"]!.GetValue<string>() ==
                episodeId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal("1", episode!["is_opened"]!.GetValue<string>());
        Assert.Equal("0", episode["is_read"]!.GetValue<string>());
    }

    private static JsonObject NormalStartBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = QuestOptions.FirstNormalStageId,
            ["deck"] = new JsonArray(
                DeckPosition(1, 101),
                DeckPosition(3, 201)),
            ["prologue_unit_id"] = 101
        };

    private static JsonObject NormalFinishBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }),
            ["enemies"] = new JsonArray(
                new JsonObject { ["pos"] = 1, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject DeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                Equipment(1),
                Equipment(2),
                Equipment(3),
                Equipment(4)),
            ["mercenary"] = null
        };

    private static JsonObject Equipment(int slot) =>
        new() { ["slot"] = slot, ["auth_id"] = 0 };

    private static void AssertZeroChangeSettlement(JsonObject body)
    {
        Assert.All(body["reward"]!.AsObject(), reward => Assert.Equal("0", reward.Value!.GetValue<string>()));
        Assert.Empty(body["rewards"]!.AsArray());
        Assert.Empty(body["user_items"]!.AsArray());
        Assert.Equal("40", body["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("40", body["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal(body["before_user_status"]!.ToJsonString(), body["user_status"]!.ToJsonString());
        Assert.Equal("0", body["is_first_clear"]!.GetValue<string>());
    }

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static async Task SetIntroductionCheckpointAsync(
        IServiceProvider services,
        SessionCredentials session,
        int checkpoint)
    {
        var player = await services.GetRequiredService<IPlayerStore>()
            .AdvanceIntroductionCheckpointAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                session.AccessToken,
                checkpoint,
                CancellationToken.None);
        Assert.NotNull(player);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol)
    {
        var uuid = $"story-exhibition-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

        var create = await protocol.PostEncryptedAsync(
            "/api/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            "/api/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!["session_id"]!.GetValue<string>(),
            uuid);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed record P1ExhibitionBattle(
        int StageId,
        int EpisodeId,
        int PreviousEpisodeId,
        int NextEpisodeId,
        IReadOnlyList<StoryExhibitionDeckPosition> Roster,
        IReadOnlyList<int> EnemyPositions,
        int ProloguePosition,
        int PrologueUnitId,
        int ProloguePerformanceId);
}
