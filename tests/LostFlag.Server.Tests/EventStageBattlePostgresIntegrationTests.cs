using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventStageBattlePostgresIntegrationTests
{
    private const string ApiPrefix = "/api0000";
    private const int EventGroupId = 1;
    private const int EventTopGroupId = 101;
    private const int StageId = 5001101;
    private const int SecondStageId = 5001102;
    private const int ThirdStageId = 5001103;
    private const int FourthStageId = 5001104;
    private const int FifthStageId = 5001105;
    private const int FirstEventEpisodeId = 30010001;
    private const int FirstEventExhibitionEpisodeId = 30010002;
    private const int FirstEventExhibitionStageId = 300001;
    private const int SecondEventExhibitionEpisodeId = 30010006;
    private const int SecondEventExhibitionStageId = 300002;
    private const int ThirdEventExhibitionEpisodeId = 30010008;
    private const int ThirdEventExhibitionStageId = 300003;
    private const int FifthEventEpisodeId = 30010009;

    private static readonly IReadOnlySet<string> ExpectedGachaBlockerCodes =
        new HashSet<string>(StringComparer.Ordinal)
        {
            "gacha_client_release_chain_not_verified",
            "gacha_client_direct_play_protocol_not_verified",
            "gacha_client_panel_logo_not_verified",
            "gacha_client_visible_controls_not_verified",
            "gacha_client_translation_not_verified",
            "gacha_client_runtime_acceptance_not_verified"
        };

    private static readonly DateTimeOffset PreparationTime =
        new(2026, 8, 30, 4, 0, 0, TimeSpan.Zero);

    private static readonly TimeProvider EventClock =
        new FixedTimeProvider(PreparationTime.AddMinutes(5));

    [Theory]
    [InlineData("/api", 5001101, 1, 4803, 8701)]
    [InlineData("/api0000", 5001101, 1, 4803, 8701)]
    [InlineData("/api", 5001101, 2, 4803, 8701)]
    [InlineData("/api0000", 5001101, 2, 4803, 8701)]
    [InlineData("/api", QuestOptions.FirstNormalStageId, 1, 4803, 8701)]
    [InlineData("/api0000", QuestOptions.FirstNormalStageId, 1, 4803, 8701)]
    [InlineData("/api", QuestOptions.FirstNormalStageId, 2, 4803, 8701)]
    [InlineData("/api0000", QuestOptions.FirstNormalStageId, 2, 4803, 8701)]
    [InlineData("/api0000", 5001101, 1, 4807, 8703)]
    [InlineData("/api0000", 5001101, 1, 5101, 7701)]
    [InlineData("/api0000", 5001101, 1, 5201, 15301)]
    [InlineData("/api0000", 5001101, 1, 11401, 11402)]
    [InlineData("/api0000", 5001101, 1, 15203, 15205)]
    [InlineData("/api0000", 5001101, 1, 22601, 7404)]
    public async Task NativeSummonSettlementPreservesOwnedRosterAndReplays(
        string prefix, int stageId, int resultType, int summoner, int summoned)
    {
        await using var scope = await PostgresEventStageBattleScope.CreateAsync();
        using var factory = scope.CreateFactory(tenStageCandidate: true).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "false");
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        });
        using var client = factory.CreateClient();
        var session = await AuthenticateGameAsync(new ProtocolTestClient(client), Guid.NewGuid().ToString("N"), createPlayer: true);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        await players.AdvanceIntroductionCheckpointAsync(userId, session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint, CancellationToken.None);
        await scope.GrantUnitsAsync(userId, summoner);
        var before = (await players.GetByUserIdAsync(userId, CancellationToken.None))!;
        var protocol = new ProtocolTestClient(client);
        var start = await PostBattleStartAsync(protocol, session, stageId,
            new JsonArray(DeckPosition(1, summoner), DeckPosition(2, 101), DeckPosition(3, 201)), summoner, prefix);
        Assert.True(start.StatusCode == HttpStatusCode.OK, start.Envelope["error"]?.ToJsonString());
        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var ticket = (await settlement.GetTicketAsync(userId, session.SessionId,
            EventClock.GetUtcNow(), CancellationToken.None))!;
        var positions = ticket.EventCombatSnapshot?.EnemySlots.Where(s => s.EnemyId != 0).Select(s => s.Position)
            ?? ticket.CombatSnapshot?.Enemies.Select(e => e.Position) ?? [1, 3];
        var finish = BattleFinishBody(session, enemyPositions: positions.ToArray());
        finish["units"] = new JsonArray(new[] { summoner, 101, 201 }.Select((unit, index) => (JsonNode?)new JsonObject
            { ["unit_id"] = unit, ["pos"] = index + 1, ["hp"] = resultType == 1 ? 0.5 : 0, ["life"] = 1 }).ToArray());
        finish["battle_result_type"] = resultType;
        finish["summoned_units"] = new JsonArray(new JsonObject
            { ["summoner_unit_id"] = summoner, ["unit_id"] = summoned, ["life"] = 1, ["hp"] = 25.5 });
        // Forged relationship must leave the ticket and all rewards untouched.
        var invalid = finish.DeepClone().AsObject();
        invalid["summoned_units"]![0]!["unit_id"] = 999999;
        var rejected = await PostBattleFinishAsync(protocol, session, invalid, prefix);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("unsupported_battle_finish_summons", rejected.Envelope["error"]!["code"]!.ToString());
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id=@user_id;", userId));
        var response = await PostBattleFinishAsync(protocol, session, finish, prefix);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var after = (await players.GetByUserIdAsync(userId, CancellationToken.None))!;
        Assert.Equal(before.Units.Select(u => u.UnitId), after.Units.Select(u => u.UnitId));
        Assert.DoesNotContain(after.Units, u => u.UnitId == summoned);
        if (stageId == StageId && resultType == 1)
            Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM player_stage_progress WHERE user_id=@user_id AND stage_id=5001101 AND mission_mask=3;", userId));
        if (resultType == 2)
            Assert.Equal(before.Units.Single(u => u.UnitId == summoner).Exp,
                after.Units.Single(u => u.UnitId == summoner).Exp);
        var rewards = await scope.CountAsync("SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id=@user_id;", userId);
        var replay = await PostBattleFinishAsync(protocol, session, finish, prefix);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(rewards, await scope.CountAsync("SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id=@user_id;", userId));
        Assert.True((await settlement.GetTicketAsync(userId, session.SessionId, EventClock.GetUtcNow(), CancellationToken.None))!.IsCompleted);
    }

    // Official master data gives all 54 recovered event stages the same three mission rows
    // (20011 victory / 20012 >=3 survivors / 20013 >=4 survivors), so every event stage -- not
    // just the first -- is scored from the survivor count when no combat snapshot is available.
    [Theory]
    [InlineData(StageId, 1, 1)]
    [InlineData(StageId, 3, 3)]
    [InlineData(StageId, 4, 7)]
    [InlineData(5001102, 1, 1)]
    [InlineData(5001102, 3, 3)]
    [InlineData(5001102, 4, 7)]
    [InlineData(ThirdStageId, 3, 3)]
    [InlineData(ThirdStageId, 4, 7)]
    [InlineData(FourthStageId, 4, 7)]
    [InlineData(FifthStageId, 4, 7)]
    public void EveryEventStageUsesValidatedSurvivorMissionsWithoutCombatSnapshot(
        int stageId,
        int survivorCount,
        int expectedMissionMask)
    {
        Assert.Equal(
            expectedMissionMask,
            BattleSettlementStagePolicy.ResolveEventMissionMaskWithoutCombatSnapshot(
                stageId,
                survivorCount));
    }

    private static async Task<GuestGameSession> AuthenticateGameAsync(
        ProtocolTestClient protocol,
        string deviceUuid,
        bool createPlayer)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{ApiPrefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = deviceUuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        if (createPlayer)
        {
            var create = await protocol.PostEncryptedAsync(
                $"{ApiPrefix}/user/create",
                ProtocolCrypto.FixedKey,
                new JsonObject { ["uuid"] = deviceUuid },
                userId,
                accessToken);
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        }

        var login = await protocol.PostEncryptedAsync(
            $"{ApiPrefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = deviceUuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new GuestGameSession(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            deviceUuid);
    }

    private static Task<ProtocolHttpResponse> PostEventTopAsync(
        ProtocolTestClient protocol,
        GuestGameSession session,
        string prefix = ApiPrefix) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/event/top",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["event_top_group_id"] = EventTopGroupId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostBattleStartAsync(
        ProtocolTestClient protocol,
        GuestGameSession session,
        JsonArray? deck = null,
        string prefix = ApiPrefix) =>
        PostBattleStartAsync(
            protocol,
            session,
            StageId,
            deck ?? DefaultBattleDeck(),
            prologueUnitId: 101,
            prefix: prefix);

    private static Task<ProtocolHttpResponse> PostBattleStartAsync(
        ProtocolTestClient protocol,
        GuestGameSession session,
        int stageId,
        JsonArray deck,
        int prologueUnitId,
        string prefix = ApiPrefix) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["stage_id"] = stageId,
                ["deck"] = deck,
                ["prologue_unit_id"] = prologueUnitId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostBattleFinishAsync(
        ProtocolTestClient protocol,
        GuestGameSession session,
        JsonObject request,
        string prefix = ApiPrefix) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostStoryEpisodeFinishAsync(
        ProtocolTestClient protocol,
        GuestGameSession session,
        int episodeId,
        string prefix = ApiPrefix) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/story/episode_finish",
            session.CryptoKey,
            new JsonObject { ["episode_id"] = episodeId },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostMissionListAsync(
        ProtocolTestClient protocol,
        GuestGameSession session) =>
        protocol.PostEncryptedAsync(
            $"{ApiPrefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostMissionClaimAsync(
        ProtocolTestClient protocol,
        GuestGameSession session,
        int missionId,
        string operationId) =>
        protocol.PostEncryptedAsync(
            $"{ApiPrefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(missionId) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static Task<ProtocolHttpResponse> PostEventShopPurchaseAsync(
        ProtocolTestClient protocol,
        GuestGameSession session) =>
        protocol.PostEncryptedAsync(
            $"{ApiPrefix}/shop/buy_item",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_category"] = EventShopPolicy.ShopCategory,
                ["shop_item_id"] = 910001,
                ["purchase_num"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static Task<ProtocolHttpResponse> PostEventShopListAsync(
        ProtocolTestClient protocol,
        GuestGameSession session) =>
        protocol.PostEncryptedAsync(
            $"{ApiPrefix}/shop/list",
            session.CryptoKey,
            new JsonObject
            {
                ["shop_categories"] = new JsonArray(EventShopPolicy.ShopCategory)
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static JsonArray DefaultBattleDeck() =>
        new(
            DeckPosition(1, 101),
            DeckPosition(3, 201));

    // Keep this lifecycle's expected base points separate from the dedicated
    // boosted-deck skip tests; exhibition rosters still use their fixed unit 901.
    private static JsonArray FourSurvivorBattleDeck() =>
        new(
            DeckPosition(1, 101),
            DeckPosition(2, 801),
            DeckPosition(3, 201),
            DeckPosition(4, 1001));

    private static JsonArray FirstEventExhibitionDeck() =>
        new(
            DeckPosition(1, 201),
            DeckPosition(2, 101),
            DeckPosition(3, 901));

    private static JsonArray ThirdEventExhibitionDeck() =>
        new(
            DeckPosition(1, 101),
            DeckPosition(2, 901),
            DeckPosition(3, 201));

    private static JsonObject BattleFinishBody(
        GuestGameSession session,
        bool fourSurvivors = false,
        IReadOnlyList<int>? enemyPositions = null)
    {
        var units = new JsonArray
        {
            new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
            new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }
        };
        if (fourSurvivors)
        {
            units.Insert(1, new JsonObject
            {
                ["unit_id"] = 801,
                ["pos"] = 2,
                ["hp"] = 288,
                ["life"] = 0
            });
            units.Add(new JsonObject
            {
                ["unit_id"] = 1001,
                ["pos"] = 4,
                ["hp"] = 288,
                ["life"] = 0
            });
        }

        return new JsonObject
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = units,
            ["enemies"] = new JsonArray(
                (enemyPositions ?? [1, 3])
                .Select(position => (JsonNode?)new JsonObject
                {
                    ["pos"] = position,
                    ["hp"] = 0
                })
                .ToArray()),
            ["summoned_units"] = new JsonArray()
        };
    }

    private static JsonObject ExhibitionBattleFinishBody(
        GuestGameSession session,
        IReadOnlyList<int>? enemyPositions = null) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                new JsonObject { ["unit_id"] = 201, ["pos"] = 1, ["hp"] = 336, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 101, ["pos"] = 2, ["hp"] = 288, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 901, ["pos"] = 3, ["hp"] = 1, ["life"] = 0 }),
            ["enemies"] = new JsonArray(
                (enemyPositions ?? [2, 3])
                .Select(position => (JsonNode?)new JsonObject
                {
                    ["pos"] = position,
                    ["hp"] = 0
                })
                .ToArray()),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject ThirdEventExhibitionFinishBody(GuestGameSession session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 901, ["pos"] = 2, ["hp"] = 1, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }),
            ["enemies"] = new JsonArray(
                new JsonObject { ["pos"] = 2, ["hp"] = 0 }),
            ["summoned_units"] = new JsonArray()
        };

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
        new()
        {
            ["slot"] = slot,
            ["auth_id"] = 0
        };

    private static void AssertCompletedFirstStage(JsonObject body)
    {
        Assert.Equal("1", RequiredString(body, "is_first_clear"));
        Assert.Equal("40", RequiredString(body["before_user_status"]!.AsObject(), "stamina"));
        Assert.Equal("30", RequiredString(body["user_status"]!.AsObject(), "stamina"));
        Assert.Equal("10", RequiredString(body["reward"]!.AsObject(), "skill_point"));
        Assert.Equal(
            ["50", "50", "50"],
            body["stage_mission_statuses"]!.AsArray()
                .Select(status => status!.GetValue<string>()));

        var rewards = body["rewards"]!.AsArray();
        var missionRewards = rewards
            .Where(reward => RequiredString(reward!.AsObject(), "reward_type") != "50")
            .ToArray();
        Assert.Equal(4, missionRewards.Length);
        AssertBattleReward(missionRewards[0], "10", "1002", "0", "20");
        AssertBattleReward(missionRewards[1], "20", "1101", "0", "5000");
        AssertBattleReward(missionRewards[2], "30", "2201", "30000006", "5");
        AssertBattleReward(missionRewards[3], "40", "1002", "0", "30");
        Assert.Single(rewards, reward =>
            RequiredString(reward!.AsObject(), "reward_type") == "50");
        var eventPoint = body["extends_rewards"]!["event_point"]!.AsObject();
        Assert.Equal("15", RequiredString(eventPoint, "stage_reward"));
        Assert.Equal("0", RequiredString(eventPoint, "effective_reward"));
    }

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

    private static void AssertFourSurvivorMissionRewards(JsonObject body)
    {
        var rewards = body["rewards"]!.AsArray();
        var missionRewards = rewards
            .Where(reward => RequiredString(reward!.AsObject(), "reward_type") != "50")
            .ToArray();
        Assert.Equal(4, missionRewards.Length);
        AssertBattleReward(missionRewards[0], "10", "1002", "0", "20");
        AssertBattleReward(missionRewards[1], "20", "1101", "0", "5000");
        AssertBattleReward(missionRewards[2], "30", "2201", "30000006", "5");
        AssertBattleReward(missionRewards[3], "40", "1002", "0", "30");
        Assert.Single(rewards, reward =>
            RequiredString(reward!.AsObject(), "reward_type") == "50");
    }

    private static void AssertEventTop(
        JsonObject body,
        long expectedEventPoint,
        int expectedClearCount,
        IReadOnlyList<string> expectedMissionStatuses,
        long? expectedTotalEventPoint = null)
    {
        var userEvent = Assert.Single(body["user_events"]!.AsArray())!.AsObject();
        Assert.Equal(EventGroupId.ToString(CultureInfo.InvariantCulture), RequiredString(
            userEvent,
            "event_group_id"));
        Assert.Equal(
            expectedEventPoint.ToString(CultureInfo.InvariantCulture),
            RequiredString(userEvent, "event_point"));
        Assert.Equal(
            (expectedTotalEventPoint ?? expectedEventPoint).ToString(
                CultureInfo.InvariantCulture),
            RequiredString(userEvent, "total_event_point"));

        var stages = body["user_stages"]!.AsArray();
        Assert.Equal(
            expectedClearCount > 0 ? ["5001101", "5001102"] : ["5001101"],
            stages.Select(stage => stage!["stage_id"]!.GetValue<string>()));
        var stage = Assert.IsType<JsonObject>(Assert.Single(
            stages, row => row!["stage_id"]!.GetValue<string>() == "5001101"));
        Assert.Equal(
            StageId.ToString(CultureInfo.InvariantCulture),
            RequiredString(stage, "stage_id"));
        Assert.Equal("1", RequiredString(stage, "is_opened"));
        Assert.Equal(
            expectedClearCount > 0 ? "1" : "0",
            RequiredString(stage, "is_cleared"));
        Assert.Equal(
            expectedMissionStatuses,
            stage["stage_mission_statuses"]!.AsArray()
                .Select(status => status!.GetValue<string>()));
    }

    private static void AssertVisibleEventStages(JsonObject body, params int[] stageIds) =>
        Assert.Equal(
            stageIds.Select(stageId => stageId.ToString(CultureInfo.InvariantCulture)),
            body["user_stages"]!.AsArray()
                .Select(stage => RequiredString(stage!.AsObject(), "stage_id")));

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static void AssertAssetsEqual(
        PlayerAssetBalances expected,
        PlayerAssetBalances actual)
    {
        Assert.Equal(expected.SkillPoints, actual.SkillPoints);
        Assert.Equal(expected.OrdinaryCoin, actual.OrdinaryCoin);
        Assert.Equal(expected.FreeCoin, actual.FreeCoin);
        Assert.Equal(expected.Items.ToArray(), actual.Items.ToArray());
        Assert.Equal(expected.GrowthEquipments.ToArray(), actual.GrowthEquipments.ToArray());
        Assert.Equal(expected.RuinAssets.ToArray(), actual.RuinAssets.ToArray());
        Assert.Equal(expected.MinigamePoint, actual.MinigamePoint);
        Assert.Equal(expected.ConquestPoint, actual.ConquestPoint);
    }

    private static PlayerAssetBalances ApplyBattleResponseAssets(
        PlayerAssetBalances before,
        JsonObject body)
    {
        var mutations = new List<PlayerAssetMutation>();
        var skillPoints = long.Parse(
            RequiredString(body["reward"]!.AsObject(), "skill_point"),
            CultureInfo.InvariantCulture);
        if (skillPoints > 0)
        {
            mutations.Add(new PlayerAssetMutation(
                FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                0,
                skillPoints));
        }

        foreach (var reward in body["rewards"]!.AsArray().Select(value => value!.AsObject()))
        {
            var assortmentType = int.Parse(
                RequiredString(reward, "any_type"),
                CultureInfo.InvariantCulture);
            if (assortmentType == 2202)
            {
                continue;
            }

            mutations.Add(new PlayerAssetMutation(
                assortmentType,
                long.Parse(RequiredString(reward, "any_id"), CultureInfo.InvariantCulture),
                long.Parse(RequiredString(reward, "any_num"), CultureInfo.InvariantCulture)));
        }

        return PlayerAssetPolicy.ApplyMutations(before, mutations);
    }

    private static void AssertUnitExperienceDelta(
        PlayerRecord before,
        PlayerRecord after,
        int expectedDelta,
        params int[] unitIds)
    {
        var beforeById = before.Units.ToDictionary(unit => unit.UnitId);
        var afterById = after.Units.ToDictionary(unit => unit.UnitId);
        foreach (var unitId in unitIds)
        {
            Assert.True(beforeById.TryGetValue(unitId, out var beforeUnit));
            Assert.True(afterById.TryGetValue(unitId, out var afterUnit));
            Assert.Equal(beforeUnit!.Exp + expectedDelta, afterUnit!.Exp);
        }
    }

    private sealed record PostStageFiveCompletion(
        PlayerAssetBalances Assets,
        BattleStaminaState Stamina,
        PlayerRecord Player,
        JsonObject FinishRequest,
        string ResponseJson);

    private sealed record GuestGameSession(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    internal sealed record SettlementCounts(
        long CompletedTickets,
        long StageProgressRows,
        long EventPointLedgerRows,
        long RewardLedgerRows,
        long AssetLedgerRows);

    internal sealed record EventShopLedgerRow(
        string EntryKind,
        int AssortmentType,
        long AssetId,
        long Delta);

    internal sealed class PostgresEventStageBattleScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresEventStageBattleScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresEventStageBattleScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_event_stage_battle_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await create.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                return new PostgresEventStageBattleScope(
                    schemaConnectionString,
                    schemaName,
                    connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public PostgresEventStageBattleFactory CreateFactory(bool tenStageCandidate = false) =>
            new(ConnectionString, tenStageCandidate);

        public PostgresEventStageBattleFactory CreateLaunchFactory(
            int eventGroupId,
            int eventTopGroupId,
            IReadOnlyList<int> publishedStageIds) =>
            new(ConnectionString, false, new LaunchFactoryProfile(
                eventGroupId,
                eventTopGroupId,
                publishedStageIds));

        public async Task<SettlementCounts> ReadSettlementCountsAsync(long userId) =>
            new(
                await CountAsync(
                    "SELECT COUNT(*) FROM battle_tickets " +
                    "WHERE user_id = @user_id AND state = 'completed';",
                    userId),
                await CountAsync(
                    "SELECT COUNT(*) FROM player_stage_progress " +
                    "WHERE user_id = @user_id AND stage_id = 5001101 " +
                    "AND clear_count = 1 AND mission_mask = 7;",
                    userId),
                await CountAsync(
                    "SELECT COUNT(*) FROM event_point_ledger WHERE user_id = @user_id;",
                    userId),
                await CountAsync(
                    "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                    userId),
                await CountAsync(
                    "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                    userId));

        public async Task<long> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt64(
                await command.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture);
        }

        public async Task GrantUnitsAsync(long userId, params int[] unitIds)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            const string sql =
                "INSERT INTO player_units (user_id, unit_id) " +
                "VALUES (@user_id, @unit_id) ON CONFLICT DO NOTHING;";
            foreach (var unitId in unitIds)
            {
                await using var command = new NpgsqlCommand(sql, connection, transaction);
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("unit_id", unitId);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            await transaction.CommitAsync();
        }

        public async Task<IReadOnlyList<EventShopLedgerRow>> ReadEventShopLedgerAsync(
            long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT entry_kind, assortment_type, asset_id, delta " +
                "FROM event_shop_ledger WHERE user_id = @user_id ORDER BY ledger_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<EventShopLedgerRow>();
            while (await reader.ReadAsync())
            {
                rows.Add(new EventShopLedgerRow(
                    reader.GetString(0),
                    reader.GetInt32(1),
                    reader.GetInt64(2),
                    reader.GetInt64(3)));
            }

            return rows;
        }

        public async Task RefillStaminaAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_battle_stamina SET current_stamina = max_stamina, " +
                "reserved_stamina = 0 WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SetStaminaAsync(long userId, int currentStamina, int reservedStamina)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_battle_stamina SET current_stamina = @current_stamina, " +
                "reserved_stamina = @reserved_stamina WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("current_stamina", currentStamina);
            command.Parameters.AddWithValue("reserved_stamina", reservedStamina);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task DowngradeEventShopOperationSnapshotAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_operations SET response_json = " +
                "(SELECT json_build_object('order_id', order_id::text)::text " +
                "FROM event_shop_orders WHERE user_id = @user_id " +
                "ORDER BY created_at, order_id LIMIT 1) " +
                "WHERE user_id = @user_id AND route = 'event_shop/buy_item' " +
                "AND state = 'completed';",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SeedLegacyCurrentEventRevisionWithoutNativeCombatClosureAsync(
            Guid revisionId)
        {
            const string sql =
                "UPDATE event_release_revisions SET published_stage_ids = " +
                "ARRAY[5001101, 5001102, 5001103, 5001104, 5001105, 5001106]::INTEGER[] " +
                "WHERE revision_id = @revision_id AND event_group_id = 1 AND content_state = 40;";
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("revision_id", revisionId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await drop.ExecuteNonQueryAsync();
        }
    }

    internal sealed class PostgresEventStageBattleFactory(
        string connectionString,
        bool tenStageCandidate,
        LaunchFactoryProfile? launchProfile = null) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.PublicBeta.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("LostFlag:ResourceVersion", "1");
            builder.UseSetting("PublicBeta:Enabled", "true");
            builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "true");
            builder.UseSetting("PublicBeta:RequireResourceSnapshot", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "true");
            builder.UseSetting("Localization:Enabled", "false");
            builder.UseSetting("Resources:OverrideContentRoot", string.Empty);
            builder.UseSetting("Resources:OverrideSnapshotPath", string.Empty);
            builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
            builder.UseSetting("Events:EnablePublishedEvents", "true");
            builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            builder.UseSetting("Events:EnableEventStageBattles", "true");
            builder.UseSetting("Events:ScheduleTime", "2026-08-30T12:00:00+08:00");
            if (launchProfile is not null)
            {
                builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "false");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
                builder.UseSetting("Events:RecoveredCatalogFileName", LaunchEventStageCatalog.CandidateCatalogFileName);
                builder.UseSetting("Events:LaunchStageClosureFileName", LaunchEventStageCatalog.FileName);
                builder.UseSetting("Events:Definitions:0:EventGroupId", launchProfile.EventGroupId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Events:Definitions:0:EventTopGroupId", launchProfile.EventTopGroupId.ToString(CultureInfo.InvariantCulture));
                foreach (var (stageId, index) in launchProfile.PublishedStageIds.Select((stageId, index) => (stageId, index)))
                {
                    builder.UseSetting($"Events:Definitions:0:PublishedStageIds:{index}", stageId.ToString(CultureInfo.InvariantCulture));
                }
            }
            if (tenStageCandidate)
            {
                builder.UseSetting(
                    "Events:NativeCombatLedgerFileName",
                    EventNativeCombatDependencyLedgerCatalog.TenStageFileName);
                foreach (var (stageId, index) in P1EventStageScenarios.FirstTen
                             .Select((scenario, index) => (scenario.StageId, index)))
                {
                    builder.UseSetting(
                        $"Events:Definitions:0:PublishedStageIds:{index}",
                        stageId.ToString(CultureInfo.InvariantCulture));
                }

                foreach (var (episodeId, index) in P1EventStageScenarios.TenStagePublishedEpisodeIds
                             .Select((episodeId, index) => (episodeId, index)))
                {
                    builder.UseSetting(
                        $"Events:Definitions:0:PublishedEpisodeIds:{index}",
                        episodeId.ToString(CultureInfo.InvariantCulture));
                }
            }
            builder.ConfigureServices(
                services =>
                {
                    if (launchProfile is not null)
                    {
                        services.AddOptions<EventOptions>().PostConfigure<RecoveredEventCatalog>((options, launchCatalog) =>
                        {
                            launchCatalog.TryGetGroup(launchProfile.EventGroupId, out var group);
                            options.Definitions.Clear();
                            options.Definitions.Add(new EventDefinition
                            {
                                EventGroupId = launchProfile.EventGroupId,
                                EventTopGroupId = launchProfile.EventTopGroupId,
                                Key = $"launch-event-{launchProfile.EventGroupId}",
                                Template = "StoryEvent",
                                StartsAt = EventClock.GetUtcNow().AddDays(-25),
                                EndsAt = EventClock.GetUtcNow().AddDays(5),
                                PublishedStageIds = launchProfile.PublishedStageIds.ToList(),
                                PublishedEpisodeIds = group!.Episodes.Select(e => e.EpisodeId).ToList(),
                                PublishedExhibitionStageIds = group.ExhibitionStages.Select(e => e.ExhibitionStageId).ToList()
                            });
                        });
                    }
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(EventClock);
                    services.RemoveAll<IEventBattleDropRandomSource>();
                    services.AddSingleton<IEventBattleDropRandomSource,
                        LastValueEventBattleDropRandomSource>();
                    services.RemoveAll<IContentReleaseReferenceValidator>();
                    services.AddSingleton<ContentReleaseReferenceValidator>();
                    services.AddSingleton<IContentReleaseReferenceValidator>(services =>
                        new ActivityProtocolReferenceValidator(
                            services.GetRequiredService<ContentReleaseReferenceValidator>()));
                });
        }
    }

    private sealed class LastValueEventBattleDropRandomSource : IEventBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => exclusiveUpperBound - 1;
    }

    private sealed class ActivityProtocolReferenceValidator(
        ContentReleaseReferenceValidator productionValidator) : IContentReleaseReferenceValidator
    {
        public async Task<ContentReleaseReferenceValidation> ValidateAsync(
            ContentReleaseSnapshot snapshot,
            DateTimeOffset validatedAtUtc,
            CancellationToken cancellationToken)
        {
            var validation = await productionValidator.ValidateAsync(
                snapshot,
                validatedAtUtc,
                cancellationToken);
            return new ContentReleaseReferenceValidation(
                validation.ValidatedAtUtc,
                validation.Issues
                    .Where(issue =>
                        !string.Equals(
                            issue.Field,
                            "gachaRevision",
                            StringComparison.Ordinal) ||
                        !ExpectedGachaBlockerCodes.Contains(issue.Code))
                    .ToArray());
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}

internal sealed record LaunchFactoryProfile(
    int EventGroupId,
    int EventTopGroupId,
    IReadOnlyList<int> PublishedStageIds);
