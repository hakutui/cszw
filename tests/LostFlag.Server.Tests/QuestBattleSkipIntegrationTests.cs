using System.Globalization;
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

public sealed class QuestBattleSkipIntegrationTests :
    IClassFixture<LostFlagFactory>
{
    private readonly WebApplicationFactory<Program> factory;

    public QuestBattleSkipIntegrationTests(LostFlagFactory factory)
    {
        // These tests exercise battle settlement, not account-registration gifts.
        this.factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {

            }));
    }

    [Fact]
    public async Task PreloadPublishesTheNativeSkipSettingsOnlyWhenTheFeatureIsEnabled()
    {
        using var disabledClient = factory.CreateClient();
        var disabledProtocol = new ProtocolTestClient(disabledClient);
        var disabledSession = await EstablishSessionAsync(disabledProtocol, "/api");
        var disabledPreload = await disabledProtocol.PostEncryptedAsync(
            "/api/user/preload",
            disabledSession.CryptoKey,
            new JsonObject(),
            disabledSession.UserId,
            disabledSession.AccessToken,
            disabledSession.SessionId);
        Assert.Equal(HttpStatusCode.OK, disabledPreload.StatusCode);
        Assert.Empty(ReadSkipSettings(
            disabledProtocol.DecryptResponseBody(disabledPreload, disabledSession.CryptoKey)));

        using var enabledFactory = CreateSkipFactory();
        using var enabledClient = enabledFactory.CreateClient();
        var enabledProtocol = new ProtocolTestClient(enabledClient);
        var enabledSession = await EstablishSessionAsync(enabledProtocol, "/api0000");
        var enabledPreload = await enabledProtocol.PostEncryptedAsync(
            "/api0000/user/preload",
            enabledSession.CryptoKey,
            new JsonObject(),
            enabledSession.UserId,
            enabledSession.AccessToken,
            enabledSession.SessionId);
        Assert.Equal(HttpStatusCode.OK, enabledPreload.StatusCode);
        var settings = ReadSkipSettings(
            enabledProtocol.DecryptResponseBody(enabledPreload, enabledSession.CryptoKey));
        Assert.Equal("30000006", settings["skip_ticket_item_id"]);
        Assert.Equal("10", settings["limit_skip_num"]);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DisabledSkipKeepsTheEncryptedCapturePathForTheExactNativeRequest(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var request = SkipBody(skipCount: 1);

        var response = await PostSkipAsync(protocol, prefix, session, request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "battle_capture_pending",
            Error(response, "code"));
        Assert.Equal(
            new[] { "stage_id", "deck_id", "skip_num" },
            request.Select(property => property.Key));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EnabledSkipRequiresTheStageToHaveBeenCleared(string prefix)
    {
        using var skipFactory = CreateSkipFactory();
        await PublishSkipReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await PostSkipAsync(protocol, prefix, session, SkipBody(skipCount: 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("battle_skip_locked", Error(response, "code"));
        Assert.Equal("通关并达成全部战果后才能跳过该关卡。", Error(response, "mes"));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task IncompleteMissionsRejectSkipWithoutSpendingOrRecordingSettlement(int missionMask)
    {
        using var skipFactory = CreateSkipFactory();
        await PublishSkipReleaseAsync(skipFactory.Services);
        var protocol = new ProtocolTestClient(skipFactory.CreateClient());
        var session = await EstablishSessionAsync(protocol, "/api");
        await ClearFirstStageAsync(protocol, "/api", session);
        CompleteHistoricalMissions(skipFactory.Services, session, QuestOptions.FirstNormalStageId, missionMask);
        await GrantSkipTicketsAsync(skipFactory.Services, session, amount: 2);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var store = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var beforeStamina = await store.GetStaminaAsync(userId, CancellationToken.None);
        var beforeAssets = await store.GetAssetsAsync(userId, CancellationToken.None);
        var beforeProgress = await store.GetStageProgressAsync(userId, QuestOptions.FirstNormalStageId, CancellationToken.None);
        var beforeLedger = await store.ListAssetLedgerAsync(userId, CancellationToken.None);

        var response = await PostSkipAsync(protocol, "/api", session, SkipBody(skipCount: 1));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("battle_skip_locked", Error(response, "code"));
        Assert.Equal(beforeStamina, await store.GetStaminaAsync(userId, CancellationToken.None));
        var afterAssets = await store.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(beforeAssets.SkillPoints, afterAssets.SkillPoints);
        Assert.Equal(beforeAssets.Items, afterAssets.Items);
        Assert.Equal(beforeProgress, await store.GetStageProgressAsync(userId, QuestOptions.FirstNormalStageId, CancellationToken.None));
        Assert.Equal(beforeLedger, await store.ListAssetLedgerAsync(userId, CancellationToken.None));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ChapterTwoBossCanBeSkippedAfterDirectClearWithoutEarlierStages(
        string prefix)
    {
        using var skipFactory = CreateSkipFactory(configure: builder =>
        {
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IStageMissionProgressReader>();
                services.AddSingleton<IStageMissionProgressReader>(serviceProvider =>
                    new CompletedStageProgressReader(
                        serviceProvider.GetRequiredService<IBattleSettlementStore>(),
                        QuestOptions.EighthNormalStageId));
            });
        });
        await PublishSkipReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var skippedStageIds = Enumerable.Range(110110201, 7).ToArray();
        foreach (var stageId in skippedStageIds)
        {
            Assert.Null(await skipFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .GetStageProgressAsync(userId, stageId, CancellationToken.None));
        }

        var start = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = userId,
                ["uuid"] = session.DeviceUuid,
                ["stage_id"] = QuestOptions.Q208NormalStageId,
                ["deck"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["pos"] = 1,
                        ["unit_id"] = 101,
                        ["equipments"] = new JsonArray(
                            Enumerable.Range(1, 4).Select(Equipment).ToArray()),
                        ["mercenary"] = null
                    },
                    new JsonObject
                    {
                        ["pos"] = 3,
                        ["unit_id"] = 201,
                        ["equipments"] = new JsonArray(
                            Enumerable.Range(1, 4).Select(Equipment).ToArray()),
                        ["mercenary"] = null
                    }
                },
                ["prologue_unit_id"] = 101
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var finishBody = new JsonObject
        {
            ["user_id"] = userId,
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
                new JsonObject { ["pos"] = 2, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }
            },
            ["summoned_units"] = new JsonArray(),
            ["skip_stage_ids"] = new JsonArray(
                skippedStageIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())
        };
        var finish = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            finishBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);

        foreach (var stageId in skippedStageIds)
        {
            var progress = await skipFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .GetStageProgressAsync(userId, stageId, CancellationToken.None);
            Assert.True(progress?.IsCleared);
            Assert.Equal(FirstNormalStageSettlementPolicy.EvaluateMissionMask(2), progress?.MissionMask);
        }

        CompleteHistoricalMissions(skipFactory.Services, session, QuestOptions.Q208NormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, session, amount: 1);
        var skip = await PostSkipAsync(
            protocol,
            prefix,
            session,
            SkipBody(skipCount: 1, stageId: QuestOptions.Q208NormalStageId));
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SingleSkipSettlesNativeResponseAndPersistsGrowthDropsAndTicketDebit(
        string prefix)
    {
        using var skipFactory = CreateSkipFactory();
        await PublishSkipReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await ClearFirstStageAsync(protocol, prefix, session);
        CompleteHistoricalMissions(skipFactory.Services, session, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, session, amount: 5);

        var response = await PostSkipAsync(protocol, prefix, session, SkipBody(skipCount: 1));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertNativeResponseOrder(body);
        Assert.Equal("24", body["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("24", body["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("24", body["reward"]!["skill_point"]!.GetValue<string>());
        Assert.Equal("40", body["before_user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal("34", body["user_status"]!["stamina"]!.GetValue<string>());
        Assert.NotEqual(
            body["before_user_units"]!.ToJsonString(),
            body["user_units"]!.ToJsonString());
        Assert.Equal(4L, ItemAmount(body["user_items"]!.AsArray(), 30_000_006));

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var progress = await settlement.GetStageProgressAsync(
            userId,
            QuestOptions.FirstNormalStageId,
            CancellationToken.None);
        Assert.Equal(2, Assert.IsType<BattleStageProgressState>(progress).ClearCount);

        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.True(ticket!.IsCompleted);
        Assert.NotNull(ticket.DropSnapshot);
        Assert.True(
            OrdinaryBattleDropSnapshotPolicy.IsComplete(
                ticket.DropSnapshot!,
                QuestOptions.FirstNormalStageId,
                skipFactory.Services.GetRequiredService<OrdinaryMainlineDropCatalog>()));

        var assets = await skipFactory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(4L, assets.Items.Single(item => item.ItemId == 30_000_006).Amount);
        var debit = Assert.Single(
            await settlement.ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == "battle_skip_ticket");
        Assert.Equal(30_000_006, debit.AssetId);
        Assert.Equal(-1, debit.Delta);
    }

    [Fact]
    public async Task MultiSkipAggregatesTheNativeResponseAndOperationIdReplayDoesNotSettleTwice()
    {
        using var skipFactory = CreateSkipFactory();
        await PublishSkipReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        await ClearFirstStageAsync(protocol, "/api0000", session);
        CompleteHistoricalMissions(skipFactory.Services, session, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, session, amount: 5);
        var request = SkipBody(skipCount: 2);
        var operationId = Guid.NewGuid().ToString("D");

        var first = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            request,
            operationId);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        var replay = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            request.DeepClone().AsObject(),
            operationId);
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        AssertNativeResponseOrder(firstBody);
        Assert.Equal("48", firstBody["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("48", firstBody["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("48", firstBody["reward"]!["skill_point"]!.GetValue<string>());
        Assert.Equal("28", firstBody["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal(3L, ItemAmount(firstBody["user_items"]!.AsArray(), 30_000_006));
        Assert.Equal(firstBody.ToJsonString(), replayBody.ToJsonString());
        var rewards = firstBody["rewards"]!
            .AsArray()
            .Select(reward => reward!.ToJsonString())
            .ToArray();
        Assert.NotEmpty(rewards);
        Assert.Equal(0, rewards.Length % 2);
        var rewardsPerRun = rewards.Length / 2;
        Assert.Equal(rewards[..rewardsPerRun], rewards[rewardsPerRun..]);

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var progress = await settlement.GetStageProgressAsync(
            userId,
            QuestOptions.FirstNormalStageId,
            CancellationToken.None);
        Assert.Equal(3, Assert.IsType<BattleStageProgressState>(progress).ClearCount);
        var debits = (await settlement.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == "battle_skip_ticket")
            .ToArray();
        var debit = Assert.Single(debits);
        Assert.Equal(-2, debit.Delta);
        Assert.Equal(30_000_006, debit.AssetId);

        var conflict = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            SkipBody(skipCount: 1),
            operationId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal("battle_skip_replay_conflict", Error(conflict, "code"));
    }

    [Fact]
    public async Task IdenticalNativeRequestsWithoutAnOperationIdEachSettleIndependently()
    {
        using var skipFactory = CreateSkipFactory();
        await PublishSkipReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await ClearFirstStageAsync(protocol, "/api", session);
        CompleteHistoricalMissions(skipFactory.Services, session, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, session, amount: 5);
        var request = SkipBody(skipCount: 1);

        var first = await PostSkipAsync(protocol, "/api", session, request);
        var second = await PostSkipAsync(
            protocol,
            "/api",
            session,
            request.DeepClone().AsObject());

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondBody = protocol.DecryptResponseBody(second, session.CryptoKey);
        Assert.Equal("28", secondBody["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal(3L, ItemAmount(secondBody["user_items"]!.AsArray(), 30_000_006));

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var progress = await settlement.GetStageProgressAsync(
            userId,
            QuestOptions.FirstNormalStageId,
            CancellationToken.None);
        Assert.Equal(3, Assert.IsType<BattleStageProgressState>(progress).ClearCount);
        Assert.Equal(
            2,
            (await settlement.ListAssetLedgerAsync(userId, CancellationToken.None))
                .Count(entry => entry.SourceKind == "battle_skip_ticket"));
    }

    [Fact]
    public async Task EnabledSkipRejectsFieldsOutsideTheNativeRequestShape()
    {
        using var skipFactory = CreateSkipFactory();
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var request = SkipBody(skipCount: 1);
        // user_id is part of the native request shape, not outside it: the client
        // appends it to every body. An unknown key is what has to be rejected.
        request["unexpected_field"] = 1;

        var response = await PostSkipAsync(protocol, "/api", session, request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_battle_skip_body", Error(response, "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InsufficientTicketsAndStaminaReturnRecoverableNativeNotices(string prefix)
    {
        using var skipFactory = CreateSkipFactory();
        await PublishSkipReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var ticketSession = await EstablishSessionAsync(protocol, prefix);
        await ClearFirstStageAsync(protocol, prefix, ticketSession);
        CompleteHistoricalMissions(skipFactory.Services, ticketSession, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, ticketSession, amount: 5);
        var insufficientTickets = await PostSkipAsync(
            protocol,
            prefix,
            ticketSession,
            SkipBody(skipCount: 6));

        AssertSkipNotice(protocol, insufficientTickets, ticketSession, "battle_skip_ticket_insufficient");
        Assert.Equal("扫荡券不足，请补充扫荡券或减少扫荡次数。", Error(insufficientTickets, "mes"));

        var staminaSession = await EstablishSessionAsync(protocol, prefix);
        await ClearFirstStageAsync(protocol, prefix, staminaSession);
        CompleteHistoricalMissions(skipFactory.Services, staminaSession, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, staminaSession, amount: 10);
        var insufficientStamina = await PostSkipAsync(
            protocol,
            prefix,
            staminaSession,
            SkipBody(skipCount: 10));

        AssertSkipNotice(protocol, insufficientStamina, staminaSession, "battle_insufficient_stamina");
        Assert.Equal("体力不足，无法完成本次扫荡。请恢复体力或减少扫荡次数。", Error(insufficientStamina, "mes"));
    }

    private static void AssertSkipNotice(
        ProtocolTestClient protocol, ProtocolHttpResponse response,
        SessionCredentials session, string reason)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("4200", Error(response, "code"));
        Assert.Equal("扫荡未完成", Error(response, "cap"));
        Assert.Equal(reason, Error(response, "reason"));
        var button = Assert.Single(response.Envelope["error"]!["btns"]!.AsArray());
        Assert.Equal("50", button!["type"]!.GetValue<string>());
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(reason, body["lostflag_error_reason"]!.GetValue<string>());
        Assert.False(body.ContainsKey("reward"));
    }

    [Fact]
    public async Task SkipDrawingsUseRealDeadlinesAndReuseDiscardedSlots()
    {
        var random = new DrawingRandomSource();
        using var skipFactory = CreateSkipFactory(random);
        await PublishSkipReleaseAsync(skipFactory.Services);
        var p = new ProtocolTestClient(skipFactory.CreateClient());
        var s = await EstablishSessionAsync(p, "/api");
        await ClearFirstStageAsync(p, "/api", s);
        CompleteHistoricalMissions(skipFactory.Services, s, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, s, amount: 5);
        var store = skipFactory.Services.GetRequiredService<IExpeditionStore>();
        var userId = long.Parse(s.UserId, CultureInfo.InvariantCulture);
        var existing = (await store.ListAsync(userId, DateTimeOffset.UtcNow, CancellationToken.None)).Select(d => d.AuthId).ToHashSet();
        random.Drawings(3);
        Assert.Equal(HttpStatusCode.OK, (await PostSkipAsync(p, "/api", s, SkipBody(2), "expiry-drawings-two")).StatusCode);
        var drawings = (await store.ListAsync(userId, DateTimeOffset.UtcNow, CancellationToken.None))
            .Where(d => !existing.Contains(d.AuthId)).ToArray();
        Assert.Equal(2, drawings.Length);
        Assert.All(drawings, d =>
        {
            Assert.Equal(ExpeditionLifecycleStatus.Before, d.Status);
            Assert.Equal(ExpeditionRequestCompatibilityPolicy.Revision, d.RequestRevision);
            Assert.Equal(d.ReceivedAtUtc.AddDays(1), d.OrderAvailableAtUtc);
        });
        await store.DiscardAsync(new(userId, drawings[0].AuthId, false, DateTimeOffset.UtcNow, null, _ => "{}"), CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, (await PostSkipAsync(p, "/api", s, SkipBody(1), "expiry-drawings-three")).StatusCode);
        var remaining = await store.ListAsync(userId, DateTimeOffset.UtcNow, CancellationToken.None);
        var last = Assert.Single(remaining, d => !existing.Contains(d.AuthId) && drawings.All(old => old.AuthId != d.AuthId));
        Assert.Equal(drawings[0].Position, last.Position);
        Assert.Equal(last.ReceivedAtUtc.AddDays(1), last.OrderAvailableAtUtc);
        Assert.Equal(0, random.Remaining);
    }

    private WebApplicationFactory<Program> CreateSkipFactory(
        IOrdinaryBattleDropRandomSource? random = null,
        Action<IWebHostBuilder>? configure = null) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                builder.UseSetting("Quest:EnableBattleSkip", "true");
                if (random is not null) builder.UseSetting("LostFlag:CompatibilityServerTime", DateTimeOffset.UtcNow.ToString("O"));
                builder.ConfigureTestServices(
                    services =>
                    {
                        services.RemoveAll<IOrdinaryBattleDropRandomSource>();
                        services.AddSingleton<IOrdinaryBattleDropRandomSource>(
                            random ?? new ZeroDropRandomSource());
                    });
                configure?.Invoke(builder);
            });

    private static async Task<JsonObject> ClearFirstStageAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var start = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["stage_id"] = QuestOptions.FirstNormalStageId,
                ["deck"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["pos"] = 1,
                        ["unit_id"] = 101,
                        ["equipments"] = new JsonArray
                        {
                            Equipment(1), Equipment(2), Equipment(3), Equipment(4)
                        },
                        ["mercenary"] = null
                    },
                    new JsonObject
                    {
                        ["pos"] = 3,
                        ["unit_id"] = 201,
                        ["equipments"] = new JsonArray
                        {
                            Equipment(1), Equipment(2), Equipment(3), Equipment(4)
                        },
                        ["mercenary"] = null
                    }
                },
                ["prologue_unit_id"] = 101
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var finish = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            new JsonObject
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
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        return protocol.DecryptResponseBody(finish, session.CryptoKey);
    }

    // Model previously completed missions without changing the roster, reward ledgers, or clear count.
    private static void CompleteHistoricalMissions(
        IServiceProvider services,
        SessionCredentials session,
        int stageId,
        int missionMask = 7)
    {
        var store = services.GetRequiredService<InMemoryBattleSettlementStore>();
        var field = typeof(InMemoryBattleSettlementStore).GetField(
            "stageProgress",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(field);
        var progress = Assert.IsType<Dictionary<
            (long UserId, int StageId),
            (int ClearCount, int MissionMask, DateTimeOffset FirstClearedAt, DateTimeOffset UpdatedAt)>>(
            field!.GetValue(store));
        var key = (long.Parse(session.UserId, CultureInfo.InvariantCulture), stageId);
        Assert.True(progress.TryGetValue(key, out var current));
        progress[key] = (current.ClearCount, missionMask, current.FirstClearedAt, current.UpdatedAt);
    }

    private static JsonObject Equipment(int slot) =>
        new()
        {
            ["slot"] = slot,
            ["auth_id"] = 0
        };

    private static async Task GrantSkipTicketsAsync(
        IServiceProvider services,
        SessionCredentials session,
        long amount)
    {
        var operation = Guid.NewGuid().ToString("N");
        var result = await services.GetRequiredService<InMemoryBattleSettlementStore>().TransactAsync(
            new PlayerAssetTransactionCommand(
                long.Parse(session.UserId, CultureInfo.InvariantCulture), operation, operation, "skip_fixture", 1,
                [new PlayerAssetMutation(2201, 30_000_006, amount)], "{}", DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static Task PublishSkipReleaseAsync(IServiceProvider services) =>
        services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"battle-skip-{Guid.NewGuid():N}",
            "activity-test",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None,
            mainlineRevision: MainlineReleaseCatalog.Revision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);

    private static Task<ProtocolHttpResponse> PostSkipAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body,
        string? operationId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_skip",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static JsonObject SkipBody(int skipCount, int stageId = QuestOptions.FirstNormalStageId) =>
        new()
        {
            ["stage_id"] = stageId,
            ["deck_id"] = 1,
            ["skip_num"] = skipCount
        };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"battle-skip-{Guid.NewGuid():N}";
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

    private static string Error(ProtocolHttpResponse response, string property) =>
        response.Envelope["error"]!.AsObject()[property]!.GetValue<string>();

    private static long ItemAmount(JsonArray items, long itemId)
    {
        var item = items
            .Select(value => value!.AsObject())
            .Single(value => value["item_id"]!.GetValue<string>() ==
                itemId.ToString(CultureInfo.InvariantCulture));
        return long.Parse(item["item_num"]!.GetValue<string>(), CultureInfo.InvariantCulture);
    }

    private static IReadOnlyDictionary<string, string> ReadSkipSettings(JsonObject preload) =>
        preload["game_settings"]!
            .AsArray()
            .Select(node => node!.AsObject())
            .Where(setting =>
                setting["key_category"]!.GetValue<string>() is
                    "skip_ticket_item_id" or "limit_skip_num")
            .ToDictionary(
                setting => setting["key_category"]!.GetValue<string>(),
                setting => setting["value"]!.GetValue<string>(),
                StringComparer.Ordinal);

    private static void AssertNativeResponseOrder(JsonObject body)
    {
        Assert.Equal(
            new[]
            {
                "reward",
                "rewards",
                "user_status",
                "before_user_status",
                "before_user_units",
                "user_units",
                "user_items",
                "stage_mission_statuses",
                "released_stage_ids",
                "released_episode_ids",
                "is_first_clear",
                "skipped_stage_info",
                "extends_rewards",
                "opened_event_ids"
            },
            body.Select(property => property.Key));
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class CompletedStageProgressReader(
        IStageMissionProgressReader inner,
        int completedStageId) : IStageMissionProgressReader
    {
        public Task<BattleStageProgressState?> GetStageProgressAsync(
            long userId,
            int stageId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return stageId == completedStageId
                ? Task.FromResult<BattleStageProgressState?>(
                    new BattleStageProgressState(
                        completedStageId,
                        ClearCount: 1,
                        MissionMask: 1))
                : inner.GetStageProgressAsync(userId, stageId, cancellationToken);
        }
    }

    private sealed class ZeroDropRandomSource : IOrdinaryBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => 0;
    }

    private sealed class DrawingRandomSource : IOrdinaryBattleDropRandomSource
    {
        private readonly Queue<int> values = new();
        public int Remaining => values.Count;
        public void Drawings(int count)
        {
            foreach (var value in Enumerable.Range(0, count).SelectMany(_ => new[] { 0, 39, 0, 50, 0, 0, 5 })) values.Enqueue(value);
        }
        public int GetInt32(int exclusiveUpperBound) => values.Count == 0 ? 0 : values.Dequeue();
    }
}
