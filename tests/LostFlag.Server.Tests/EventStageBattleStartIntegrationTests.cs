using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventStageBattleStartIntegrationTests :
    IClassFixture<LostFlagFactory>
{
    private readonly WebApplicationFactory<Program> factory;

    public EventStageBattleStartIntegrationTests(LostFlagFactory factory)
    {
        // These tests exercise event battles, not account-registration gifts.
        this.factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {

            }));
    }

    [Theory]
    [InlineData("disabled")]
    [InlineData("inactive")]
    public async Task EventStageRequiresAnActivePublishedCatalogStage(string scenario)
    {
        using var eventFactory = CreateEventBattleFactory(
            enableSameSessionRepeat: false,
            builder =>
            {
                switch (scenario)
                {
                    case "disabled":
                        builder.UseSetting("Events:EnableEventStageBattles", "false");
                        break;
                    case "inactive":
                        builder.UseSetting(
                            "Events:Definitions:0:StartsAt",
                            "2026-09-01T00:00:00+08:00");
                        builder.UseSetting(
                            "Events:Definitions:0:EndsAt",
                            "2026-10-01T00:00:00+08:00");
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
                }
            });
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await PostStartAsync(
            protocol,
            "/api",
            session,
            CapturedEventStartBody(session));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_battle_start_stage", ErrorCode(response));
    }

    [Fact]
    public async Task EventStageRequiresCheckpointTwentyOrLater()
    {
        using var eventFactory = CreateEventBattleFactory(enableSameSessionRepeat: false);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await PostStartAsync(
            protocol,
            "/api0000",
            session,
            CapturedEventStartBody(session));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("battle_start_stage_locked", ErrorCode(response));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EventStageSettlementClosesTheEncryptedApiLoop(string prefix)
    {
        using var eventFactory = CreateEventBattleFactory(enableSameSessionRepeat: true);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var playerStore = eventFactory.Services.GetRequiredService<IPlayerStore>();
        var advanced = await playerStore.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None);
        Assert.NotNull(advanced);

        var initialTop = await PostEventTopAsync(protocol, prefix, session);
        Assert.Equal(HttpStatusCode.OK, initialTop.StatusCode);
        AssertEventStage(
            protocol.DecryptResponseBody(initialTop, session.CryptoKey),
            isCleared: "0",
            ["0", "0", "0"]);

        var start = await PostStartAsync(
            protocol,
            prefix,
            session,
            CapturedEventStartBody(session));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Equal(
            ["prologues"],
            protocol.DecryptResponseBody(start, session.CryptoKey).Select(property => property.Key));

        var settlementStore = eventFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = await settlementStore.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.Equal(BattleSettlementStagePolicy.FirstEventStageId, ticket!.StageId);
        Assert.Equal(10, ticket.StaminaCost);

        var stamina = await settlementStore.GetStaminaAsync(userId, CancellationToken.None);
        Assert.Equal(40, stamina.CurrentStamina);
        Assert.Equal(10, stamina.ReservedStamina);

        var invalidFinish = CapturedEventFinishBody(session);
        invalidFinish["enemies"]!.AsArray()[1]!.AsObject()["pos"] = 2;
        var invalidFinishResponse = await PostFinishAsync(protocol, prefix, session, invalidFinish);
        Assert.Equal(HttpStatusCode.BadRequest, invalidFinishResponse.StatusCode);
        Assert.Equal("invalid_battle_finish_enemies", ErrorCode(invalidFinishResponse));

        var finish = await PostFinishAsync(
            protocol,
            prefix,
            session,
            CapturedEventFinishBody(session));
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBody = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal("1", finishBody["is_first_clear"]!.GetValue<string>());
        AssertBaseEventPoints(finishBody, expectFirstClearMissionReward: true);
        Assert.Equal("40", finishBody["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("30", finishBody["user_status"]!["stamina"]!.GetValue<string>());

        var replay = await PostFinishAsync(
            protocol,
            prefix,
            session,
            CapturedEventFinishBody(session));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(30, (await settlementStore.GetStaminaAsync(userId, CancellationToken.None)).CurrentStamina);

        var clearedTop = await PostEventTopAsync(protocol, prefix, session);
        Assert.Equal(HttpStatusCode.OK, clearedTop.StatusCode);
        AssertEventStage(
            protocol.DecryptResponseBody(clearedTop, session.CryptoKey),
            isCleared: "1",
            finishBody["stage_mission_statuses"]!.AsArray().Select(status => status!.GetValue<string>()));

        var repeatStart = await PostStartAsync(
            protocol,
            prefix,
            session,
            CapturedEventStartBody(session));
        Assert.Equal(HttpStatusCode.OK, repeatStart.StatusCode);
        var repeatFinish = await PostFinishAsync(
            protocol,
            prefix,
            session,
            CapturedEventFinishBody(session));
        Assert.Equal(HttpStatusCode.OK, repeatFinish.StatusCode);
        var repeatBody = protocol.DecryptResponseBody(repeatFinish, session.CryptoKey);
        Assert.Equal("0", repeatBody["is_first_clear"]!.GetValue<string>());
        AssertBaseEventPoints(repeatBody, expectFirstClearMissionReward: false);
        Assert.Equal("30", repeatBody["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("20", repeatBody["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal(20, (await settlementStore.GetStaminaAsync(userId, CancellationToken.None)).CurrentStamina);
    }

    private WebApplicationFactory<Program> CreateEventBattleFactory(
        bool enableSameSessionRepeat,
        Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting(
                    "Quest:EnableSameSessionBattleRepeat",
                    enableSameSessionRepeat.ToString());
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
                builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
                builder.UseSetting("Events:ScheduleTime", "2026-08-10T12:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting(
                    "Events:Definitions:0:StartsAt",
                    "2026-08-01T00:00:00+08:00");
                builder.UseSetting(
                    "Events:Definitions:0:EndsAt",
                    "2026-09-01T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:0", "5001101");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:1", "5001102");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:2", "5001103");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:3", "5001104");
                builder.UseSetting("Events:Definitions:0:PublishedStageIds:4", "5001105");
                configure?.Invoke(builder);
            });

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static Task<ProtocolHttpResponse> PostStartAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostEventTopAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/event/top",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["event_top_group_id"] = 101
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostFinishAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static void AssertEventStage(
        JsonObject body,
        string isCleared,
        IEnumerable<string> missionStatuses)
    {
        var stages = body["user_stages"]!.AsArray();
        Assert.Equal(
            isCleared == "1" ? ["5001101", "5001102"] : ["5001101"],
            stages.Select(stage => stage!["stage_id"]!.GetValue<string>()));
        var stage = Assert.IsType<JsonObject>(Assert.Single(
            stages, row => row!["stage_id"]!.GetValue<string>() == "5001101"));
        Assert.Equal("5001101", stage["stage_id"]!.GetValue<string>());
        Assert.Equal("1", stage["is_opened"]!.GetValue<string>());
        Assert.Equal(isCleared, stage["is_cleared"]!.GetValue<string>());
        Assert.Equal(
            missionStatuses,
            stage["stage_mission_statuses"]!.AsArray().Select(status => status!.GetValue<string>()));
    }

    private static void AssertBaseEventPoints(
        JsonObject body,
        bool expectFirstClearMissionReward)
    {
        Assert.Equal("10", body["reward"]!["skill_point"]!.GetValue<string>());
        Assert.All(
            body["reward"]!.AsObject().Where(reward => reward.Key != "skill_point"),
            reward => Assert.Equal("0", reward.Value!.GetValue<string>()));
        // Standard drop rewards were added independently of first-clear missions.
        var missionRewards = body["rewards"]!.AsArray()
            .Where(reward => reward!["reward_type"]!.GetValue<string>() != "50").ToArray();
        if (expectFirstClearMissionReward)
        {
            var reward = Assert.Single(missionRewards)!.AsObject();
            Assert.Equal("10", reward["reward_type"]!.GetValue<string>());
            Assert.Equal("1002", reward["any_type"]!.GetValue<string>());
            Assert.Equal("20", reward["any_num"]!.GetValue<string>());
        }
        else
        {
            Assert.Empty(missionRewards);
        }
        var eventPoint = body["extends_rewards"]!["event_point"]!;
        Assert.Equal("15", eventPoint["stage_reward"]!.GetValue<string>());
        Assert.Equal("0", eventPoint["effective_reward"]!.GetValue<string>());
    }

    private static JsonObject CapturedEventStartBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = BattleSettlementStagePolicy.FirstEventStageId,
            ["deck"] = new JsonArray
            {
                CapturedDeckPosition(1, 101),
                CapturedDeckPosition(3, 201)
            },
            ["prologue_unit_id"] = 101
        };

    private static JsonObject CapturedEventFinishBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray
            {
                new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }
            },
            ["enemies"] = new JsonArray
            {
                new JsonObject { ["pos"] = 1, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }
            },
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject CapturedDeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                CapturedEquipment(1),
                CapturedEquipment(2),
                CapturedEquipment(3),
                CapturedEquipment(4)),
            ["mercenary"] = null
        };

    private static JsonObject CapturedEquipment(int slot) =>
        new()
        {
            ["slot"] = slot,
            ["auth_id"] = 0
        };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"event-stage-start-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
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
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            uuid);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
