using System.Net;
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
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventEndpointsIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly WebApplicationFactory<Program> factory;

    public EventEndpointsIntegrationTests(LostFlagFactory factory)
    {
        this.factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {

            }));
    }

    private static readonly int[] PublishedEventOneStageIds =
    [
        5001101,
        5001102,
        5001103,
        5001104,
        5001105
    ];

    [Theory]
    [InlineData("/api", 1, 101, "11")]
    public async Task EventTopReturnsTheCompleteReadOnlyDtoWithoutMutatingThePlayer(
        string prefix,
        int eventGroupId,
        int eventTopGroupId,
        params string[] expectedJoinEventIds)
    {
        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId,
            eventTopGroupId);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = eventFactory.Services.GetRequiredService<IPlayerStore>();
        var userId = long.Parse(session.UserId);
        var before = await store.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.NotNull(before);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(
            [
                "is_first_time",
                "is_epilogue_read",
                "is_view_limit_skill",
                "join_event_ids",
                "user_stages",
                "raid_jackpot_info",
                "raid_ranking_info",
                "event_top_switching",
                "user_raid_decks",
                "totalwar_info",
                "user_totalwar_status",
                "user_totalwar_kaleidoscope",
                "user_totalwar_pieces",
                "user_totalwar_stages",
                "user_totalwar_decks",
                "user_totalwar_deck_settings",
                "user_totalwar_stage_deck_infos",
                "user_events",
                "user_status",
                "opened_event_ids"
            ],
            body.Select(property => property.Key));
        Assert.Equal("0", body["is_first_time"]!.GetValue<string>());
        Assert.Equal("0", body["is_epilogue_read"]!.GetValue<string>());
        Assert.Equal("0", body["is_view_limit_skill"]!.GetValue<string>());
        Assert.Equal(
            expectedJoinEventIds,
            body["join_event_ids"]!.AsArray().Select(value => value!.GetValue<string>()));
        foreach (var field in new[]
                 {
                     "join_event_ids",
                     "user_stages",
                     "user_raid_decks",
                     "user_totalwar_pieces",
                     "user_totalwar_stages",
                     "user_totalwar_decks",
                     "user_totalwar_deck_settings",
                     "user_totalwar_stage_deck_infos"
                 })
        {
            Assert.NotNull(body[field]);
        }

        Assert.Empty(body["user_stages"]!.AsArray());
        Assert.NotNull(body["event_top_switching"]);
        Assert.Null(body["raid_jackpot_info"]);
        Assert.Null(body["raid_ranking_info"]);
        Assert.Null(body["totalwar_info"]);
        Assert.Null(body["user_totalwar_status"]);
        Assert.Null(body["user_totalwar_kaleidoscope"]);
        var userEvent = body["user_events"]!.AsArray().Single()!;
        Assert.Equal(eventGroupId.ToString(), userEvent["event_group_id"]!.GetValue<string>());
        Assert.Equal("1", userEvent["status"]!.GetValue<string>());
        Assert.Equal("0", userEvent["event_point"]!.GetValue<string>());
        Assert.Equal("0", userEvent["total_event_point"]!.GetValue<string>());

        var after = await store.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(
            System.Text.Json.JsonSerializer.SerializeToNode(before),
            System.Text.Json.JsonSerializer.SerializeToNode(after)));
    }

    [Theory]
    [InlineData(1, 101, "11")]
    [InlineData(2, 201, "21", "22")]
    [InlineData(3, 303, "31")]
    [InlineData(5, 501, "51")]
    public async Task EventTopUsesOnlyTheRecoveredRootAndRelatedEventIds(
        int eventGroupId,
        int eventTopGroupId,
        params string[] expectedJoinEventIds)
    {
        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId,
            eventTopGroupId);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            expectedJoinEventIds,
            protocol.DecryptResponseBody(response, session.CryptoKey)["join_event_ids"]!
                .AsArray()
                .Select(value => value!.GetValue<string>()));
    }

    [Fact]
    public async Task EventTopProjectsOnlyPublishedUnlockedStagesWithReadOnlyProgress()
    {
        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101,
            publishedStageIds: PublishedEventOneStageIds,
            clearedStageIds: new HashSet<int> { 5001101 },
            stageProgressById:
            new Dictionary<int, BattleStageProgressState>
            {
                [5001101] = new BattleStageProgressState(
                    5001101,
                    ClearCount: 1,
                    MissionMask: 5)
            });
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, 101),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var stages = protocol.DecryptResponseBody(response, session.CryptoKey)["user_stages"]!
            .AsArray()
            .Select(node => Assert.IsType<JsonObject>(node))
            .ToArray();

        Assert.Equal(["5001101", "5001102"], stages.Select(stage =>
            stage["stage_id"]!.GetValue<string>()));
        Assert.Equal("1", stages[0]["is_opened"]!.GetValue<string>());
        Assert.Equal("1", stages[0]["is_cleared"]!.GetValue<string>());
        Assert.Equal(
            ["50", "0", "50"],
            stages[0]["stage_mission_statuses"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
        Assert.Equal("1", stages[1]["is_opened"]!.GetValue<string>());
        Assert.Equal("0", stages[1]["is_cleared"]!.GetValue<string>());
        Assert.Equal(
            ["0", "0", "0"],
            stages[1]["stage_mission_statuses"]!.AsArray()
                .Select(node => node!.GetValue<string>()));

        var progressReader = eventFactory.Services
            .GetRequiredService<FixedStageMissionProgressReader>();
        Assert.Equal(1, progressReader.BatchCallCount);
        Assert.Equal(0, progressReader.SingleCallCount);
    }

    [Theory]
    [MemberData(
        nameof(P1EventStageScenarios.UnlockFailureCases),
        MemberType = typeof(P1EventStageScenarios))]
    public async Task EventTopHidesAndBattleStartRejectsP1SuccessorStageWhenRequiredBattleClearIsMissing(
        P1EventStageScenario scenario)
    {
        var clearedStageIds = new HashSet<int>(scenario.ClearedStageIdsBefore);

        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101,
            enableEventStageBattles: true,
            publishedStageIds: PublishedEventOneStageIds,
            clearedStageIds: clearedStageIds);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId);
        var players = eventFactory.Services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var top = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, 101),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.Equal(
            scenario.VisibleStageIdsWhenLocked.Select(stageId => stageId.ToString()),
            protocol.DecryptResponseBody(top, session.CryptoKey)["user_stages"]!
                .AsArray()
                .Select(stage => stage!["stage_id"]!.GetValue<string>()));

        var start = await protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            session.CryptoKey,
            NativeEventBattleStartBody(session, scenario.StageId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);
        Assert.Equal("battle_start_stage_locked", RequiredErrorCode(start));
    }

    [Theory]
    [MemberData(
        nameof(P1EventStageScenarios.UnlockSuccessCases),
        MemberType = typeof(P1EventStageScenarios))]
    public async Task EventTopShowsP1SuccessorStageWhenRequiredBattleClearExistsWithEmptyStoryProgress(
        P1EventStageScenario scenario)
    {
        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101,
            publishedStageIds: PublishedEventOneStageIds,
            clearedStageIds: new HashSet<int>(scenario.ClearedStageIdsWhenUnlocked));
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var top = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, 101),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.Equal(
            scenario.PublishedStageIds.Select(stageId => stageId.ToString()),
            protocol.DecryptResponseBody(top, session.CryptoKey)["user_stages"]!
                .AsArray()
                .Select(stage => stage!["stage_id"]!.GetValue<string>()));
    }

    [Theory]
    [MemberData(
        nameof(P1EventStageScenarios.PostStageFiveUnlockSuccessCases),
        MemberType = typeof(P1EventStageScenarios))]
    public async Task EventTopProjectsEachPostStageFiveCandidateAfterItsPersistedBattlePrerequisite(
        P1EventStageScenario scenario)
    {
        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101,
            enableEventStageBattles: true,
            tenStageCandidate: true,
            publishedStageIds: P1EventStageScenarios.FirstTen.Select(row => row.StageId).ToArray(),
            clearedStageIds: new HashSet<int>(scenario.ClearedStageIdsWhenUnlocked));
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId);
        var players = eventFactory.Services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var top = await protocol.PostEncryptedAsync(
            "/api0000/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, 101),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.Equal(
            scenario.PublishedStageIds.Select(stageId => stageId.ToString()),
            protocol.DecryptResponseBody(top, session.CryptoKey)["user_stages"]!
                .AsArray()
                .Select(stage => stage!["stage_id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task EventTopRejectsMalformedBodiesAndTheDefaultClosedGate()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var malformedBody = NativeEventTopBody(session, 101);
        malformedBody["unexpected"] = true;
        var malformed = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            malformedBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_event_top_body",
            RequiredErrorCode(malformed));

        var disabled = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, 101),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, disabled.StatusCode);
        Assert.Equal("event_top_disabled", RequiredErrorCode(disabled));
    }

    [Fact]
    public async Task EventTopRejectsInactiveSchedules()
    {
        using var inactiveFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101,
            startsAt: "2026-09-01T00:00:00+08:00",
            endsAt: "2026-10-01T00:00:00+08:00");
        using var inactiveClient = inactiveFactory.CreateClient();
        var inactiveProtocol = new ProtocolTestClient(inactiveClient);
        var inactiveSession = await EstablishSessionAsync(inactiveProtocol, "/api");

        var inactive = await inactiveProtocol.PostEncryptedAsync(
            "/api/event/top",
            inactiveSession.CryptoKey,
            NativeEventTopBody(inactiveSession, 101),
            inactiveSession.UserId,
            inactiveSession.AccessToken,
            inactiveSession.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, inactive.StatusCode);
        Assert.Equal("event_top_not_active", RequiredErrorCode(inactive));

        using var activeFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101);
        using var activeClient = activeFactory.CreateClient();
        var activeProtocol = new ProtocolTestClient(activeClient);
        var activeSession = await EstablishSessionAsync(activeProtocol, "/api");

        var nonActiveTopGroup = await activeProtocol.PostEncryptedAsync(
            "/api/event/top",
            activeSession.CryptoKey,
            NativeEventTopBody(activeSession, 201),
            activeSession.UserId,
            activeSession.AccessToken,
            activeSession.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, nonActiveTopGroup.StatusCode);
        Assert.Equal(
            "event_top_group_not_active",
            RequiredErrorCode(nonActiveTopGroup));

    }

    [Fact]
    public void EventScheduleRejectsCatalogMismatchesAtStartup()
    {
        using var mismatchFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 999);

        var exception = Assert.Throws<InvalidOperationException>(
            () => mismatchFactory.CreateClient());

        Assert.Contains(
            "Configured event mapping (1, 999)",
            exception.Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventTopStrictlyRevalidatesTheSessionWhenTheGlobalCodecCheckIsRelaxed()
    {
        using var eventFactory = CreateEventTopFactory(
            factory,
            eventGroupId: 1,
            eventTopGroupId: 101,
            requireSessionId: false);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            NativeEventTopBody(session, 101),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("unauthorized", RequiredErrorCode(response));
    }

    private static WebApplicationFactory<Program> CreateEventTopFactory(
        WebApplicationFactory<Program> baseFactory,
        int eventGroupId,
        int eventTopGroupId,
        string startsAt = "2026-08-01T00:00:00+08:00",
        string endsAt = "2026-09-01T00:00:00+08:00",
        bool requireSessionId = true,
        bool enableEventStageBattles = false,
        bool tenStageCandidate = false,
        IReadOnlyCollection<int>? publishedStageIds = null,
        IReadOnlySet<int>? clearedStageIds = null,
        IReadOnlySet<int>? completedStoryEpisodeIds = null,
        IReadOnlyDictionary<int, BattleStageProgressState>? stageProgressById = null) =>
        baseFactory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:RequireSessionId", requireSessionId.ToString());
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
                builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
                builder.UseSetting("Events:ScheduleTime", "2026-08-10T12:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", eventTopGroupId.ToString());
                builder.UseSetting("Events:Definitions:0:EventGroupId", eventGroupId.ToString());
                builder.UseSetting("Events:Definitions:0:Key", $"event-{eventGroupId}");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", startsAt);
                builder.UseSetting("Events:Definitions:0:EndsAt", endsAt);
                builder.UseSetting("Events:Definitions:0:Enabled", "true");
                if (tenStageCandidate)
                {
                    builder.UseSetting(
                        "Events:NativeCombatLedgerFileName",
                        EventNativeCombatDependencyLedgerCatalog.TenStageFileName);
                    foreach (var (stageId, index) in new[] { 300001, 300002, 300003 }
                                 .Select((stageId, index) => (stageId, index)))
                    {
                        builder.UseSetting(
                            $"Events:Definitions:0:PublishedExhibitionStageIds:{index}",
                            stageId.ToString());
                    }
                    foreach (var (episodeId, index) in P1EventStageScenarios
                                 .TenStagePublishedEpisodeIds
                                 .Select((episodeId, index) => (episodeId, index)))
                    {
                        builder.UseSetting(
                            $"Events:Definitions:0:PublishedEpisodeIds:{index}",
                            episodeId.ToString());
                    }
                }
                if (enableEventStageBattles)
                {
                    builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                    builder.UseSetting("Quest:EnablePublishedStages", "true");
                    builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                    builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                    builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                    builder.UseSetting("Quest:EnableBattleSettlement", "true");
                    builder.UseSetting("Events:EnableEventStageBattles", "true");
                }
                foreach (var (stageId, index) in (publishedStageIds ?? []).Select(
                             (stageId, index) => (stageId, index)))
                {
                    builder.UseSetting(
                        $"Events:Definitions:0:PublishedStageIds:{index}",
                        stageId.ToString());
                }

                if (clearedStageIds is not null ||
                    completedStoryEpisodeIds is not null ||
                    stageProgressById is not null)
                {
                    builder.ConfigureServices(
                        services =>
                        {
                            services.RemoveAll<IStageProgressReader>();
                            services.RemoveAll<IStageMissionProgressReader>();
                            services.RemoveAll<IStoryStore>();
                            var progressReader = new FixedStageMissionProgressReader(
                                stageProgressById ??
                                new Dictionary<int, BattleStageProgressState>());
                            services.AddSingleton<IStageProgressReader>(
                                new FixedStageProgressReader(
                                    clearedStageIds ?? new HashSet<int>()));
                            services.AddSingleton<IStageMissionProgressReader>(
                                progressReader);
                            services.AddSingleton(progressReader);
                            services.AddSingleton<IStoryStore>(
                                new FixedStoryStore(
                                    completedStoryEpisodeIds ?? new HashSet<int>()));
                        });
                }
            });

    private static string RequiredErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static JsonObject NativeEventTopBody(
        SessionCredentials session,
        int eventTopGroupId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId),
            ["uuid"] = session.DeviceUuid,
            ["event_top_group_id"] = eventTopGroupId
        };

    private static JsonObject NativeEventBattleStartBody(
        SessionCredentials session,
        int stageId = 5001102) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = stageId,
            ["deck"] = new JsonArray
            {
                NativeBattleDeckPosition(1, 101),
                NativeBattleDeckPosition(3, 201)
            },
            ["prologue_unit_id"] = 101
        };

    private static JsonObject NativeBattleDeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                NativeBattleEquipment(1),
                NativeBattleEquipment(2),
                NativeBattleEquipment(3),
                NativeBattleEquipment(4)),
            ["mercenary"] = null
        };

    private static JsonObject NativeBattleEquipment(int slot) =>
        new() { ["slot"] = slot, ["auth_id"] = 0 };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"event-top-{Guid.NewGuid():N}";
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

    private sealed class FixedStageProgressReader(IReadOnlySet<int> clearedStageIds) :
        IStageProgressReader
    {
        private readonly IReadOnlySet<int> stageIds = new HashSet<int>(clearedStageIds);

        public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(stageIds);
        }
    }

    private sealed class FixedStageMissionProgressReader(
        IReadOnlyDictionary<int, BattleStageProgressState> stageProgressById) :
        IStageMissionProgressReader,
        IStageMissionProgressBatchReader
    {
        private readonly IReadOnlyDictionary<int, BattleStageProgressState> progressById =
            new Dictionary<int, BattleStageProgressState>(stageProgressById);

        public int BatchCallCount { get; private set; }

        public int SingleCallCount { get; private set; }

        public Task<BattleStageProgressState?> GetStageProgressAsync(
            long userId,
            int stageId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            SingleCallCount++;
            return Task.FromResult(
                progressById.TryGetValue(stageId, out var progress) ? progress : null);
        }

        public Task<IReadOnlyDictionary<int, BattleStageProgressState>> GetStageProgressAsync(
            long userId,
            IReadOnlyCollection<int> stageIds,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            BatchCallCount++;
            return Task.FromResult<IReadOnlyDictionary<int, BattleStageProgressState>>(
                progressById
                    .Where(entry => stageIds.Contains(entry.Key))
                    .ToDictionary(entry => entry.Key, entry => entry.Value));
        }
    }

    private sealed class FixedStoryStore(IReadOnlySet<int> completedEpisodeIds) : IStoryStore
    {
        private readonly IReadOnlySet<int> episodeIds = new HashSet<int>(completedEpisodeIds);

        public string ProviderName => "Fixed";

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<StoryChapter>> ListChaptersAsync(
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<StoryChapter>>([]);
        }

        public Task<StoryChapter?> GetChapterAsync(
            int chapterId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<StoryChapter?>(null);
        }

        public Task<StoryEpisode?> GetEpisodeAsync(
            int episodeId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<StoryEpisode?>(null);
        }

        public Task<IReadOnlyList<StoryProgress>> ListProgressAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var progress = episodeIds
                .Select(
                    episodeId => new StoryProgress(
                        userId,
                        episodeId,
                        Checkpoint: 0,
                        IsCompleted: true,
                        CompletedAt: null,
                        UpdatedAt: DateTimeOffset.UnixEpoch))
                .ToArray();
            return Task.FromResult<IReadOnlyList<StoryProgress>>(progress);
        }

        public Task<StoryProgress?> GetProgressAsync(
            long userId,
            int episodeId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<StoryProgress?>(
                episodeIds.Contains(episodeId)
                    ? new StoryProgress(
                        userId,
                        episodeId,
                        Checkpoint: 0,
                        IsCompleted: true,
                        CompletedAt: null,
                        UpdatedAt: DateTimeOffset.UnixEpoch)
                    : null);
        }

        public Task<StoryProgress> SaveProgressAsync(
            long userId,
            int episodeId,
            int checkpoint,
            bool completed,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The event top test store is read-only.");

        public Task<StoryProgress> CompleteEpisodeAsync(
            long userId,
            int episodeId,
            int checkpoint,
            PlayerAssetTransactionCommand? rewardTransaction,
            CancellationToken cancellationToken) =>
            throw new NotSupportedException("The event top test store is read-only.");
    }
}
