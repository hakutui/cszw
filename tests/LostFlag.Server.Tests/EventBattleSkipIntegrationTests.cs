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
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventBattleSkipIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const int EventGroupId = 1;
    private const int EventTopGroupId = 101;
    private const int StageId = 5001101;
    private const int SecondStageId = 5001102;
    private const int LastEventStageId = 5001115;
    private const int HighDifficultyStageId = LastEventStageId;
    private const int UnpublishedStageId = 5001106;
    private const int SecondStageStoryPrerequisiteId = 30010004;
    private const int StaminaCost = 10;
    private const int StaminaRecoveryItemId = 1000004;
    private const int NormalEventMaterialItemId = 3000001;
    private const int HardEventMaterialItemId = 3000002;
    private static readonly int[] PublishedStageIds =
        [5001101, 5001102, 5001103, 5001104, 5001105];
    private static readonly int[] AllEventStageIds =
        Enumerable.Range(StageId, LastEventStageId - StageId + 1).ToArray();
    private static readonly int[] AllEventEpisodeIds =
        Enumerable.Range(30010001, 18).ToArray();
    private static readonly int[] AllEventExhibitionStageIds =
        [300001, 300002, 300003, 300004];
    private static readonly TimeProvider EventClock = new FixedTimeProvider(
        new DateTimeOffset(2026, 9, 10, 4, 5, 0, TimeSpan.Zero));

    [Theory]
    [InlineData("/api", 1, 101, 5001101, 15)]
    [InlineData("/api0000", 1, 101, 5001101, 15)]
    [InlineData("/api", 2, 201, 5002101, 9)]
    [InlineData("/api0000", 2, 201, 5002101, 9)]
    [InlineData("/api", 3, 303, 5003101, 15)]
    [InlineData("/api0000", 3, 303, 5003101, 15)]
    [InlineData("/api", 5, 501, 5005101, 15)]
    [InlineData("/api0000", 5, 501, 5005101, 15)]
    public async Task EventDefeatUsesFrozenEnemiesReleasesStaminaAndAllowsRetry(
        string prefix, int groupId, int topGroupId, int stageId, int stageCount)
    {
        using var eventFactory = CreateEventSkipFactory(
            publishedStageIds: Enumerable.Range(stageId, stageCount).ToArray(),
            useLaunchStageClosure: true, eventGroupId: groupId, eventTopGroupId: topGroupId);
        await PublishContentReleaseAsync(eventFactory.Services);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(eventFactory.Services, session);
        var settlement = eventFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var before = await ReadStateAsync(eventFactory.Services, userId, stageId, groupId);
        var startBody = new JsonObject
        {
            ["user_id"] = userId, ["uuid"] = session.DeviceUuid, ["stage_id"] = stageId,
            ["deck"] = BattleDeck(), ["prologue_unit_id"] = 101
        };
        async Task<ProtocolHttpResponse> Post(string action, JsonObject body) =>
            await protocol.PostEncryptedAsync($"{prefix}/quest/{action}", session.CryptoKey,
                body, session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, (await Post("battle_start", startBody)).StatusCode);
        var ticket = Assert.IsType<BattleTicketSnapshot>(await settlement.GetTicketAsync(
            userId, session.SessionId, EventClock.GetUtcNow(), CancellationToken.None));
        var failedUnits = BattleSurvivors(false);
        foreach (var unit in failedUnits) unit!["hp"] = 0;
        var defeat = new JsonObject
        {
            ["user_id"] = userId, ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 2, ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
            ["units"] = failedUnits,
            ["enemies"] = new JsonArray(ticket.EventCombatSnapshot!.EnemySlots
                .Where(slot => slot.EnemyId != 0).Select(slot => (JsonNode?)new JsonObject
                { ["pos"] = slot.Position, ["hp"] = 100 }).ToArray()),
            ["summoned_units"] = new JsonArray()
        };
        var response = await Post("battle_finish", defeat);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("0", body["is_first_clear"]!.GetValue<string>());
        Assert.Empty(body["rewards"]!.AsArray());
        Assert.Empty(body["released_stage_ids"]!.AsArray());
        Assert.Null(body["extends_rewards"]);
        Assert.Equal(0, (await settlement.GetStaminaAsync(userId, CancellationToken.None)).ReservedStamina);
        var after = await ReadStateAsync(eventFactory.Services, userId, stageId, groupId);
        Assert.Equal(before with { LastTicketId = ticket.TicketId }, after);
        var replay = await Post("battle_finish", defeat.DeepClone().AsObject());
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(after, await ReadStateAsync(eventFactory.Services, userId, stageId, groupId));
        Assert.Equal(HttpStatusCode.OK, (await Post("battle_start", startBody.DeepClone().AsObject())).StatusCode);
        var retry = Assert.IsType<BattleTicketSnapshot>(await settlement.GetTicketAsync(
            userId, session.SessionId, EventClock.GetUtcNow(), CancellationToken.None));
        Assert.NotEqual(ticket.TicketId, retry.TicketId);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ProfileCanDisableSweepWithoutSpendingAssets(string prefix)
    {
        var profile = EventActivityProfileCatalog.Default.GetRequired(1) with { SupportsSweep = false };
        using var eventFactory = CreateEventSkipFactory(activityProfiles: new EventActivityProfileCatalog([profile]));
        await PublishContentReleaseAsync(eventFactory.Services);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(eventFactory.Services, session);
        await ClearFirstEventStageAsync(eventFactory.Services, protocol, prefix, session);
        CompleteHistoricalMissions(eventFactory.Services, session, StageId);
        await GrantSkipTicketsAsync(eventFactory.Services, userId, 2);
        await AssertRejectedWithoutMutationAsync(eventFactory.Services, userId, StageId,
            () => PostSkipAsync(protocol, prefix, session, SkipBody(StageId, 1)),
            "battle_skip_stage_unavailable");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task StartedBattleFreezesProfilePointsAndNextBattleUsesChangedConfiguration(string prefix)
    {
        var bonuses = new Dictionary<int, int> { [901] = 25 };
        var profile = EventActivityProfileCatalog.Default.GetRequired(1) with
        {
            UnitPointBonusPercent = bonuses,
            EquipmentPointBonusPercent = new Dictionary<long, int>()
        };
        using var eventFactory = CreateEventSkipFactory(activityProfiles: new EventActivityProfileCatalog([profile]));
        await PublishContentReleaseAsync(eventFactory.Services);
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(eventFactory.Services, session);

        var first = await ClearFirstEventStageAsync(eventFactory.Services, protocol, prefix, session,
            afterStart: () => bonuses[901] = 100);
        Assert.Equal("15", RequiredString(first["extends_rewards"]!["event_point"]!.AsObject(), "stage_reward"));
        Assert.Equal("3", RequiredString(first["extends_rewards"]!["event_point"]!.AsObject(), "effective_reward"));
        var second = await ClearFirstEventStageAsync(eventFactory.Services, protocol, prefix, session);
        Assert.Equal("15", RequiredString(second["extends_rewards"]!["event_point"]!.AsObject(), "stage_reward"));
        Assert.Equal("15", RequiredString(second["extends_rewards"]!["event_point"]!.AsObject(), "effective_reward"));
        Assert.Equal(new PlayerEventProgressState(1, 48, 48),
            await eventFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .GetEventProgressAsync(userId, 1, CancellationToken.None));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task IncompleteMissionsRejectSkipWithoutSpendingOrRecordingSettlement(int missionMask)
    {
        using var skipFactory = CreateEventSkipFactory();
        await PublishContentReleaseAsync(skipFactory.Services);
        var protocol = new ProtocolTestClient(skipFactory.CreateClient());
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(skipFactory.Services, session);
        await ClearFirstEventStageAsync(skipFactory.Services, protocol, "/api", session);
        CompleteHistoricalMissions(skipFactory.Services, session, StageId, missionMask);
        await GrantSkipTicketsAsync(skipFactory.Services, userId, amount: 2);

        await AssertRejectedWithoutMutationAsync(
            skipFactory.Services, userId, StageId,
            () => PostSkipAsync(protocol, "/api", session, SkipBody(StageId, 1)),
            "battle_skip_locked");
    }

    [Fact]
    public async Task PublishedClearedEventSkipSettlesBonusGrowthWithoutMainlineDropsAndReplaysExactly()
    {
        using var skipFactory = CreateEventSkipFactory(
            dropRandom: new ThrowingDropRandomSource());
        await PublishContentReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(skipFactory.Services, session);

        var catalog = skipFactory.Services.GetRequiredService<RecoveredEventCatalog>();
        Assert.True(catalog.TryGetStage(StageId, out var stage));
        Assert.NotNull(stage);
        Assert.Equal(1, stage!.IsSkip);

        await ClearFirstEventStageAsync(
            skipFactory.Services,
            protocol,
            "/api0000",
            session);
        CompleteHistoricalMissions(skipFactory.Services, session, StageId);
        await GrantSkipTicketsAsync(skipFactory.Services, userId, amount: 5);
        var before = await ReadStateAsync(skipFactory.Services, userId, StageId);
        Assert.Equal(new BattleStageProgressState(StageId, 1, 7), before.Progress);
        Assert.Equal(30, before.CurrentStamina);
        Assert.Equal(5L, before.SkipTicketBalance);
        Assert.Equal(1L, before.NormalEventMaterialBalance);
        Assert.Equal(new PlayerEventProgressState(EventGroupId, 22, 22), before.EventProgress);

        var request = SkipBody(StageId, skipCount: 2);
        var operationId = $"event-battle-skip-{Guid.NewGuid():N}";
        var first = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            request,
            operationId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.Equal("84", RequiredString(firstBody["reward"]!.AsObject(), "user_exp"));
        Assert.Equal("80", RequiredString(firstBody["reward"]!.AsObject(), "unit_exp"));
        Assert.Equal("20", RequiredString(firstBody["reward"]!.AsObject(), "skill_point"));
        var dropRewards = firstBody["rewards"]!.AsArray();
        Assert.Equal(2, dropRewards.Count);
        Assert.All(
            dropRewards,
            reward => AssertBattleReward(
                reward,
                "50",
                FirstNormalStageSettlementPolicy.ItemAssortmentType.ToString(
                    CultureInfo.InvariantCulture),
                NormalEventMaterialItemId.ToString(CultureInfo.InvariantCulture),
                "1"));
        Assert.Equal("30", RequiredString(firstBody["before_user_status"]!.AsObject(), "stamina"));
        Assert.Equal("10", RequiredString(firstBody["user_status"]!.AsObject(), "stamina"));
        Assert.Equal(3L, ItemAmount(firstBody["user_items"]!.AsArray(), OrdinaryBattleSkipPolicy.SkipTicketItemId));
        Assert.Equal(
            "30",
            RequiredString(firstBody["extends_rewards"]!["event_point"]!.AsObject(), "stage_reward"));
        Assert.Equal(
            "14",
            RequiredString(firstBody["extends_rewards"]!["event_point"]!.AsObject(), "effective_reward"));
        var userEvent = Assert.Single(firstBody["user_events"]!.AsArray())!.AsObject();
        Assert.Equal("1", RequiredString(userEvent, "event_group_id"));
        Assert.Equal("66", RequiredString(userEvent, "event_point"));
        Assert.Equal("66", RequiredString(userEvent, "total_event_point"));
        Assert.Equal("extends_rewards", firstBody.ElementAt(firstBody.Count - 3).Key);
        Assert.Equal("user_events", firstBody.ElementAt(firstBody.Count - 2).Key);
        Assert.Equal("opened_event_ids", firstBody.Last().Key);

        var afterFirst = await ReadStateAsync(skipFactory.Services, userId, StageId);
        Assert.Equal(new BattleStageProgressState(StageId, 3, 7), afterFirst.Progress);
        Assert.Equal(before.CurrentStamina - (StaminaCost * 2), afterFirst.CurrentStamina);
        Assert.Equal(before.SkipTicketBalance - 2, afterFirst.SkipTicketBalance);
        Assert.Equal(before.NormalEventMaterialBalance + 2, afterFirst.NormalEventMaterialBalance);
        Assert.Equal(before.SkillPoints + 20, afterFirst.SkillPoints);
        Assert.Equal(new PlayerEventProgressState(EventGroupId, 66, 66), afterFirst.EventProgress);
        Assert.True(afterFirst.PlayerExperience != before.PlayerExperience ||
                    afterFirst.PlayerRank > before.PlayerRank);
        Assert.True(afterFirst.UnitExperienceTotal > before.UnitExperienceTotal);
        Assert.Equal(before.AssetLedgerCount + 5, afterFirst.AssetLedgerCount);
        Assert.Equal(before.RewardLedgerCount + 6, afterFirst.RewardLedgerCount);

        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            skipFactory.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
            CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.True(ticket!.IsCompleted);
        Assert.Equal(EventGroupId, ticket.EventGroupId);
        Assert.Equal(22, ticket.EventPointDelta);
        Assert.Null(ticket.CombatSnapshot);
        Assert.NotNull(ticket.DropSnapshot);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(
            ticket.DropSnapshot!,
            StageId,
            skipFactory.Services.GetRequiredService<EventBattleDropCatalog>()));
        Assert.True(EventBattleCombatSnapshotPolicy.IsComplete(ticket.EventCombatSnapshot, StageId));
        var ticketDebit = Assert.Single(
            await settlement.ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == "battle_skip_ticket");
        Assert.Equal(-2, ticketDebit.Delta);

        var replay = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            request.DeepClone().AsObject(),
            operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            firstBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(afterFirst, await ReadStateAsync(skipFactory.Services, userId, StageId));

        var conflict = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            SkipBody(StageId, skipCount: 1),
            operationId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal("battle_skip_replay_conflict", ErrorCode(conflict));
        Assert.Equal(afterFirst, await ReadStateAsync(skipFactory.Services, userId, StageId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MainlineSkipKeepsOrdinaryDropsAndDoesNotWriteEventRewards(
        string prefix)
    {
        using var skipFactory = CreateEventSkipFactory();
        await PublishContentReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(skipFactory.Services, session);
        await ClearFirstEventStageAsync(
            skipFactory.Services,
            protocol,
            prefix,
            session,
            QuestOptions.FirstNormalStageId);
        CompleteHistoricalMissions(skipFactory.Services, session, QuestOptions.FirstNormalStageId);
        await GrantSkipTicketsAsync(skipFactory.Services, userId, amount: 5);
        var before = await ReadStateAsync(
            skipFactory.Services,
            userId,
            QuestOptions.FirstNormalStageId);

        var response = await PostSkipAsync(
            protocol,
            prefix,
            session,
            SkipBody(QuestOptions.FirstNormalStageId, skipCount: 1));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("24", RequiredString(body["reward"]!.AsObject(), "user_exp"));
        Assert.Equal("24", RequiredString(body["reward"]!.AsObject(), "unit_exp"));
        Assert.Equal("24", RequiredString(body["reward"]!.AsObject(), "skill_point"));
        Assert.NotEmpty(body["rewards"]!.AsArray());
        Assert.True(body.ContainsKey("extends_rewards"));
        Assert.Null(body["extends_rewards"]);
        Assert.False(body.ContainsKey("user_events"));

        var after = await ReadStateAsync(
            skipFactory.Services,
            userId,
            QuestOptions.FirstNormalStageId);
        Assert.Equal(
            new BattleStageProgressState(QuestOptions.FirstNormalStageId, 2, 7),
            after.Progress);
        Assert.Equal(before.CurrentStamina - 6, after.CurrentStamina);
        Assert.Equal(before.SkipTicketBalance - 1, after.SkipTicketBalance);
        Assert.Equal(before.SkillPoints + 24, after.SkillPoints);
        Assert.True(after.PlayerExperience != before.PlayerExperience ||
                    after.PlayerRank > before.PlayerRank);
        Assert.True(after.UnitExperienceTotal > before.UnitExperienceTotal);
        Assert.Equal(before.EventProgress, after.EventProgress);

        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            skipFactory.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
            CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.True(ticket!.IsCompleted);
        Assert.Null(ticket.EventGroupId);
        Assert.Equal(0, ticket.EventPointDelta);
        Assert.NotNull(ticket.DropSnapshot);
        Assert.True(
            OrdinaryBattleDropSnapshotPolicy.IsComplete(
                ticket.DropSnapshot!,
                QuestOptions.FirstNormalStageId,
                skipFactory.Services.GetRequiredService<OrdinaryMainlineDropCatalog>()));
        var ticketDebit = Assert.Single(
            await settlement.ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == "battle_skip_ticket");
        Assert.Equal(-1, ticketDebit.Delta);
    }

    [Fact]
    public async Task EventSkipRequiresCandidateIsSkipPublicationAndFirstClearWithoutMutatingState()
    {
        using (var legacyFactory = CreateEventSkipFactory(
                   useCandidateCatalog: false))
        {
            await PublishContentReleaseAsync(legacyFactory.Services);
            using var client = legacyFactory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, "/api");
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await AssertRejectedWithoutMutationAsync(
                legacyFactory.Services,
                userId,
                StageId,
                () => PostSkipAsync(protocol, "/api", session, SkipBody(StageId, 1)),
                "battle_skip_stage_unavailable");
        }

        using (var unpublishedReleaseFactory = CreateEventSkipFactory())
        {
            using var client = unpublishedReleaseFactory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, "/api");
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await AssertRejectedWithoutMutationAsync(
                unpublishedReleaseFactory.Services,
                userId,
                StageId,
                () => PostSkipAsync(protocol, "/api", session, SkipBody(StageId, 1)),
                "content_release_mainline_unavailable");
        }

        using (var unpublishedStageFactory = CreateEventSkipFactory())
        {
            await PublishContentReleaseAsync(unpublishedStageFactory.Services);
            using var client = unpublishedStageFactory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, "/api0000");
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await AssertRejectedWithoutMutationAsync(
                unpublishedStageFactory.Services,
                userId,
                UnpublishedStageId,
                () => PostSkipAsync(
                    protocol,
                    "/api0000",
                    session,
                    SkipBody(UnpublishedStageId, 1)),
                "battle_skip_stage_unavailable");
        }

        using var unclearedFactory = CreateEventSkipFactory();
        await PublishContentReleaseAsync(unclearedFactory.Services);
        using var unclearedClient = unclearedFactory.CreateClient();
        var unclearedProtocol = new ProtocolTestClient(unclearedClient);
        var unclearedSession = await EstablishSessionAsync(unclearedProtocol, "/api");
        var unclearedUserId = long.Parse(unclearedSession.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(unclearedFactory.Services, unclearedSession);
        await GrantSkipTicketsAsync(unclearedFactory.Services, unclearedUserId, amount: 1);
        await AssertRejectedWithoutMutationAsync(
            unclearedFactory.Services,
            unclearedUserId,
            StageId,
            () => PostSkipAsync(
                unclearedProtocol,
                "/api",
                unclearedSession,
                SkipBody(StageId, 1)),
            "battle_skip_locked");
    }

    [Fact]
    public async Task EventSkipStillRequiresPreviousBattleAndTargetFirstClearWithoutMutatingState()
    {
        using (var missingBattleFactory = CreateEventSkipFactory(
                   publishedEpisodeIds: [SecondStageStoryPrerequisiteId]))
        {
            await PublishContentReleaseAsync(missingBattleFactory.Services);
            using var client = missingBattleFactory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, "/api");
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await AdvanceIntroductionAndSeedBonusDeckAsync(missingBattleFactory.Services, session);
            await missingBattleFactory.Services.GetRequiredService<IStoryStore>().SaveProgressAsync(
                userId,
                SecondStageStoryPrerequisiteId,
                checkpoint: 1,
                completed: true,
                cancellationToken: CancellationToken.None);

            await AssertRejectedWithoutMutationAsync(
                missingBattleFactory.Services,
                userId,
                SecondStageId,
                () => PostSkipAsync(
                    protocol,
                    "/api",
                    session,
                    SkipBody(SecondStageId, 1)),
                "battle_skip_locked");
        }

        using var unclearedTargetFactory = CreateEventSkipFactory(
            publishedEpisodeIds: [SecondStageStoryPrerequisiteId]);
        await PublishContentReleaseAsync(unclearedTargetFactory.Services);
        using var unclearedTargetClient = unclearedTargetFactory.CreateClient();
        var unclearedTargetProtocol = new ProtocolTestClient(unclearedTargetClient);
        var unclearedTargetSession = await EstablishSessionAsync(unclearedTargetProtocol, "/api0000");
        var unclearedTargetUserId = long.Parse(
            unclearedTargetSession.UserId,
            CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(
            unclearedTargetFactory.Services,
            unclearedTargetSession);
        await ClearFirstEventStageAsync(
            unclearedTargetFactory.Services,
            unclearedTargetProtocol,
            "/api0000",
            unclearedTargetSession);
        CompleteHistoricalMissions(unclearedTargetFactory.Services, unclearedTargetSession, StageId);

        await AssertRejectedWithoutMutationAsync(
            unclearedTargetFactory.Services,
            unclearedTargetUserId,
            SecondStageId,
            () => PostSkipAsync(
                unclearedTargetProtocol,
                "/api0000",
                unclearedTargetSession,
                SkipBody(SecondStageId, 1)),
            "battle_skip_locked");
    }

    [Fact]
    public async Task EventSkipBalanceFailuresDoNotWritePartialSettlement()
    {
        var eventDropRandom = new GuardedEventDropRandomSource();
        using var skipFactory = CreateEventSkipFactory(eventDropRandom: eventDropRandom);
        await PublishContentReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var ticketSession = await EstablishSessionAsync(protocol, "/api");
        var ticketUserId = long.Parse(ticketSession.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(skipFactory.Services, ticketSession);
        await ClearFirstEventStageAsync(
            skipFactory.Services,
            protocol,
            "/api",
            ticketSession);
        CompleteHistoricalMissions(skipFactory.Services, ticketSession, StageId);
        var ticketBefore = await ReadStateAsync(skipFactory.Services, ticketUserId, StageId);
        Assert.Equal(0L, ticketBefore.SkipTicketBalance);
        eventDropRandom.ResetAndThrow();
        var insufficientTickets = await PostSkipAsync(
            protocol,
            "/api",
            ticketSession,
            SkipBody(StageId, 1));
        Assert.Equal(HttpStatusCode.OK, insufficientTickets.StatusCode);
        Assert.Equal("4200", ErrorCode(insufficientTickets));
        Assert.Equal("battle_skip_ticket_insufficient", RequiredString(insufficientTickets.Envelope["error"]!.AsObject(), "reason"));
        Assert.Equal(ticketBefore, await ReadStateAsync(skipFactory.Services, ticketUserId, StageId));
        Assert.Equal(0, eventDropRandom.CallCount);

        eventDropRandom.ResetToMandatoryOnly();
        var staminaSession = await EstablishSessionAsync(protocol, "/api0000");
        var staminaUserId = long.Parse(staminaSession.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(skipFactory.Services, staminaSession);
        await ClearFirstEventStageAsync(
            skipFactory.Services,
            protocol,
            "/api0000",
            staminaSession);
        CompleteHistoricalMissions(skipFactory.Services, staminaSession, StageId);
        await GrantSkipTicketsAsync(skipFactory.Services, staminaUserId, amount: 10);
        var staminaBefore = await ReadStateAsync(skipFactory.Services, staminaUserId, StageId);
        Assert.Equal(30, staminaBefore.CurrentStamina);
        eventDropRandom.ResetAndThrow();
        var insufficientStamina = await PostSkipAsync(
            protocol,
            "/api0000",
            staminaSession,
            SkipBody(StageId, 4));
        Assert.Equal(HttpStatusCode.OK, insufficientStamina.StatusCode);
        Assert.Equal("4200", ErrorCode(insufficientStamina));
        Assert.Equal("battle_insufficient_stamina", RequiredString(insufficientStamina.Envelope["error"]!.AsObject(), "reason"));
        Assert.Equal(staminaBefore, await ReadStateAsync(skipFactory.Services, staminaUserId, StageId));
        Assert.Equal(0, eventDropRandom.CallCount);
    }

    [Theory]
    [InlineData("normal", 5001101, 10, 42, 40, 10, 15)]
    [InlineData("normal", 5001102, 12, 44, 48, 10, 15)]
    [InlineData("normal", 5001103, 12, 48, 48, 10, 15)]
    [InlineData("normal", 5001104, 13, 58, 52, 10, 20)]
    [InlineData("normal", 5001105, 14, 63, 56, 10, 20)]
    [InlineData("normal", 5001106, 15, 69, 60, 10, 20)]
    [InlineData("normal", 5001107, 16, 81, 64, 10, 25)]
    [InlineData("hard", 5001108, 16, 98, 80, 10, 25)]
    [InlineData("hard", 5001109, 16, 112, 80, 10, 25)]
    [InlineData("hard", 5001110, 16, 112, 80, 10, 30)]
    [InlineData("hard", 5001111, 16, 116, 80, 10, 30)]
    [InlineData("hard", 5001112, 18, 128, 90, 10, 35)]
    [InlineData("extreme", 5001113, 18, 141, 108, 10, 43)]
    [InlineData("extreme", 5001114, 18, 145, 108, 10, 43)]
    [InlineData("extreme", 5001115, 20, 159, 120, 10, 48)]
    public async Task EventOneDifficultyStagesFirstClearAndTwoSkipUseExactMasterRewards(
        string difficulty,
        int stageId,
        int staminaCost,
        int userExperience,
        int unitExperience,
        int skillPoints,
        int baseEventPoints)
    {
        var prerequisiteStageIds = AllEventStageIds
            .Where(candidate => candidate < stageId)
            .ToArray();
        using var skipFactory = CreateEventSkipFactory(
            publishedEpisodeIds: AllEventEpisodeIds,
            publishedExhibitionStageIds: AllEventExhibitionStageIds,
            publishedStageIds: AllEventStageIds,
            useLaunchStageClosure: true,
            seededClearedStageIds: prerequisiteStageIds);
        await PublishContentReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        Assert.Empty(await skipFactory.Services.GetRequiredService<IStoryStore>()
            .ListProgressAsync(userId, CancellationToken.None));
        await AdvanceIntroductionAndSeedBonusDeckAsync(
            skipFactory.Services,
            session,
            includeFourthSurvivor: true);

        var catalog = skipFactory.Services.GetRequiredService<RecoveredEventCatalog>();
        Assert.True(catalog.TryGetGroup(EventGroupId, out var group));
        Assert.NotNull(group);
        Assert.Equal(AllEventStageIds, group!.Stages.Select(stage => stage.StageId).ToArray());
        var selectedStage = Assert.Single(
            group.Stages,
            stage => stage.StageId == stageId);
        Assert.Equal(staminaCost, selectedStage.Cost);
        Assert.Equal(1, selectedStage.IsSkip);
        Assert.Equal(difficulty, EventStageDifficulty(stageId));

        var stagePolicy = skipFactory.Services.GetRequiredService<EventStageBattlePolicy>();
        var activeStage = Assert.IsType<ActiveEventStage>(
            await ResolveActiveForTestAsync(skipFactory.Services, stageId));
        Assert.True(await stagePolicy.IsUnlockedAsync(
            userId,
            activeStage,
            CancellationToken.None));

        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.Null(await settlement.GetStageProgressAsync(
            userId,
            stageId,
            CancellationToken.None));
        var eventMaterialItemId = EventMaterialItemId(stageId);
        var firstClearBody = await ClearFirstEventStageAsync(
            skipFactory.Services,
            protocol,
            "/api0000",
            session,
            stageId,
            includeFourthSurvivor: true);

        var effectiveEventPoints = checked(baseEventPoints + (baseEventPoints / 2));
        var firstClearTicket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            skipFactory.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
            CancellationToken.None);
        Assert.NotNull(firstClearTicket);
        var firstClearSnapshot = Assert.IsType<OrdinaryBattleDropSnapshot>(
            firstClearTicket!.DropSnapshot);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(
            firstClearSnapshot,
            stageId,
            skipFactory.Services.GetRequiredService<EventBattleDropCatalog>()));
        var firstClearDrop = Assert.Single(firstClearSnapshot.Grants);
        Assert.Equal(FirstNormalStageSettlementPolicy.ItemAssortmentType, firstClearDrop.AnyType);
        Assert.Equal((long)eventMaterialItemId, firstClearDrop.AnyId);
        Assert.Equal(1, firstClearDrop.AnyNum);
        Assert.Equal("1", RequiredString(firstClearBody, "is_first_clear"));
        var firstClearGrowth = firstClearBody["reward"]!.AsObject();
        Assert.Equal(
            (userExperience + 1000).ToString(CultureInfo.InvariantCulture),
            RequiredString(firstClearGrowth, "user_exp"));
        Assert.Equal(
            unitExperience.ToString(CultureInfo.InvariantCulture),
            RequiredString(firstClearGrowth, "unit_exp"));
        Assert.Equal(
            skillPoints.ToString(CultureInfo.InvariantCulture),
            RequiredString(firstClearGrowth, "skill_point"));
        Assert.Equal(
            ["50", "50", "50"],
            firstClearBody["stage_mission_statuses"]!.AsArray()
                .Select(status => status!.GetValue<string>()));
        var firstClearRewards = firstClearBody["rewards"]!.AsArray();
        Assert.Equal(5, firstClearRewards.Count);
        AssertBattleReward(firstClearRewards[0], "10", "1002", "0", "20");
        AssertBattleReward(firstClearRewards[1], "20", "1101", "0", "5000");
        AssertBattleReward(firstClearRewards[2], "30", "2201", "30000006", "5");
        AssertBattleReward(firstClearRewards[3], "40", "1002", "0", "30");
        AssertBattleReward(
            firstClearRewards[4],
            "50",
            FirstNormalStageSettlementPolicy.ItemAssortmentType.ToString(
                CultureInfo.InvariantCulture),
            eventMaterialItemId.ToString(CultureInfo.InvariantCulture),
            "1");
        Assert.Equal(
            baseEventPoints.ToString(CultureInfo.InvariantCulture),
            RequiredString(
                firstClearBody["extends_rewards"]!["event_point"]!.AsObject(),
                "stage_reward"));
        Assert.Equal((effectiveEventPoints - baseEventPoints).ToString(CultureInfo.InvariantCulture),
            RequiredString(firstClearBody["extends_rewards"]!["event_point"]!.AsObject(), "effective_reward"));
        var firstClearEvent = Assert.Single(firstClearBody["user_events"]!.AsArray())!
            .AsObject();
        Assert.Equal(
            effectiveEventPoints.ToString(CultureInfo.InvariantCulture),
            RequiredString(firstClearEvent, "event_point"));
        Assert.Equal(
            effectiveEventPoints.ToString(CultureInfo.InvariantCulture),
            RequiredString(firstClearEvent, "total_event_point"));

        var firstClearAssets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(50, firstClearAssets.FreeCoin);
        Assert.Equal(5000, firstClearAssets.OrdinaryCoin);
        Assert.Equal(
            5,
            firstClearAssets.Items.Single(item =>
                item.ItemId == OrdinaryBattleSkipPolicy.SkipTicketItemId).Amount);
        Assert.Equal(
            1,
            firstClearAssets.Items.Single(item => item.ItemId == eventMaterialItemId).Amount);
        await RechargeStaminaAsync(
            skipFactory.Services,
            protocol,
            "/api0000",
            session);

        var before = await ReadStateAsync(skipFactory.Services, userId, stageId);
        var rechargedStamina = await settlement.GetStaminaAsync(userId, CancellationToken.None);
        Assert.True(rechargedStamina.CurrentStamina >= staminaCost * 2);
        Assert.Equal(rechargedStamina.CurrentStamina, before.CurrentStamina);
        Assert.Equal(new BattleStageProgressState(stageId, 1, 7), before.Progress);
        Assert.Equal(5L, before.SkipTicketBalance);
        Assert.Equal(
            1L,
            stageId <= 5001107
                ? before.NormalEventMaterialBalance
                : before.HardEventMaterialBalance);
        Assert.Equal(50L, before.FreeCoin);
        Assert.Equal(5000L, before.OrdinaryCoin);
        Assert.Equal(
            new PlayerEventProgressState(
                EventGroupId,
                effectiveEventPoints,
                effectiveEventPoints),
            before.EventProgress);
        var beforeAssets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        var beforeAssetEntries = await settlement.ListAssetLedgerAsync(
            userId,
            CancellationToken.None);
        var beforeRewardEntries = await settlement.ListRewardLedgerAsync(
            userId,
            CancellationToken.None);

        var response = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            SkipBody(stageId, skipCount: 2));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var growth = body["reward"]!.AsObject();
        Assert.Equal(
            (userExperience * 2).ToString(CultureInfo.InvariantCulture),
            RequiredString(growth, "user_exp"));
        Assert.Equal(
            (unitExperience * 2).ToString(CultureInfo.InvariantCulture),
            RequiredString(growth, "unit_exp"));
        Assert.Equal(
            (skillPoints * 2).ToString(CultureInfo.InvariantCulture),
            RequiredString(growth, "skill_point"));
        var skipRewards = body["rewards"]!.AsArray();
        Assert.Equal(2, skipRewards.Count);
        Assert.All(
            skipRewards,
            reward => AssertBattleReward(
                reward,
                "50",
                FirstNormalStageSettlementPolicy.ItemAssortmentType.ToString(
                    CultureInfo.InvariantCulture),
                eventMaterialItemId.ToString(CultureInfo.InvariantCulture),
                "1"));
        Assert.Equal(
            before.CurrentStamina.ToString(CultureInfo.InvariantCulture),
            RequiredString(body["before_user_status"]!.AsObject(), "stamina"));
        var expectedStamina = before.CurrentStamina - (staminaCost * 2);
        Assert.Equal(
            expectedStamina.ToString(CultureInfo.InvariantCulture),
            RequiredString(body["user_status"]!.AsObject(), "stamina"));
        Assert.Equal(
            before.SkipTicketBalance - 2,
            ItemAmount(
                body["user_items"]!.AsArray(),
                OrdinaryBattleSkipPolicy.SkipTicketItemId));
        var skipEventPoints = checked(effectiveEventPoints * 2);
        Assert.Equal(
            (baseEventPoints * 2).ToString(CultureInfo.InvariantCulture),
            RequiredString(
                body["extends_rewards"]!["event_point"]!.AsObject(),
                "stage_reward"));
        Assert.Equal(((effectiveEventPoints - baseEventPoints) * 2).ToString(CultureInfo.InvariantCulture),
            RequiredString(body["extends_rewards"]!["event_point"]!.AsObject(), "effective_reward"));
        var finalEventPoints = checked(effectiveEventPoints * 3);
        var userEvent = Assert.Single(body["user_events"]!.AsArray())!.AsObject();
        Assert.Equal(
            finalEventPoints.ToString(CultureInfo.InvariantCulture),
            RequiredString(userEvent, "event_point"));
        Assert.Equal(
            finalEventPoints.ToString(CultureInfo.InvariantCulture),
            RequiredString(userEvent, "total_event_point"));

        var after = await ReadStateAsync(skipFactory.Services, userId, stageId);
        Assert.Equal(new BattleStageProgressState(stageId, 3, 7), after.Progress);
        Assert.Equal(expectedStamina, after.CurrentStamina);
        Assert.Equal(before.SkipTicketBalance - 2, after.SkipTicketBalance);
        Assert.Equal(before.SkillPoints + (skillPoints * 2), after.SkillPoints);
        Assert.Equal(
            3L,
            stageId <= 5001107
                ? after.NormalEventMaterialBalance
                : after.HardEventMaterialBalance);
        Assert.Equal(before.FreeCoin, after.FreeCoin);
        Assert.Equal(before.OrdinaryCoin, after.OrdinaryCoin);
        Assert.Equal(
            new PlayerEventProgressState(EventGroupId, finalEventPoints, finalEventPoints),
            after.EventProgress);

        var neighboringStageId = stageId == StageId ? stageId + 1 : stageId - 1;
        Assert.Null(await settlement.GetStageProgressAsync(
            userId,
            neighboringStageId,
            CancellationToken.None));
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            skipFactory.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
            CancellationToken.None);
        Assert.NotNull(ticket);
        Assert.True(ticket!.IsCompleted);
        Assert.Equal(EventGroupId, ticket.EventGroupId);
        Assert.Equal(effectiveEventPoints, ticket.EventPointDelta);
        Assert.NotNull(ticket.DropSnapshot);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(
            ticket.DropSnapshot!,
            stageId,
            skipFactory.Services.GetRequiredService<EventBattleDropCatalog>()));
        Assert.True(EventBattleCombatSnapshotPolicy.IsComplete(
            ticket.EventCombatSnapshot,
            stageId));

        var afterAssets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(beforeAssets.FreeCoin, afterAssets.FreeCoin);
        Assert.Equal(beforeAssets.OrdinaryCoin, afterAssets.OrdinaryCoin);
        AssertItemBalancesChangedOnlyBySkipAndDrops(
            beforeAssets,
            afterAssets,
            eventMaterialItemId,
            skipCount: 2);

        var beforeAssetSourceKeys = beforeAssetEntries
            .Select(entry => entry.SourceKey)
            .ToHashSet(StringComparer.Ordinal);
        var newAssetEntries = (await settlement.ListAssetLedgerAsync(
                userId,
                CancellationToken.None))
            .Where(entry => !beforeAssetSourceKeys.Contains(entry.SourceKey))
            .ToArray();
        Assert.Equal(5, newAssetEntries.Length);
        var ticketDebit = Assert.Single(
            newAssetEntries,
            entry => entry.SourceKind == "battle_skip_ticket");
        Assert.Equal(-2, ticketDebit.Delta);
        Assert.DoesNotContain(
            newAssetEntries,
            entry => entry.Delta > 0 &&
                     (entry.AssortmentType ==
                          FirstNormalStageSettlementPolicy.FreePreciousCoinAssortmentType ||
                      entry.AssortmentType ==
                          FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType));
        var materialDrops = newAssetEntries
            .Where(entry =>
                entry.SourceKind == "drop" &&
                entry.AssortmentType == FirstNormalStageSettlementPolicy.ItemAssortmentType)
            .ToArray();
        Assert.Equal(2, materialDrops.Length);
        Assert.All(materialDrops, entry =>
        {
            Assert.Equal(eventMaterialItemId, entry.AssetId);
            Assert.Equal(1, entry.Delta);
        });
        Assert.DoesNotContain(
            newAssetEntries,
            entry => entry.Delta > 0 &&
                     entry.AssortmentType == FirstNormalStageSettlementPolicy.ItemAssortmentType &&
                     (entry.SourceKind != "drop" || entry.AssetId != eventMaterialItemId));

        var newRewardEntries = (await settlement.ListRewardLedgerAsync(
                userId,
                CancellationToken.None))
            .Where(entry => !beforeRewardEntries.Contains(entry))
            .ToArray();
        Assert.Equal(6, newRewardEntries.Length);
        Assert.All(newRewardEntries, entry => Assert.Equal("stage", entry.SourceKind));
        Assert.DoesNotContain(
            newRewardEntries,
            entry => entry.SourceKind is "mission" or "mission_all");
    }

    [Theory]
    [InlineData(5001101, 300, 50, 12001, 20)]
    [InlineData(5001108, 1200, 50, 22001, 14)]
    [InlineData(5001113, 1500, 50, 22001, 18)]
    [InlineData(5001115, 2000, 30, 22001, 4)]
    public async Task EventSkipPersistsOptionalCoinGrowthAndExpeditionDropsAndReplaysExactly(
        int stageId,
        int expectedOrdinaryCoin,
        int coinSelectionRoll,
        int growthEquipmentId,
        int growthSelectionRoll)
    {
        var eventDropRandom = new ResettableEventDropRandomSource();
        var prerequisiteStageIds = AllEventStageIds
            .Where(candidate => candidate < stageId)
            .ToArray();
        using var skipFactory = CreateEventSkipFactory(
            publishedEpisodeIds: AllEventEpisodeIds,
            publishedExhibitionStageIds: AllEventExhibitionStageIds,
            eventDropRandom: eventDropRandom,
            publishedStageIds: AllEventStageIds,
            useLaunchStageClosure: true,
            seededClearedStageIds: prerequisiteStageIds);
        await PublishContentReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        Assert.Empty(await skipFactory.Services.GetRequiredService<IStoryStore>()
            .ListProgressAsync(userId, CancellationToken.None));
        await AdvanceIntroductionAndSeedBonusDeckAsync(
            skipFactory.Services,
            session,
            includeFourthSurvivor: true);
        await ClearFirstEventStageAsync(
            skipFactory.Services,
            protocol,
            "/api0000",
            session,
            stageId,
            includeFourthSurvivor: true);
        await GrantSkipTicketsAsync(skipFactory.Services, userId, amount: 1);
        await RechargeStaminaAsync(
            skipFactory.Services,
            protocol,
            "/api0000",
            session);

        var settlement = skipFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var expeditionStore = skipFactory.Services.GetRequiredService<IExpeditionStore>();
        var now = skipFactory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
        var before = await ReadStateAsync(skipFactory.Services, userId, stageId);
        var beforeAssets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        var beforeGrowthEquipment = GrowthEquipmentAmount(beforeAssets, growthEquipmentId);
        Assert.DoesNotContain(await expeditionStore.ListAsync(userId, now, CancellationToken.None),
            request => request.SourceTicketId is not null);

        eventDropRandom.Reset(
            0,
            coinSelectionRoll,
            0,
            growthSelectionRoll,
            0,
            0,
            0);
        var operationId = $"event-battle-drop-{stageId}-{Guid.NewGuid():N}";
        var first = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            SkipBody(stageId, skipCount: 1),
            operationId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.Equal(
            expectedOrdinaryCoin.ToString(CultureInfo.InvariantCulture),
            RequiredString(firstBody["reward"]!.AsObject(), "ordinary_coin"));
        var rewards = firstBody["rewards"]!.AsArray();
        Assert.Equal(3, rewards.Count);
        AssertBattleReward(
            rewards[0],
            "50",
            FirstNormalStageSettlementPolicy.OrdinaryCoinAssortmentType.ToString(
                CultureInfo.InvariantCulture),
            "0",
            expectedOrdinaryCoin.ToString(CultureInfo.InvariantCulture));
        AssertBattleReward(
            rewards[1],
            "50",
            PlayerAssetPolicy.GrowthEquipmentAssortmentType.ToString(
                CultureInfo.InvariantCulture),
            growthEquipmentId.ToString(CultureInfo.InvariantCulture),
            "1");
        AssertBattleReward(rewards[2], "50", "2202", "13000001", "1");
        Assert.Equal(7, eventDropRandom.CallCount);
        Assert.Equal(0, eventDropRandom.Remaining);

        var after = await ReadStateAsync(skipFactory.Services, userId, stageId);
        var afterAssets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(before.OrdinaryCoin + expectedOrdinaryCoin, after.OrdinaryCoin);
        Assert.Equal(
            beforeGrowthEquipment + 1,
            GrowthEquipmentAmount(afterAssets, growthEquipmentId));
        Assert.Equal(before.NormalEventMaterialBalance, after.NormalEventMaterialBalance);
        Assert.Equal(before.HardEventMaterialBalance, after.HardEventMaterialBalance);

        var droppedRequest = Assert.Single(
            await expeditionStore.ListAsync(userId, now, CancellationToken.None),
            request => request.SourceTicketId is not null);
        Assert.Equal<long?>(13_000_001L, droppedRequest.DrawingItemId);
        Assert.Equal(1, droppedRequest.RequestId);
        Assert.Equal<int?>(3, droppedRequest.SourceDropOrdinal);

        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            now,
            CancellationToken.None);
        Assert.NotNull(ticket);
        var snapshot = Assert.IsType<OrdinaryBattleDropSnapshot>(ticket!.DropSnapshot);
        Assert.Equal("lostflag-event-battle-drop-snapshot/v1", snapshot.SchemaVersion);
        Assert.Equal("lostflag-event-drop-local/v1", snapshot.RuleRevision);
        Assert.Equal("event-drop-master-57601/v1", snapshot.MasterRevision);
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(
            snapshot,
            stageId,
            skipFactory.Services.GetRequiredService<EventBattleDropCatalog>()));
        var expeditionGrant = Assert.Single(
            snapshot.Grants,
            grant => grant.AnyType == 2202);
        Assert.Equal<int?>(1, expeditionGrant.ExpeditionRequestId);
        Assert.Equal<Guid?>(ticket.TicketId, droppedRequest.SourceTicketId);
        Assert.Equal<int?>(expeditionGrant.Ordinal, droppedRequest.SourceDropOrdinal);

        var replay = await PostSkipAsync(
            protocol,
            "/api0000",
            session,
            SkipBody(stageId, skipCount: 1),
            operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            firstBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(7, eventDropRandom.CallCount);
        Assert.Equal(after, await ReadStateAsync(skipFactory.Services, userId, stageId));
        var replayAssets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(afterAssets.OrdinaryCoin, replayAssets.OrdinaryCoin);
        Assert.Equal(
            GrowthEquipmentAmount(afterAssets, growthEquipmentId),
            GrowthEquipmentAmount(replayAssets, growthEquipmentId));
        Assert.Equal(
            droppedRequest,
            Assert.Single(await expeditionStore.ListAsync(userId, now, CancellationToken.None),
                request => request.SourceTicketId is not null));
    }

    [Fact]
    public async Task HighDifficultySkipDistinguishesUnlockedUnclearedFromLockedWithoutMutation()
    {
        var unlockedEventDropRandom = new GuardedEventDropRandomSource();
        using (var unlockedFactory = CreateEventSkipFactory(
                   publishedEpisodeIds: AllEventEpisodeIds,
                   publishedExhibitionStageIds: AllEventExhibitionStageIds,
                   eventDropRandom: unlockedEventDropRandom,
                   publishedStageIds: AllEventStageIds,
                   useLaunchStageClosure: true,
                   seededClearedStageIds: AllEventStageIds
                       .Where(stageId => stageId < HighDifficultyStageId)
                       .ToArray()))
        {
            await PublishContentReleaseAsync(unlockedFactory.Services);
            using var client = unlockedFactory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, "/api");
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await CompleteEventStoryPrerequisitesAsync(unlockedFactory.Services, userId);
            await AdvanceIntroductionAndSeedBonusDeckAsync(unlockedFactory.Services, session);
            await GrantSkipTicketsAsync(unlockedFactory.Services, userId, amount: 2);

            var policy = unlockedFactory.Services.GetRequiredService<EventStageBattlePolicy>();
            var activeStage = Assert.IsType<ActiveEventStage>(
                await ResolveActiveForTestAsync(unlockedFactory.Services, HighDifficultyStageId));
            Assert.True(await policy.IsUnlockedAsync(
                userId,
                activeStage,
                CancellationToken.None));
            Assert.Null(await unlockedFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .GetStageProgressAsync(
                    userId,
                    HighDifficultyStageId,
                    CancellationToken.None));
            unlockedEventDropRandom.ResetAndThrow();
            await AssertRejectedWithoutMutationAsync(
                unlockedFactory.Services,
                userId,
                HighDifficultyStageId,
                () => PostSkipAsync(
                    protocol,
                    "/api",
                    session,
                    SkipBody(HighDifficultyStageId, 2)),
                "battle_skip_locked");
            Assert.Equal(0, unlockedEventDropRandom.CallCount);
        }

        var lockedEventDropRandom = new GuardedEventDropRandomSource();
        using var lockedFactory = CreateEventSkipFactory(
            publishedEpisodeIds: AllEventEpisodeIds,
            publishedExhibitionStageIds: AllEventExhibitionStageIds,
            eventDropRandom: lockedEventDropRandom,
            publishedStageIds: AllEventStageIds,
            useLaunchStageClosure: true,
            seededClearedStageIds: []);
        await PublishContentReleaseAsync(lockedFactory.Services);
        using var lockedClient = lockedFactory.CreateClient();
        var lockedProtocol = new ProtocolTestClient(lockedClient);
        var lockedSession = await EstablishSessionAsync(lockedProtocol, "/api0000");
        var lockedUserId = long.Parse(lockedSession.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(lockedFactory.Services, lockedSession);
        await GrantSkipTicketsAsync(lockedFactory.Services, lockedUserId, amount: 2);

        var lockedPolicy = lockedFactory.Services.GetRequiredService<EventStageBattlePolicy>();
        var lockedActiveStage = Assert.IsType<ActiveEventStage>(
            await ResolveActiveForTestAsync(lockedFactory.Services, HighDifficultyStageId));
        Assert.False(await lockedPolicy.IsUnlockedAsync(
            lockedUserId,
            lockedActiveStage,
            CancellationToken.None));
        lockedEventDropRandom.ResetAndThrow();
        await AssertRejectedWithoutMutationAsync(
            lockedFactory.Services,
            lockedUserId,
            HighDifficultyStageId,
            () => PostSkipAsync(
                lockedProtocol,
                "/api0000",
                lockedSession,
                SkipBody(HighDifficultyStageId, 2)),
            "battle_skip_locked");
        Assert.Equal(0, lockedEventDropRandom.CallCount);
    }

    [Fact]
    public async Task UnsupportedEventExpeditionGroupIsRejectedWithoutSpendingOrRolling()
    {
        var random = new GuardedEventDropRandomSource();
        random.ResetAndThrow();
        using var skipFactory = CreateEventSkipFactory(
            publishedStageIds: Enumerable.Range(5002101, 9).ToArray(),
            useLaunchStageClosure: true,
            eventDropRandom: random,
            eventGroupId: 2,
            eventTopGroupId: 201);
        await PublishContentReleaseAsync(skipFactory.Services);
        using var client = skipFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(skipFactory.Services, session);
        await GrantSkipTicketsAsync(skipFactory.Services, userId, 2);
        await AssertRejectedWithoutMutationAsync(
            skipFactory.Services, userId, 5002101,
            () => PostSkipAsync(protocol, "/api0000", session, SkipBody(5002101, 1)),
            "battle_skip_stage_unavailable");
        Assert.Equal(0, random.CallCount);
    }

    [Theory]
    [InlineData("/api", -1, "22", "44", 66)]
    [InlineData("/api0000", -1, "22", "44", 66)]
    [InlineData("/api", 0, "45", "90", 135)]
    [InlineData("/api0000", 0, "45", "90", 135)]
    public async Task EconomyBoundaryMatchesBattleAndSweepAndFreezesReplay(
        string prefix, int startOffset, string battlePoints, string sweepPoints, long total)
    {
        var starts = EventEconomyPolicy.EffectiveFromUtc.AddSeconds(startOffset);
        using var app = CreateEventSkipFactory(economyStartsAt: starts);
        await PublishContentReleaseAsync(app.Services);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(app.Services, session);
        var battle = await ClearFirstEventStageAsync(app.Services, protocol, prefix, session);
        CompleteHistoricalMissions(app.Services, session, StageId);
        var battlePointRow = battle["extends_rewards"]!["event_point"]!.AsObject();
        Assert.Equal(startOffset < 0 ? "15" : "30", RequiredString(battlePointRow, "stage_reward"));
        Assert.Equal(startOffset < 0 ? "7" : "15", RequiredString(battlePointRow, "effective_reward"));
        Assert.Equal(battlePoints, (int.Parse(RequiredString(battlePointRow, "stage_reward"), CultureInfo.InvariantCulture) +
            int.Parse(RequiredString(battlePointRow, "effective_reward"), CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture));
        await GrantSkipTicketsAsync(app.Services, user, 2);
        await RechargeStaminaAsync(app.Services, protocol, prefix, session);
        var request = SkipBody(StageId, 2);
        var response = await PostSkipAsync(protocol, prefix, session, request, "economy-sweep");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var sweepPointRow = body["extends_rewards"]!["event_point"]!.AsObject();
        Assert.Equal(startOffset < 0 ? "30" : "60", RequiredString(sweepPointRow, "stage_reward"));
        Assert.Equal(startOffset < 0 ? "14" : "30", RequiredString(sweepPointRow, "effective_reward"));
        Assert.Equal(sweepPoints, (int.Parse(RequiredString(sweepPointRow, "stage_reward"), CultureInfo.InvariantCulture) +
            int.Parse(RequiredString(sweepPointRow, "effective_reward"), CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture));
        var retry = await PostSkipAsync(protocol, prefix, session, request, "economy-sweep");
        Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(retry, session.CryptoKey).ToJsonString());
        Assert.Equal(new PlayerEventProgressState(1, total, total),
            await app.Services.GetRequiredService<IBattleSettlementStore>().GetEventProgressAsync(user, 1, CancellationToken.None));
    }

    [Theory]
    [InlineData("/api", 1, 101, 5001101, 7601)]
    [InlineData("/api0000", 1, 101, 5001101, 7601)]
    [InlineData("/api", 3, 303, 5003101, 6601)]
    [InlineData("/api0000", 3, 303, 5003101, 6601)]
    [InlineData("/api", 5, 501, 5005101, 10301)]
    [InlineData("/api0000", 5, 501, 5005101, 10301)]
    public async Task RerunCharacterAwardsOriginalActivityBonusInBattleAndSweepAndReplaysOnce(
        string prefix, int groupId, int topGroupId, int stageId, int rerunUnitId)
    {
        using var app = CreateEventSkipFactory(publishedStageIds: Enumerable.Range(stageId, 15).ToArray(),
            useLaunchStageClosure: true, eventGroupId: groupId, eventTopGroupId: topGroupId,
            economyStartsAt: DateTimeOffset.UtcNow.AddHours(-1));
        await PublishContentReleaseAsync(app.Services);
        var protocol = new ProtocolTestClient(app.CreateClient());
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await AdvanceIntroductionAndSeedBonusDeckAsync(app.Services, session, bonusUnitId: rerunUnitId);
        var settlement = app.Services.GetRequiredService<IBattleSettlementStore>();
        var battle = await ClearFirstEventStageAsync(app.Services, protocol, prefix, session, stageId,
            bonusUnitId: rerunUnitId, afterStart: () =>
            {
                var ticket = settlement.GetTicketAsync(userId, session.SessionId,
                    app.Services.GetRequiredService<TimeProvider>().GetUtcNow(),
                    CancellationToken.None).GetAwaiter().GetResult();
                Assert.Equal(1, ticket!.DropSnapshot!.EventBonus!.DrawCount);
            });
        Assert.Single(battle["rewards"]!.AsArray(), row => row!["reward_type"]!.GetValue<string>() == "60");
        CompleteHistoricalMissions(app.Services, session, stageId);
        await GrantSkipTicketsAsync(app.Services, userId, 2);
        await RechargeStaminaAsync(app.Services, protocol, prefix, session);
        var request = SkipBody(stageId, 2);
        var response = await PostSkipAsync(protocol, prefix, session, request, "rerun-bonus-sweep");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(2, body["rewards"]!.AsArray().Count(row => row!["reward_type"]!.GetValue<string>() == "60"));
        var assets = System.Text.Json.JsonSerializer.Serialize(await settlement.GetAssetsAsync(userId, CancellationToken.None));
        var after = await ReadStateAsync(app.Services, userId, stageId, groupId);
        var retry = await PostSkipAsync(protocol, prefix, session, request, "rerun-bonus-sweep");
        Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(retry, session.CryptoKey).ToJsonString());
        Assert.Equal(assets, System.Text.Json.JsonSerializer.Serialize(await settlement.GetAssetsAsync(userId, CancellationToken.None)));
        Assert.Equal(after, await ReadStateAsync(app.Services, userId, stageId, groupId));
        Assert.Equal(3, after.Progress!.ClearCount);
    }

    private WebApplicationFactory<Program> CreateEventSkipFactory(
        IReadOnlyList<int>? publishedEpisodeIds = null,
        IReadOnlyList<int>? publishedExhibitionStageIds = null,
        bool useCandidateCatalog = true,
        IOrdinaryBattleDropRandomSource? dropRandom = null,
        IEventBattleDropRandomSource? eventDropRandom = null,
        IReadOnlyList<int>? publishedStageIds = null,
        bool useLaunchStageClosure = false,
        IReadOnlyList<int>? seededClearedStageIds = null,
        int eventGroupId = EventGroupId,
        int eventTopGroupId = EventTopGroupId,
        EventActivityProfileCatalog? activityProfiles = null,
        DateTimeOffset? economyStartsAt = null) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", RuntimeTier.ReleaseCandidate.ToString());
                builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
                builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "true");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", QuestOptions.FirstNormalStageId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                builder.UseSetting("Quest:EnableBattleSkip", "true");
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
                builder.UseSetting(
                    "Events:RecoveredCatalogFileName",
                    useCandidateCatalog
                        ? LaunchEventStageCatalog.CandidateCatalogFileName
                        : RecoveredEventCatalog.FileName);
                if (useLaunchStageClosure)
                {
                    builder.UseSetting(
                        "Events:LaunchStageClosureFileName",
                        LaunchEventStageCatalog.FileName);
                }
                builder.UseSetting("Events:ScheduleTime", "2026-09-10T12:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", eventTopGroupId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Events:Definitions:0:EventGroupId", eventGroupId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Events:Definitions:0:Key", "sword-slave-light");
                builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
                builder.UseSetting("Events:Definitions:0:StartsAt", "2026-09-08T00:00:00+08:00");
                builder.UseSetting("Events:Definitions:0:EndsAt", "2026-10-06T00:00:00+08:00");
                if (economyStartsAt is { } start)
                {
                    builder.UseSetting("Events:ScheduleTime", start.AddHours(1).ToString("O"));
                    builder.UseSetting("Events:Definitions:0:StartsAt", start.ToString("O"));
                    builder.UseSetting("Events:Definitions:0:EndsAt", start.AddDays(7).ToString("O"));
                }
                SetIds(builder, "PublishedStageIds", publishedStageIds ?? PublishedStageIds);
                SetIds(builder, "PublishedEpisodeIds", publishedEpisodeIds ?? []);
                SetIds(
                    builder,
                    "PublishedExhibitionStageIds",
                    publishedExhibitionStageIds ?? []);
                builder.ConfigureTestServices(
                    services =>
                    {
                        // Event skip does not exercise account registration or presentbox gifts;
                        // avoid the pre-existing circular test registration for those services.

                        services.RemoveAll<IOrdinaryBattleDropRandomSource>();
                        services.AddSingleton<IOrdinaryBattleDropRandomSource>(
                            dropRandom ?? new ZeroDropRandomSource());
                        services.RemoveAll<IEventBattleDropRandomSource>();
                        services.AddSingleton<IEventBattleDropRandomSource>(
                            eventDropRandom ?? new MandatoryEventDropRandomSource());
                        services.RemoveAll<TimeProvider>();
                        services.AddSingleton<TimeProvider>(economyStartsAt is { } epoch
                            ? new FixedTimeProvider(epoch.AddHours(1)) : EventClock);
                        if (activityProfiles is not null)
                        {
                            services.RemoveAll<EventActivityProfileCatalog>();
                            services.AddSingleton(activityProfiles);
                        }
                        if (seededClearedStageIds is not null)
                        {
                            services.RemoveAll<IStageProgressReader>();
                            services.AddSingleton<IStageProgressReader>(
                                new FixedStageProgressReader(seededClearedStageIds));
                        }
                    });
            });

    private static void SetIds(
        IWebHostBuilder builder,
        string property,
        IReadOnlyList<int> ids)
    {
        for (var index = 0; index < ids.Count; index++)
        {
            builder.UseSetting(
                $"Events:Definitions:0:{property}:{index}",
                ids[index].ToString(CultureInfo.InvariantCulture));
        }
    }

    private static async Task PublishContentReleaseAsync(IServiceProvider services)
    {
        var definition = Assert.Single(
            services.GetRequiredService<IOptions<EventOptions>>().Value.Definitions);
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var eventRevision = await services.GetRequiredService<IEventReleaseStore>()
            .CreateProtocolVerifiedRevisionAsync(
                definition.EventGroupId,
                now.AddMinutes(-10),
                CancellationToken.None,
                definition.UnlockPolicy,
                definition.PublishedStageIds,
                definition.PublishedExhibitionStageIds,
                definition.PublishedEpisodeIds);
        await services.GetRequiredService<IEventReleaseStore>().PublishAsync(
            eventRevision.RevisionId,
            definition.StartsAt,
            definition.EndsAt,
            now.AddMinutes(-5),
            CancellationToken.None);
        await services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"event-battle-skip-{Guid.NewGuid():N}",
            eventRevision.RevisionId.ToString("D"),
            now.AddMinutes(-4),
            CancellationToken.None,
            mainlineRevision: MainlineReleaseCatalog.Revision,
            rewardRevision: RewardReleaseCatalog.LaunchRevision,
            playerGrowthRevision: BattleGrowthCatalog.RevisionId);
    }

    private static async Task AdvanceIntroductionAndSeedBonusDeckAsync(
        IServiceProvider services,
        SessionCredentials session,
        bool includeFourthSurvivor = false,
        int bonusUnitId = 901)
    {
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var mutationGate = services.GetRequiredService<IInMemoryPlayerMutationSessionGate>();
        var seeded = await mutationGate.ExecuteAuthorizedPlayerMutationAsync(
            userId,
            session.AccessToken,
            session.SessionId,
            session.DeviceUuid,
            current =>
            {
                var units = current.Units.ToList();
                if (units.All(unit => unit.UnitId != bonusUnitId))
                {
                    units.Add(new PlayerUnitRecord(
                        bonusUnitId,
                        DateTimeOffset.UtcNow,
                        1,
                        0,
                        1,
                        1,
                        1,
                        false,
                        0,
                        0));
                }

                if (includeFourthSurvivor && units.All(unit => unit.UnitId != 301))
                {
                    units.Add(new PlayerUnitRecord(
                        301,
                        DateTimeOffset.UtcNow,
                        1,
                        0,
                        1,
                        1,
                        1,
                        false,
                        0,
                        0));
                }

                var positions = new List<PlayerDeckPositionRecord>
                {
                    new(1, 101),
                    new(3, 201),
                    new(4, bonusUnitId)
                };
                if (includeFourthSurvivor)
                {
                    positions.Add(new PlayerDeckPositionRecord(5, 301));
                }

                var deck = new PlayerDeckRecord(
                    1,
                    positions);
                return new InMemoryAuthorizedPlayerMutation<bool>(
                    current with { Units = units.ToArray(), Decks = [deck] },
                    true);
            },
            () => false,
            CancellationToken.None);
        Assert.True(seeded);
    }

    private static async Task<JsonObject> ClearFirstEventStageAsync(
        IServiceProvider services,
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        int stageId = StageId,
        bool includeFourthSurvivor = false,
        Action? afterStart = null,
        int bonusUnitId = 901)
    {
        var catalog = services.GetRequiredService<RecoveredEventCatalog>();
        var enemyPositions = catalog.TryGetStage(stageId, out var eventStage) &&
                             eventStage is not null
            ? eventStage.EnemyDeck.Slots
                .Where(slot => slot.EnemyId != 0)
                .Select(slot => slot.Slot)
                .ToArray()
            : [1, 3];
        Assert.NotEmpty(enemyPositions);

        var start = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["stage_id"] = stageId,
                ["deck"] = BattleDeck(includeFourthSurvivor, bonusUnitId),
                ["prologue_unit_id"] = 101
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        afterStart?.Invoke();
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
                ["units"] = BattleSurvivors(includeFourthSurvivor, bonusUnitId),
                ["enemies"] = new JsonArray(enemyPositions
                    .Select(position => (JsonNode?)new JsonObject
                    {
                        ["pos"] = position,
                        ["hp"] = 0
                    })
                    .ToArray()),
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

    private static JsonArray BattleDeck(bool includeFourthSurvivor = false, int bonusUnitId = 901)
    {
        var deck = new JsonArray(
            DeckPosition(1, 101),
            DeckPosition(3, 201),
            DeckPosition(4, bonusUnitId));
        if (includeFourthSurvivor)
        {
            deck.Add(DeckPosition(5, 301));
        }

        return deck;
    }

    private static JsonArray BattleSurvivors(bool includeFourthSurvivor, int bonusUnitId = 901)
    {
        var survivors = new JsonArray(
            new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
            new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 },
            new JsonObject { ["unit_id"] = bonusUnitId, ["pos"] = 4, ["hp"] = bonusUnitId == 901 ? 288 : 1, ["life"] = 0 });
        if (includeFourthSurvivor)
        {
            survivors.Add(new JsonObject
            {
                ["unit_id"] = 301,
                ["pos"] = 5,
                ["hp"] = 288,
                ["life"] = 0
            });
        }

        return survivors;
    }

    private static JsonObject DeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                EmptyEquipment(1),
                EmptyEquipment(2),
                EmptyEquipment(3),
                EmptyEquipment(4)),
            ["mercenary"] = null
        };

    private static JsonObject EmptyEquipment(int slot) =>
        new() { ["slot"] = slot, ["auth_id"] = 0 };

    private static async Task CompleteEventStoryPrerequisitesAsync(
        IServiceProvider services,
        long userId)
    {
        var storyStore = services.GetRequiredService<IStoryStore>();
        foreach (var episodeId in AllEventEpisodeIds)
        {
            await storyStore.SaveProgressAsync(
                userId,
                episodeId,
                checkpoint: 1,
                completed: true,
                cancellationToken: CancellationToken.None);
        }
    }

    private static async Task RechargeStaminaAsync(
        IServiceProvider services,
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var operationKey = $"event-skip-stamina-seed-{Guid.NewGuid():N}";
        var grant = await services.GetRequiredService<IPlayerAssetTransactionStore>()
            .TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    operationKey,
                    operationKey,
                    "event_skip_stamina_test",
                    StaminaRecoveryItemId,
                    [new PlayerAssetMutation(
                        StaminaRecoveryPolicy.ItemAssortmentType,
                        StaminaRecoveryItemId,
                        1)],
                    "{}",
                    services.GetRequiredService<TimeProvider>().GetUtcNow()),
                CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, grant.Status);

        var beforeStamina = await services.GetRequiredService<IPlayerStaminaReader>()
            .GetStaminaAsync(userId, CancellationToken.None);
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = StaminaRecoveryItemId,
                ["itemNum"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"event-skip-stamina-recover-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var stamina = await services.GetRequiredService<IPlayerStaminaReader>()
            .GetStaminaAsync(userId, CancellationToken.None);
        Assert.Equal(beforeStamina.CurrentStamina + 100, stamina.CurrentStamina);
        Assert.Equal(
            stamina.CurrentStamina.ToString(CultureInfo.InvariantCulture),
            RequiredString(body, "stamina"));
    }

    private static async Task GrantSkipTicketsAsync(
        IServiceProvider services,
        long userId,
        long amount)
    {
        var operation = Guid.NewGuid().ToString("N");
        var result = await services.GetRequiredService<InMemoryBattleSettlementStore>().TransactAsync(
            new PlayerAssetTransactionCommand(
                userId, operation, operation, "skip_fixture", 1,
                [new PlayerAssetMutation(2201, 30_000_006, amount)], "{}", DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static async Task AssertRejectedWithoutMutationAsync(
        IServiceProvider services,
        long userId,
        int stageId,
        Func<Task<ProtocolHttpResponse>> request,
        string expectedCode)
    {
        var before = await ReadStateAsync(services, userId, stageId);
        var response = await request();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expectedCode, ErrorCode(response));
        Assert.Equal(before, await ReadStateAsync(services, userId, stageId));
    }

    private static async Task<EventSkipState> ReadStateAsync(
        IServiceProvider services,
        long userId,
        int stageId,
        int eventGroupId = EventGroupId)
    {
        var settlement = services.GetRequiredService<IBattleSettlementStore>();
        var stamina = await settlement.GetStaminaAsync(userId, CancellationToken.None);
        var assets = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        var player = await services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None)
            ?? throw new InvalidOperationException("The event battle skip player no longer exists.");
        var ticket = await settlement.GetTicketAsync(
            userId,
            player.SessionId,
            services.GetRequiredService<TimeProvider>().GetUtcNow(),
            CancellationToken.None);
        return new EventSkipState(
            await settlement.GetStageProgressAsync(userId, stageId, CancellationToken.None),
            stamina.CurrentStamina,
            assets.Items.SingleOrDefault(item =>
                item.ItemId == OrdinaryBattleSkipPolicy.SkipTicketItemId)?.Amount ?? 0,
            assets.Items.SingleOrDefault(item =>
                item.ItemId == NormalEventMaterialItemId)?.Amount ?? 0,
            assets.Items.SingleOrDefault(item =>
                item.ItemId == HardEventMaterialItemId)?.Amount ?? 0,
            assets.SkillPoints,
            assets.OrdinaryCoin,
            assets.FreeCoin,
            player.UserRank,
            player.UserExp,
            player.Units.Sum(unit => unit.Exp),
            await settlement.GetEventProgressAsync(
                userId,
                eventGroupId,
                CancellationToken.None),
            (await settlement.ListAssetLedgerAsync(userId, CancellationToken.None)).Count,
            (await settlement.ListRewardLedgerAsync(userId, CancellationToken.None)).Count,
            ticket?.TicketId);
    }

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

    private static JsonObject SkipBody(int stageId, int skipCount) =>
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
        var uuid = $"event-battle-skip-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static async Task<ActiveEventStage?> ResolveActiveForTestAsync(IServiceProvider services, int stageId)
    {
        var accessor = services.GetRequiredService<EventCompatibilitySnapshotAccessor>();
        var previous = accessor.Current;
        try
        {
            accessor.Current = await services.GetRequiredService<EventCompatibilityTimeResolver>()
                .ResolveAsync(CancellationToken.None);
            return await services.GetRequiredService<EventStageBattlePolicy>()
                .ResolveActivePublishedStageAsync(stageId, CancellationToken.None);
        }
        finally { accessor.Current = previous; }
    }

    private static string ErrorCode(ProtocolHttpResponse response) =>
        RequiredString(response.Envelope["error"]!.AsObject(), "code");

    private static long ItemAmount(JsonArray items, long itemId) =>
        long.Parse(
            RequiredString(
                items.Select(item => item!.AsObject()).Single(value =>
                    RequiredString(value, "item_id") ==
                    itemId.ToString(CultureInfo.InvariantCulture)),
                "item_num"),
            CultureInfo.InvariantCulture);

    private static string EventStageDifficulty(int stageId) =>
        stageId switch
        {
            <= 5001107 => "normal",
            <= 5001112 => "hard",
            _ => "extreme"
        };

    private static int EventMaterialItemId(int stageId) =>
        stageId <= 5001107
            ? NormalEventMaterialItemId
            : HardEventMaterialItemId;

    private static int GrowthEquipmentAmount(
        PlayerAssetBalances assets,
        long equipmentId) =>
        assets.GrowthEquipments.SingleOrDefault(equipment =>
            equipment.EquipmentId == equipmentId)?.Amount ?? 0;

    private static void AssertBattleReward(
        JsonNode? node,
        string rewardType,
        string anyType,
        string anyId,
        string anyNum)
    {
        var reward = Assert.IsType<JsonObject>(node);
        Assert.Equal(rewardType, RequiredString(reward, "reward_type"));
        Assert.Equal(anyType, RequiredString(reward, "any_type"));
        Assert.Equal(anyId, RequiredString(reward, "any_id"));
        Assert.Equal(anyNum, RequiredString(reward, "any_num"));
    }

    private static void AssertItemBalancesChangedOnlyBySkipAndDrops(
        PlayerAssetBalances before,
        PlayerAssetBalances after,
        int droppedItemId,
        int skipCount)
    {
        var beforeItems = before.Items.ToDictionary(item => item.ItemId, item => item.Amount);
        var afterItems = after.Items.ToDictionary(item => item.ItemId, item => item.Amount);
        foreach (var itemId in beforeItems.Keys.Union(afterItems.Keys))
        {
            var expected = beforeItems.GetValueOrDefault(itemId) -
                           (itemId == OrdinaryBattleSkipPolicy.SkipTicketItemId
                               ? skipCount
                               : 0) +
                           (itemId == droppedItemId ? skipCount : 0);
            Assert.Equal(expected, afterItems.GetValueOrDefault(itemId));
        }
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed record EventSkipState(
        BattleStageProgressState? Progress,
        int CurrentStamina,
        long SkipTicketBalance,
        long NormalEventMaterialBalance,
        long HardEventMaterialBalance,
        long SkillPoints,
        long OrdinaryCoin,
        long FreeCoin,
        int PlayerRank,
        int PlayerExperience,
        int UnitExperienceTotal,
        PlayerEventProgressState? EventProgress,
        int AssetLedgerCount,
        int RewardLedgerCount,
        Guid? LastTicketId);

    private sealed class FixedStageProgressReader(
        IReadOnlyList<int> stageIds) : IStageProgressReader
    {
        private readonly IReadOnlySet<int> clearedStageIds = stageIds.ToHashSet();

        public Task<IReadOnlySet<int>> ListClearedStageIdsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(clearedStageIds);
        }
    }

    private sealed class ZeroDropRandomSource : IOrdinaryBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => 0;
    }

    private sealed class ThrowingDropRandomSource : IOrdinaryBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) =>
            throw new InvalidOperationException(
                "Event battle skip must not invoke the ordinary mainline drop factory.");
    }

    private sealed class MandatoryEventDropRandomSource : IEventBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) =>
            exclusiveUpperBound == 10_000 ? 9_999 : 0;
    }

    private sealed class ResettableEventDropRandomSource : IEventBattleDropRandomSource
    {
        private Queue<int>? remaining;

        public int CallCount { get; private set; }

        public int Remaining => remaining?.Count ?? 0;

        public void Reset(params int[] values)
        {
            remaining = new Queue<int>(values);
            CallCount = 0;
        }

        public int GetInt32(int exclusiveUpperBound)
        {
            if (remaining is null)
            {
                return exclusiveUpperBound == 10_000 ? 9_999 : 0;
            }

            CallCount++;
            return remaining.Count > 0
                ? remaining.Dequeue()
                : throw new InvalidOperationException(
                    "The deterministic event drop random sequence is empty.");
        }
    }

    private sealed class GuardedEventDropRandomSource : IEventBattleDropRandomSource
    {
        private bool throwOnCall;

        public int CallCount { get; private set; }

        public void ResetAndThrow()
        {
            CallCount = 0;
            throwOnCall = true;
        }

        public void ResetToMandatoryOnly()
        {
            CallCount = 0;
            throwOnCall = false;
        }

        public int GetInt32(int exclusiveUpperBound)
        {
            if (!throwOnCall)
            {
                return exclusiveUpperBound == 10_000 ? 9_999 : 0;
            }

            CallCount++;
            throw new InvalidOperationException(
                "Rejected event battle skips must not roll event drops.");
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
