using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventStageBattleGeneralizationIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly WebApplicationFactory<Program> factory;

    public EventStageBattleGeneralizationIntegrationTests(LostFlagFactory factory)
    {
        this.factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {

            }));
    }

    private const int StageId = 5002101;
    private const int StaminaCost = 11;
    private static readonly int[] EnemyPositions = [2, 3, 4, 6];

    [Fact]
    public async Task CurrentPublishedRecoveredEventStageUsesItsCatalogCostAndEnemySlots()
    {
        using var eventFactory = CreateEventBattleFactory();
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = eventFactory.Services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var start = await PostStartAsync(protocol, session, StartBody(session));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var settlement = eventFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.Equal(StageId, ticket!.StageId);
        Assert.Equal(StaminaCost, ticket.StaminaCost);
        Assert.Equal(
            new BattleStaminaState(40, 40, StaminaCost),
            await settlement.GetStaminaAsync(userId, CancellationToken.None));

        var wrongEnemies = FinishBody(session);
        wrongEnemies["enemies"]!.AsArray()[3]!.AsObject()["pos"] = 5;
        var wrongFinish = await PostFinishAsync(protocol, session, wrongEnemies);
        Assert.Equal(HttpStatusCode.BadRequest, wrongFinish.StatusCode);
        Assert.Equal("invalid_battle_finish_enemies", ErrorCode(wrongFinish));

        var wrongHp = FinishBody(session);
        wrongHp["enemies"]!.AsArray()[0]!.AsObject()["hp"] = 1;
        var wrongHpFinish = await PostFinishAsync(protocol, session, wrongHp);
        Assert.Equal(HttpStatusCode.BadRequest, wrongHpFinish.StatusCode);
        Assert.Equal("invalid_battle_finish_enemies", ErrorCode(wrongHpFinish));

        var finish = await PostFinishAsync(protocol, session, FinishBody(session));
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var body = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal("1", body["is_first_clear"]!.GetValue<string>());
        var rewards = body["rewards"]!.AsArray();
        var victoryReward = Assert.Single(rewards)!.AsObject();
        Assert.Equal("10", victoryReward["reward_type"]!.GetValue<string>());
        Assert.Equal("1002", victoryReward["any_type"]!.GetValue<string>());
        Assert.Equal("20", victoryReward["any_num"]!.GetValue<string>());
        Assert.Equal("10", body["reward"]!["skill_point"]!.GetValue<string>());
        Assert.Equal("22", body["extends_rewards"]!["event_point"]!["stage_reward"]!.GetValue<string>());
        Assert.Equal("0", body["extends_rewards"]!["event_point"]!["effective_reward"]!.GetValue<string>());
        Assert.Equal("0", body["extends_rewards"]!["event_point"]!["time_reward"]!.GetValue<string>());
        Assert.Equal("0", body["extends_rewards"]!["event_point"]!["campaign_reward"]!.GetValue<string>());
        Assert.Equal("0", body["extends_rewards"]!["event_point"]!["is_discarded"]!.GetValue<string>());
        var userEvent = body["user_events"]!.AsArray().Single()!;
        Assert.Equal("2", userEvent["event_group_id"]!.GetValue<string>());
        Assert.Equal("22", userEvent["event_point"]!.GetValue<string>());
        Assert.Equal("22", userEvent["total_event_point"]!.GetValue<string>());
        Assert.Equal("40", body["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("29", body["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("10", body["user_status"]!["skill_point"]!.GetValue<string>());
        var assets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(10, assets.SkillPoints);
        Assert.Equal(20, assets.FreeCoin);
        Assert.Equal(
            new BattleStageProgressState(StageId, 1, 1),
            await settlement.GetStageProgressAsync(userId, StageId, CancellationToken.None));
        Assert.Equal(
            new PlayerEventProgressState(2, 22, 22),
            await settlement.GetEventProgressAsync(userId, 2, CancellationToken.None));
    }

    [Fact]
    public async Task EventTicketFreezesEnemyCombatInputsWithRoundTripStableCatalogRevision()
    {
        using var eventFactory = CreateEventBattleFactory();
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = eventFactory.Services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var catalog = eventFactory.Services.GetRequiredService<RecoveredEventCatalog>();
        Assert.True(catalog.TryGetStage(StageId, out var stage));
        Assert.NotNull(stage);

        Assert.Equal(
            HttpStatusCode.OK,
            (await PostStartAsync(protocol, session, StartBody(session))).StatusCode);

        var settlement = eventFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var snapshot = Assert.IsType<EventBattleCombatSnapshot>(ticket?.EventCombatSnapshot);

        Assert.Equal(StageId, snapshot.StageId);
        Assert.Equal(stage!.EnemyDeck.EnemyDeckId, snapshot.EnemyDeckId);
        Assert.Equal("recovered-events-740/v1", snapshot.RevisionId);
        Assert.NotEmpty(snapshot.EnemySlots);
        Assert.Equal(
            stage.EnemyDeck.Slots
                .Where(slot => slot.EnemyId != 0)
                .Select(slot => slot.Slot),
            snapshot.EnemySlots
                .Where(slot => slot.EnemyId != 0)
                .Select(slot => slot.Position));

        var restored = Assert.IsType<EventBattleCombatSnapshot>(
            JsonSerializer.Deserialize<EventBattleCombatSnapshot>(
                JsonSerializer.Serialize(snapshot)));
        Assert.Equal(snapshot.StageId, restored.StageId);
        Assert.Equal(snapshot.EnemyDeckId, restored.EnemyDeckId);
        Assert.Equal(snapshot.RevisionId, restored.RevisionId);
        Assert.Equal(
            snapshot.EnemySlots.Select(enemy => enemy.Position),
            restored.EnemySlots.Select(enemy => enemy.Position));
    }

    [Fact]
    public void P1FourthStageSnapshotPreservesTheExactRecoveredDeckAndNineSlots()
    {
        var catalog = LoadRecoveredEventCatalog();
        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == 1);
        var stage = group.Stages.Single(candidate => candidate.StageId == 5001104);
        var snapshot = EventBattleCombatSnapshotPolicy.Resolve(
            new ActiveEventStage(
                new EventDefinition
                {
                    EventTopGroupId = group.EventTopGroupId,
                    EventGroupId = group.EventGroupId,
                    PublishedStageIds = [stage.StageId]
                },
                group,
                stage));

        Assert.Equal(5001104, snapshot.StageId);
        Assert.Equal(500110400, snapshot.EnemyDeckId);
        Assert.Equal(
            [
                (1, 4100010),
                (2, 0),
                (3, 4100010),
                (4, 0),
                (5, 4100011),
                (6, 0),
                (7, 0),
                (8, 0),
                (9, 0)
            ],
            snapshot.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)));
    }

    [Fact]
    public void P1FifthStageSnapshotPreservesTheExactRecoveredDeckAndNineSlots()
    {
        var catalog = LoadRecoveredEventCatalog();
        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == 1);
        var stage = group.Stages.Single(candidate => candidate.StageId == 5001105);
        var snapshot = EventBattleCombatSnapshotPolicy.Resolve(
            new ActiveEventStage(
                new EventDefinition
                {
                    EventTopGroupId = group.EventTopGroupId,
                    EventGroupId = group.EventGroupId,
                    PublishedStageIds = [stage.StageId]
                },
                group,
                stage));

        Assert.Equal(5001105, snapshot.StageId);
        Assert.Equal(500110500, snapshot.EnemyDeckId);
        Assert.Equal(
            [
                (1, 0),
                (2, 4100013),
                (3, 4100012),
                (4, 4100014),
                (5, 0),
                (6, 0),
                (7, 0),
                (8, 0),
                (9, 0)
            ],
            snapshot.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)));
    }

    [Theory]
    [MemberData(
        nameof(P1EventStageScenarios.PostStageFiveLifecycleCases),
        MemberType = typeof(P1EventStageScenarios))]
    public void P1TenStageCandidateSnapshotPreservesEachRecoveredNativeEnemyDeck(
        P1EventStageLifecycleScenario scenario)
    {
        var catalog = LoadRecoveredEventCatalog();
        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == 1);
        var stage = group.Stages.Single(candidate => candidate.StageId == scenario.StageId);
        var snapshot = EventBattleCombatSnapshotPolicy.Resolve(
            new ActiveEventStage(
                new EventDefinition
                {
                    EventTopGroupId = group.EventTopGroupId,
                    EventGroupId = group.EventGroupId,
                    PublishedStageIds = [stage.StageId]
                },
                group,
                stage));

        Assert.Equal(scenario.StageId, snapshot.StageId);
        Assert.Equal(stage.EnemyDeck.EnemyDeckId, snapshot.EnemyDeckId);
        Assert.Equal("recovered-events-740/v1", snapshot.RevisionId);
        Assert.Equal(
            stage.EnemyDeck.Slots.Select(slot => (slot.Slot, slot.EnemyId)),
            snapshot.EnemySlots.Select(slot => (slot.Position, slot.EnemyId)));
        Assert.Contains(snapshot.EnemySlots, slot => slot.EnemyId != 0);
    }

    [Theory]
    [InlineData(110110101, 1)]
    [InlineData(StageId, 9)]
    [InlineData(StageId, 22)]
    [InlineData(5001102, 10)]
    [InlineData(5002109, 10)]
    [InlineData(5001116, 10)]
    public async Task SettlementStoreRejectsForgedStageOrStaminaCost(int stageId, int staminaCost)
    {
        var store = new InMemoryBattleSettlementStore(
            recoveredEventCatalog: LoadRecoveredEventCatalog());

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.StartAsync(
            userId: 1,
            sessionId: "forged-stage-or-cost",
            stageId: stageId,
            deck: [],
            requestFingerprint: "forged-stage-or-cost",
            startedAtUtc: DateTimeOffset.UtcNow,
            cancellationToken: CancellationToken.None,
            staminaCost: staminaCost));
    }

    private static RecoveredEventCatalog LoadRecoveredEventCatalog()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null)
        {
            var outputPath = Path.Combine(current.FullName, RecoveredEventCatalog.FileName);
            if (File.Exists(outputPath))
            {
                return RecoveredEventCatalog.Load(outputPath);
            }

            var sourcePath = Path.Combine(
                current.FullName,
                "src",
                "LostFlag.Server",
                "Content",
                RecoveredEventCatalog.FileName);
            if (File.Exists(sourcePath))
            {
                return RecoveredEventCatalog.Load(sourcePath);
            }

            current = current.Parent;
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventCatalog.FileName}.");
    }

    [Theory]
    [InlineData("non-current")]
    [InlineData("unpublished")]
    public async Task EventStageRejectsWhenNotCurrentOrNotExplicitlyPublished(string scenario)
    {
        using var eventFactory = CreateEventBattleFactory(
            builder =>
            {
                if (scenario == "non-current")
                {
                    builder.UseSetting("Events:ScheduleTime", "2026-08-10T12:00:00+08:00");
                }
                else
                {
                    // Use a complete, different launch closure so startup
                    // validation succeeds while stage 5002101 remains unpublished.
                    builder.UseSetting("Events:Definitions:0:EventTopGroupId", "303");
                    builder.UseSetting("Events:Definitions:0:EventGroupId", "3");
                    SetPublishedStageIds(builder, [
                        5003101, 5003102, 5003103, 5003104, 5003105,
                        5003106, 5003107, 5003108, 5003109, 5003110,
                        5003111, 5003112, 5003113, 5003114, 5003115
                    ]);
                }
            });
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var start = await PostStartAsync(protocol, session, StartBody(session));

        Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);
        Assert.Equal("invalid_battle_start_stage", ErrorCode(start));
    }

    [Fact]
    public async Task EventTicketStartedWhilePublishedCanFinishAndReplayAfterScheduleCutover()
    {
        using var eventFactory = CreateEventBattleFactory();
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = eventFactory.Services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var settlement = eventFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var start = await PostStartAsync(protocol, session, StartBody(session));
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var eventOptions = eventFactory.Services.GetRequiredService<IOptions<EventOptions>>().Value;
        eventOptions.Definitions.Clear();
        eventOptions.Definitions.Add(new EventDefinition
        {
            EventTopGroupId = 101,
            EventGroupId = 1,
            Key = "sword-slave-light",
            Template = "StoryEvent",
            StartsAt = new DateTimeOffset(2026, 9, 8, 0, 0, 0, TimeSpan.FromHours(8)),
            EndsAt = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.FromHours(8)),
            PublishedStageIds = [BattleSettlementStagePolicy.FirstEventStageId]
        });

        var finishBody = FinishBody(session);
        var finish = await PostFinishAsync(protocol, session, finishBody);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var firstResponse = protocol.DecryptResponseBody(finish, session.CryptoKey).ToJsonString();

        var replay = await PostFinishAsync(protocol, session, finishBody);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            firstResponse,
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            new BattleStaminaState(40, 29, 0),
            await settlement.GetStaminaAsync(userId, CancellationToken.None));
        Assert.Equal(
            new PlayerEventProgressState(2, 22, 22),
            await settlement.GetEventProgressAsync(userId, 2, CancellationToken.None));
    }

    private WebApplicationFactory<Program> CreateEventBattleFactory(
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
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
                builder.UseSetting(
                    "Events:RecoveredCatalogFileName",
                    LaunchEventStageCatalog.CandidateCatalogFileName);
                builder.UseSetting(
                    "Events:LaunchStageClosureFileName",
                    LaunchEventStageCatalog.FileName);
                builder.UseSetting("Events:ScheduleTime", "2026-09-10T12:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", "201");
                builder.UseSetting("Events:Definitions:0:EventGroupId", "2");
                builder.UseSetting("Events:Definitions:0:Key", "red-white-dedication");
                builder.UseSetting("Events:Definitions:0:Template", "StageAndConquest");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-09-08T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-10-06T00:00:00+08:00");
                SetPublishedStageIds(builder, [
                    5002101, 5002102, 5002103, 5002104, 5002105,
                    5002106, 5002107, 5002108, 5002109
                ]);
                configure?.Invoke(builder);
            });

    private static void SetPublishedStageIds(IWebHostBuilder builder, IReadOnlyList<int> stageIds)
    {
        for (var index = 0; index < stageIds.Count; index++)
        {
            builder.UseSetting(
                $"Events:Definitions:0:PublishedStageIds:{index}",
                stageIds[index].ToString(CultureInfo.InvariantCulture));
        }
    }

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

    private static JsonObject StartBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = StageId,
            ["deck"] = new JsonArray
            {
                DeckPosition(1, 101),
                DeckPosition(3, 201)
            },
            ["prologue_unit_id"] = 101
        };

    private static JsonObject FinishBody(SessionCredentials session) =>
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
            ["enemies"] = new JsonArray(
                EnemyPositions.Select(position =>
                    new JsonObject { ["pos"] = position, ["hp"] = 0 }).ToArray()),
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

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"event-generalization-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.OK, (await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken)).StatusCode);
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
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
