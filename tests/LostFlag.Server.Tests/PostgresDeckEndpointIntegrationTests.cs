using System.Globalization;
using System.Net;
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

public sealed class PostgresDeckEndpointIntegrationTests
{
    private const string Q303MainlineV21Revision =
        "lostflag-mainline-bundle/v21;ledger=mainline-stage-ledger-740-v1;" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501,503-510";
    private const string Q303RewardV22Revision = "lostflag-rewards-aggregate/v22";
    private const string Q10MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v10";
    private const string Q11RewardV29Revision = "lostflag-rewards-aggregate/v29";
    private const string Q11MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v11";
    private const string Q12MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v12";
    private const string Q12RewardV30Revision = "lostflag-rewards-aggregate/v30";
    private const string Q13MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v13";
    private const string Q13RewardV31Revision = "lostflag-rewards-aggregate/v31";
    private const string Q14MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v14";
    private const string Q14RewardV32Revision = "lostflag-rewards-aggregate/v32";
    private const string Q15MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v15";
    private const string Q18RewardV36Revision = "lostflag-rewards-aggregate/v36";
    private const string Q16MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v16";
    private const string Q17MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v17";
    private const string Q18MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v18";
    private const string Q19ThroughQ21MainlineRewardComponentRevision =
        "battle-mainline-ledger-batch-740/v19";
    private const string Q502MainlineV23Revision =
        "lostflag-mainline-bundle/v23;ledger=mainline-stage-ledger-740-v1;" +
        "prefix=110110;" +
        "stages=101-108,201-203,205-208,301-306,308-310," +
        "401-402,404-406,408-410,501-510,601-610";
    private const string Q502RewardV24Revision = "lostflag-rewards-aggregate/v24";
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedNormalDeckSavePersistsAcrossFactoryRebuildAndClearDoesNotReseed(
        string prefix)
    {
        await using var scope = await PostgresDeckEndpointScope.CreateAsync();
        SessionCredentials session;
        int authId;
        long userId;
        long assetLedgerCountBeforeDeckSave;

        using (var factory = scope.CreateFactory(randomValues: [55, 0]))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);

            var tutorial = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = 4000101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);
            Assert.Equal(
                10,
                protocol.DecryptResponseBody(tutorial, session.CryptoKey)["prizes"]!.AsArray().Count);

            var draw = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject
                {
                    ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
                },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "postgres-deck-endpoint-setup-draw-001");
            Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
            var prize = Assert.Single(
                protocol.DecryptResponseBody(draw, session.CryptoKey)["prizes"]!.AsArray())!
                .AsObject();
            Assert.Equal("2501", RequiredString(prize, "any_type"));
            authId = int.Parse(RequiredString(prize, "uq"), CultureInfo.InvariantCulture);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            assetLedgerCountBeforeDeckSave = await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId);

            var save = await protocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                session.CryptoKey,
                BuildDeckSaveBody(Position(1, 101, (1, authId))),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);

            AssertDeckWithEquipment(
                protocol.DecryptResponseBody(save, session.CryptoKey),
                authId);
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);

            var preload = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/preload",
                reauthenticated,
                new JsonObject());
            var home = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/home",
                reauthenticated,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            AssertPreloadOwnsStarterAndEquipment(
                rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey),
                authId);
            var homeBody = rebuiltProtocol.DecryptResponseBody(home, reauthenticated.CryptoKey);
            AssertProjectionOwnsStarterAndEquipment(homeBody, authId);
            AssertDeckWithEquipment(homeBody, authId);

            var clear = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                reauthenticated.CryptoKey,
                BuildDeckSaveBody(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            Assert.Equal(HttpStatusCode.OK, clear.StatusCode);
            AssertEmptyDeck(rebuiltProtocol.DecryptResponseBody(clear, reauthenticated.CryptoKey));
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);

            var preload = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/preload",
                reauthenticated,
                new JsonObject());
            var home = await PostEncryptedAsync(
                rebuiltProtocol,
                prefix,
                "/user/home",
                reauthenticated,
                new JsonObject());
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            AssertPreloadOwnsStarterAndEquipment(
                rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey),
                authId);
            var homeBody = rebuiltProtocol.DecryptResponseBody(home, reauthenticated.CryptoKey);
            AssertProjectionOwnsStarterAndEquipment(homeBody, authId);
            AssertEmptyDeck(homeBody);
        }

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_decks WHERE user_id = @user_id AND deck_id = 1;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_deck_positions WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_deck_position_equipments WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND auth_id = @auth_id;",
            userId,
            authId));
        Assert.Equal(assetLedgerCountBeforeDeckSave, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PersistedNormalDeckBattleFinishesAfterApplicationRebuildAndReplaysOnce(
        string prefix)
    {
        await using var scope = await PostgresDeckEndpointScope.CreateAsync();
        SessionCredentials session;
        int authId;
        int equipmentId;
        long userId;
        Guid firstContentReleaseRevisionId;

        using (var factory = scope.CreateFactory(
                   randomValues: [55, 0],
                   enableBattleSettlement: true))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);

            var tutorial = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = 4000101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

            var draw = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject
                {
                    ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
                },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "postgres-deck-battle-setup-draw-001");
            Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
            var prize = Assert.Single(
                protocol.DecryptResponseBody(draw, session.CryptoKey)["prizes"]!.AsArray())!
                .AsObject();
            Assert.Equal("2501", RequiredString(prize, "any_type"));
            equipmentId = int.Parse(
                RequiredString(prize, "any_id"),
                CultureInfo.InvariantCulture);
            authId = int.Parse(RequiredString(prize, "uq"), CultureInfo.InvariantCulture);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var save = await protocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                session.CryptoKey,
                BuildDeckSaveBody(Position(1, 101, (1, authId))),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);

            await scope.SetBattleUnitStateAsync(
                userId,
                unitId: 101,
                level: 2,
                exp: 40,
                promotionLevel: 1,
                unitRank: 2,
                skillMaxStep: 4,
                skillId: 400010101,
                skillLevel: 2);

            var firstRelease = await factory.Services
                .GetRequiredService<IContentReleaseStore>()
                .PublishContentReleaseAsync(
                    "battle-ticket-content-a",
                    "activity-battle-test-a",
                    DateTimeOffset.UtcNow.AddHours(-1),
                    CancellationToken.None,
                    gachaRevision: NormalGachaAlphaPolicy.PoolRevision,
                    missionRevision: MissionReleaseCatalog.Revision);
            firstContentReleaseRevisionId = firstRelease.RevisionId;

            var start = await protocol.PostEncryptedAsync(
                $"{prefix}/quest/battle_start",
                session.CryptoKey,
                BattleStartBody(session, authId),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
            Assert.Equal(1, await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_tickets " +
                "WHERE user_id = @user_id AND state = 'active';",
                userId));
        }

        await scope.SetBattleUnitStateAsync(
            userId,
            unitId: 101,
            level: 5,
            exp: 90,
            promotionLevel: 2,
            unitRank: 3,
            skillMaxStep: 5,
            skillId: 400010101,
            skillLevel: 5);

        using var rebuiltFactory = scope.CreateFactory(enableBattleSettlement: true);
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var settlement = rebuiltFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var frozenTicket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var frozenPosition = Assert.Single(frozenTicket!.Deck);
        Assert.Equal(101, frozenPosition.UnitId);
        var frozenUnit = Assert.IsType<BattleUnitStateSnapshot>(frozenPosition.UnitState);
        Assert.Equal(2, frozenUnit.Level);
        Assert.Equal(40, frozenUnit.Exp);
        Assert.Equal(1, frozenUnit.PromotionLevel);
        Assert.Equal(2, frozenUnit.UnitRank);
        Assert.Equal(4, frozenUnit.SkillMaxStep);
        var frozenSkill = Assert.Single(frozenUnit.SkillOverrides);
        Assert.Equal(0, frozenSkill.LearningType);
        Assert.Equal(1, frozenSkill.SkillSlot);
        Assert.Equal(400010101, frozenSkill.SkillId);
        Assert.Equal(2, frozenSkill.SkillLevel);
        var frozenEquipment = Assert.Single(frozenPosition.Equipments);
        Assert.Equal(authId, frozenEquipment.AuthId);
        Assert.Equal(equipmentId, frozenEquipment.EquipmentId);
        Assert.Equal("57701", frozenEquipment.MasterRevision);
        Assert.Equal(firstContentReleaseRevisionId, frozenTicket.ContentReleaseRevisionId);

        var secondRelease = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                "battle-ticket-content-b",
                "activity-battle-test-b",
                DateTimeOffset.UtcNow.AddMinutes(-30),
                CancellationToken.None,
                gachaRevision: NormalGachaAlphaPolicy.PoolRevision,
                missionRevision: MissionReleaseCatalog.Revision);
        var ticketAfterReleaseSwitch = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.Equal(
            firstContentReleaseRevisionId,
            ticketAfterReleaseSwitch!.ContentReleaseRevisionId);
        var snapshotMutation = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.ExecuteAsync(
                "UPDATE battle_tickets SET content_release_revision_id = @revision_id " +
                "WHERE user_id = @user_id;",
                userId,
                secondRelease.RevisionId));
        Assert.Equal(PostgresErrorCodes.RaiseException, snapshotMutation.SqlState);
        var unitSnapshotMutation = await Assert.ThrowsAsync<PostgresException>(() =>
            scope.ExecuteAsync(
                "UPDATE battle_tickets SET deck_json = " +
                "jsonb_set(deck_json, '{0,UnitState,Level}', '99'::jsonb, false) " +
                "WHERE user_id = @user_id;",
                userId,
                secondRelease.RevisionId));
        Assert.Equal(PostgresErrorCodes.RaiseException, unitSnapshotMutation.SqlState);

        var finish = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            BattleFinishBody(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBodyJson = rebuiltProtocol.DecryptResponseBody(
            finish,
            session.CryptoKey).ToJsonString();
        var finishBody = JsonNode.Parse(finishBodyJson)!.AsObject();
        Assert.Equal("1", RequiredString(finishBody, "is_first_clear"));
        AssertFrozenBattleUnitProjection(finishBody["before_user_units"]!.AsArray());
        AssertFrozenBattleUnitProjection(finishBody["user_units"]!.AsArray());
        Assert.Equal(
            new[] { "50", "0", "0" },
            finishBody["stage_mission_statuses"]!.AsArray()
                .Select(status => status!.GetValue<string>()));

        var rewardLedgerCount = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId);
        var assetLedgerCount = await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId);
        Assert.True(rewardLedgerCount > 0);

        var replay = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            BattleFinishBody(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBodyJson,
            rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(rewardLedgerCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId));
        Assert.Equal(assetLedgerCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_tickets " +
            "WHERE user_id = @user_id AND state = 'completed';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stage_progress " +
            "WHERE user_id = @user_id AND stage_id = 110110101 " +
            "AND clear_count = 1 AND mission_mask = 1;",
            userId));
    }

    [Fact]
    public async Task PersistedQ503V20V21TicketFinishesAndReplaysAfterQ303V21V22ReleaseTransition()
    {
        await using var scope = await PostgresDeckEndpointScope.CreateAsync();
        SessionCredentials session;
        long userId;
        Guid legacyReleaseRevisionId;

        using (var factory = scope.CreateFactory(enableBattleSettlement: true))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, "/api0000");
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var legacyRelease = await factory.Services
                .GetRequiredService<IContentReleaseStore>()
                .PublishContentReleaseAsync(
                    $"q503-reward-v21-{Guid.NewGuid():N}",
                    "activity-battle-test-v20-v21",
                    DateTimeOffset.UtcNow.AddMinutes(-10),
                    CancellationToken.None,
                    rewardRevision: "lostflag-rewards-aggregate/v21",
                    mainlineRevision: MainlineReleaseCatalog.Q5BossBatchRevision);
            legacyReleaseRevisionId = legacyRelease.RevisionId;
            Assert.Equal("lostflag-rewards-aggregate/v21", legacyRelease.Snapshot.RewardRevision);
            Assert.Equal(
                MainlineReleaseCatalog.Q5BossBatchRevision,
                legacyRelease.Snapshot.MainlineRevision);

            var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
            var start = await settlement.StartAsync(
                userId,
                session.SessionId,
                QuestOptions.Q503NormalStageId,
                [new BattleDeckPositionSnapshot(1, 101)],
                "q503-v20-v21-start",
                DateTimeOffset.UtcNow,
                CancellationToken.None,
                contentReleaseRevisionId: legacyReleaseRevisionId,
                importLegacyTicketWithoutDropSnapshot: true);
            Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);

            var frozenTicket = await settlement.GetTicketAsync(
                userId,
                session.SessionId,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.NotNull(frozenTicket);
            Assert.Equal(legacyReleaseRevisionId, frozenTicket!.ContentReleaseRevisionId);
        }

        using var rebuiltFactory = scope.CreateFactory(enableBattleSettlement: true);
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var rebuiltSettlement = rebuiltFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var reloadedTicket = await rebuiltSettlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(reloadedTicket);
        Assert.Equal(legacyReleaseRevisionId, reloadedTicket!.ContentReleaseRevisionId);

        var currentRelease = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"q303-current-v21-v22-{Guid.NewGuid():N}",
                "activity-battle-test-v21-v22",
                DateTimeOffset.UtcNow.AddMinutes(1),
                CancellationToken.None,
                rewardRevision: Q303RewardV22Revision,
                mainlineRevision: Q303MainlineV21Revision);
        Assert.Equal(Q303MainlineV21Revision, currentRelease.Snapshot.MainlineRevision);
        Assert.Equal(Q303RewardV22Revision, currentRelease.Snapshot.RewardRevision);

        var rewardLedgerCountBeforeFinish = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId);
        var assetLedgerCountBeforeFinish = await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId);
        var finishRequest = BattleFinishBody(session);
        finishRequest["enemies"] = new JsonArray(
            new JsonObject { ["pos"] = 1, ["hp"] = 0 },
            new JsonObject { ["pos"] = 2, ["hp"] = 0 },
            new JsonObject { ["pos"] = 3, ["hp"] = 0 },
            new JsonObject { ["pos"] = 5, ["hp"] = 0 });
        finishRequest["skip_stage_ids"] = new JsonArray();

        var finish = await PostEncryptedAsync(
            rebuiltProtocol,
            "/api0000",
            "/quest/battle_finish",
            session,
            finishRequest);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBodyJson = rebuiltProtocol.DecryptResponseBody(
            finish,
            session.CryptoKey).ToJsonString();
        var finishBody = JsonNode.Parse(finishBodyJson)!.AsObject();
        Assert.Equal("96", RequiredString(finishBody["reward"]!.AsObject(), "skill_point"));
        Assert.Equal(
            rewardLedgerCountBeforeFinish + 5,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            assetLedgerCountBeforeFinish + 2,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));

        var replay = await PostEncryptedAsync(
            rebuiltProtocol,
            "/api0000",
            "/quest/battle_finish",
            session,
            finishRequest);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBodyJson,
            rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            rewardLedgerCountBeforeFinish + 5,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            assetLedgerCountBeforeFinish + 2,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));
    }

    [Fact]
    public async Task PersistedQ303V21V22TicketFinishesAndReplaysAfterQ502V23V24ReleaseTransition()
    {
        await using var scope = await PostgresDeckEndpointScope.CreateAsync();
        SessionCredentials session;
        long userId;
        Guid legacyReleaseRevisionId;

        using (var factory = scope.CreateFactory(enableBattleSettlement: true))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, "/api0000");
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var legacyRelease = await factory.Services
                .GetRequiredService<IContentReleaseStore>()
                .PublishContentReleaseAsync(
                    $"q303-reward-v22-{Guid.NewGuid():N}",
                    "activity-battle-test-v21-v22",
                    DateTimeOffset.UtcNow.AddMinutes(-10),
                    CancellationToken.None,
                    rewardRevision: Q303RewardV22Revision,
                    mainlineRevision: Q303MainlineV21Revision);
            legacyReleaseRevisionId = legacyRelease.RevisionId;
            Assert.Equal(Q303RewardV22Revision, legacyRelease.Snapshot.RewardRevision);
            Assert.Equal(Q303MainlineV21Revision, legacyRelease.Snapshot.MainlineRevision);

            var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
            var start = await settlement.StartAsync(
                userId,
                session.SessionId,
                QuestOptions.Q303NormalStageId,
                [new BattleDeckPositionSnapshot(1, 101)],
                "q303-v21-v22-start",
                DateTimeOffset.UtcNow,
                CancellationToken.None,
                contentReleaseRevisionId: legacyReleaseRevisionId,
                importLegacyTicketWithoutDropSnapshot: true);
            Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);

            var frozenTicket = await settlement.GetTicketAsync(
                userId,
                session.SessionId,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.NotNull(frozenTicket);
            Assert.Equal(legacyReleaseRevisionId, frozenTicket!.ContentReleaseRevisionId);
        }

        using var rebuiltFactory = scope.CreateFactory(enableBattleSettlement: true);
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var rebuiltSettlement = rebuiltFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var reloadedTicket = await rebuiltSettlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(reloadedTicket);
        Assert.Equal(legacyReleaseRevisionId, reloadedTicket!.ContentReleaseRevisionId);

        var currentRelease = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"q502-current-v23-v24-{Guid.NewGuid():N}",
                "activity-battle-test-v23-v24",
                DateTimeOffset.UtcNow.AddMinutes(1),
                CancellationToken.None,
                rewardRevision: Q502RewardV24Revision,
                mainlineRevision: MainlineReleaseCatalog.Q502CorrectionRevision);
        Assert.Equal(Q502MainlineV23Revision, currentRelease.Snapshot.MainlineRevision);
        Assert.Equal(Q502RewardV24Revision, currentRelease.Snapshot.RewardRevision);
        Assert.Equal(
            MainlineReleaseCatalog.Q502CorrectionRevision,
            currentRelease.Snapshot.MainlineRevision);

        var ticketAfterReleaseSwitch = await rebuiltSettlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(ticketAfterReleaseSwitch);
        Assert.Equal(legacyReleaseRevisionId, ticketAfterReleaseSwitch!.ContentReleaseRevisionId);

        var rewardLedgerCountBeforeFinish = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId);
        var assetLedgerCountBeforeFinish = await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId);
        var finishRequest = BattleFinishBody(session);
        finishRequest["enemies"] = new JsonArray(
            new JsonObject { ["pos"] = 1, ["hp"] = 0 },
            new JsonObject { ["pos"] = 2, ["hp"] = 0 },
            new JsonObject { ["pos"] = 3, ["hp"] = 0 },
            new JsonObject { ["pos"] = 5, ["hp"] = 0 });
        finishRequest["skip_stage_ids"] = new JsonArray();

        var finish = await PostEncryptedAsync(
            rebuiltProtocol,
            "/api0000",
            "/quest/battle_finish",
            session,
            finishRequest);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBodyJson = rebuiltProtocol.DecryptResponseBody(
            finish,
            session.CryptoKey).ToJsonString();
        var finishBody = JsonNode.Parse(finishBodyJson)!.AsObject();
        Assert.Equal("65", RequiredString(finishBody["reward"]!.AsObject(), "skill_point"));
        Assert.Equal(
            rewardLedgerCountBeforeFinish + 5,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            assetLedgerCountBeforeFinish + 2,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));

        var replay = await PostEncryptedAsync(
            rebuiltProtocol,
            "/api0000",
            "/quest/battle_finish",
            session,
            finishRequest);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBodyJson,
            rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            rewardLedgerCountBeforeFinish + 5,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            assetLedgerCountBeforeFinish + 2,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));
    }

    [Fact]
    public async Task PersistedQ1801V35V36TicketFinishesAndReplaysAfterQ19ThroughQ21V36V37Transition()
    {
        await using var scope = await PostgresDeckEndpointScope.CreateAsync();
        SessionCredentials session;
        long userId;
        Guid legacyReleaseRevisionId;

        using (var factory = scope.CreateFactory(enableBattleSettlement: true))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, "/api0000");
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var legacyRelease = await factory.Services
                .GetRequiredService<IContentReleaseStore>()
                .PublishContentReleaseAsync(
                    $"q1801-reward-v36-{Guid.NewGuid():N}",
                    "activity-battle-test-v35-v36",
                    DateTimeOffset.UtcNow.AddMinutes(-10),
                    CancellationToken.None,
                    rewardRevision: Q18RewardV36Revision,
                    mainlineRevision: MainlineReleaseCatalog.Q18BatchRevision);
            legacyReleaseRevisionId = legacyRelease.RevisionId;
            Assert.Equal(Q18RewardV36Revision, legacyRelease.Snapshot.RewardRevision);
            Assert.Equal(
                MainlineReleaseCatalog.Q18BatchRevision,
                legacyRelease.Snapshot.MainlineRevision);

            var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
            var start = await settlement.StartAsync(
                userId,
                session.SessionId,
                110111801,
                [new BattleDeckPositionSnapshot(1, 101)],
                "q1801-v35-v36-start",
                DateTimeOffset.UtcNow,
                CancellationToken.None,
                contentReleaseRevisionId: legacyReleaseRevisionId,
                importLegacyTicketWithoutDropSnapshot: true);
            Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);

            var frozenTicket = await settlement.GetTicketAsync(
                userId,
                session.SessionId,
                DateTimeOffset.UtcNow,
                CancellationToken.None);
            Assert.NotNull(frozenTicket);
            Assert.Equal(legacyReleaseRevisionId, frozenTicket!.ContentReleaseRevisionId);
        }

        using var rebuiltFactory = scope.CreateFactory(enableBattleSettlement: true);
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var rebuiltSettlement = rebuiltFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var reloadedTicket = await rebuiltSettlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(reloadedTicket);
        Assert.Equal(legacyReleaseRevisionId, reloadedTicket!.ContentReleaseRevisionId);

        Assert.Equal(
            "lostflag-mainline-bundle/v28;ledger=mainline-stage-ledger-740-v1;" +
            "prefix=110110;" +
            "stages=101-108,201-203,205-208,301-306,308-310," +
            "401-402,404-406,408-410,501-510,601-610,701-706,708-710,801-810,901-910;" +
            "next_prefix=110111;next_stages=001-002,005-010,101-108,110",
            MainlineReleaseCatalog.Q11PartialBatchRevision);
        Assert.Equal(
            98,
            MainlineReleaseCatalog.GetPublishedStageIds(
                MainlineReleaseCatalog.Q11PartialBatchRevision).Count);
        Assert.Equal(
            "lostflag-mainline-bundle/v29;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q12-partial;published=107",
            MainlineReleaseCatalog.Q12PartialBatchRevision);
        Assert.Equal(
            107,
            MainlineReleaseCatalog.GetPublishedStageIds(
                MainlineReleaseCatalog.Q12PartialBatchRevision).Count);
        Assert.Equal(
            "lostflag-mainline-bundle/v30;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q13-partial;published=116",
            MainlineReleaseCatalog.Q13PartialBatchRevision);
        Assert.Equal(
            116,
            MainlineReleaseCatalog.GetPublishedStageIds(
                MainlineReleaseCatalog.Q13PartialBatchRevision).Count);
        Assert.Equal(
            "lostflag-mainline-bundle/v31;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q14-partial;published=125",
            MainlineReleaseCatalog.Q14PartialBatchRevision);
        Assert.Equal(
            125,
            MainlineReleaseCatalog.GetPublishedStageIds(
                MainlineReleaseCatalog.Q14PartialBatchRevision).Count);
        Assert.Equal(
            "lostflag-mainline-bundle/v32;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q15;published=135",
            MainlineReleaseCatalog.Q15BatchRevision);
        Assert.Equal(
            135,
            MainlineReleaseCatalog.GetPublishedStageIds(
                MainlineReleaseCatalog.Q15BatchRevision).Count);
        Assert.Equal(
            "lostflag-mainline-bundle/v33;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q16;published=145",
            MainlineReleaseCatalog.Q16BatchRevision);
        Assert.Equal(
            145,
            MainlineReleaseCatalog.GetPublishedStageIds(
                MainlineReleaseCatalog.Q16BatchRevision).Count);
        Assert.Equal(
            "lostflag-mainline-bundle/v34;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q17;published=155",
            MainlineReleaseCatalog.Q17BatchRevision);
        Assert.Equal(
            "lostflag-mainline-bundle/v35;ledger=mainline-stage-ledger-740-v1;" +
            "batch=q18;published=165",
            MainlineReleaseCatalog.Q18BatchRevision);
        Assert.Equal(
            "lostflag-mainline-bundle/v37;ledger=mainline-stage-ledger-740-v1;" +
            $"native_combat_dependency_ledger={NativeCombatDependencyLedgerCatalog.RevisionId};" +
            "batch=q19-q21-partial;published=189",
            MainlineReleaseCatalog.Revision);
        Assert.Equal("lostflag-rewards-aggregate/v39", RewardReleaseCatalog.Revision);
        Assert.DoesNotContain(
            Q10MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q11MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q12MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q13MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q14MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q15MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q16MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q17MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.DoesNotContain(
            Q18MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        Assert.Contains(
            Q19ThroughQ21MainlineRewardComponentRevision,
            RewardReleaseCatalog.ComponentRevisions);
        var q11Release = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"q11-historical-v28-v29-{Guid.NewGuid():N}",
                "activity-battle-test-v28-v29",
                DateTimeOffset.UtcNow,
                CancellationToken.None,
                rewardRevision: Q11RewardV29Revision,
                mainlineRevision: MainlineReleaseCatalog.Q11PartialBatchRevision);
        Assert.Equal(
            MainlineReleaseCatalog.Q11PartialBatchRevision,
            q11Release.Snapshot.MainlineRevision);
        Assert.Equal(Q11RewardV29Revision, q11Release.Snapshot.RewardRevision);
        var q12Release = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"q12-historical-v29-v30-{Guid.NewGuid():N}",
                "activity-battle-test-v29-v30",
                DateTimeOffset.UtcNow.AddMinutes(1),
                CancellationToken.None,
                rewardRevision: Q12RewardV30Revision,
                mainlineRevision: MainlineReleaseCatalog.Q12PartialBatchRevision);
        Assert.Equal(
            MainlineReleaseCatalog.Q12PartialBatchRevision,
            q12Release.Snapshot.MainlineRevision);
        Assert.Equal(Q12RewardV30Revision, q12Release.Snapshot.RewardRevision);
        var q13Release = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"q13-historical-v30-v31-{Guid.NewGuid():N}",
                "activity-battle-test-v30-v31",
                DateTimeOffset.UtcNow.AddMinutes(2),
                CancellationToken.None,
                rewardRevision: Q13RewardV31Revision,
                mainlineRevision: MainlineReleaseCatalog.Q13PartialBatchRevision);
        Assert.Equal(
            MainlineReleaseCatalog.Q13PartialBatchRevision,
            q13Release.Snapshot.MainlineRevision);
        Assert.Equal(Q13RewardV31Revision, q13Release.Snapshot.RewardRevision);
        var q14Release = await rebuiltFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"q14-historical-v31-v32-{Guid.NewGuid():N}",
                "activity-battle-test-v31-v32",
                DateTimeOffset.UtcNow.AddMinutes(3),
                CancellationToken.None,
                rewardRevision: Q14RewardV32Revision,
                mainlineRevision: MainlineReleaseCatalog.Q14PartialBatchRevision);
        Assert.Equal(
            MainlineReleaseCatalog.Q14PartialBatchRevision,
            q14Release.Snapshot.MainlineRevision);
        Assert.Equal(Q14RewardV32Revision, q14Release.Snapshot.RewardRevision);
        var currentRelease = await rebuiltFactory.Services
                .GetRequiredService<IContentReleaseStore>()
                .PublishContentReleaseAsync(
                $"q19-q21-current-v36-v37-{Guid.NewGuid():N}",
                "activity-battle-test-v36-v37",
                DateTimeOffset.UtcNow.AddMinutes(4),
                CancellationToken.None,
                mainlineRevision: MainlineReleaseCatalog.Revision);
        Assert.Equal(MainlineReleaseCatalog.Revision, currentRelease.Snapshot.MainlineRevision);
        Assert.Equal(RewardReleaseCatalog.Revision, currentRelease.Snapshot.RewardRevision);

        var ticketAfterReleaseSwitch = await rebuiltSettlement.GetTicketAsync(
            userId,
            session.SessionId,
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        Assert.NotNull(ticketAfterReleaseSwitch);
        Assert.Equal(legacyReleaseRevisionId, ticketAfterReleaseSwitch!.ContentReleaseRevisionId);

        var rewardLedgerCountBeforeFinish = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId);
        var assetLedgerCountBeforeFinish = await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId);
        var finishRequest = BattleFinishBody(session);
        finishRequest["enemies"] = new JsonArray(
            new JsonObject { ["pos"] = 2, ["hp"] = 0 },
            new JsonObject { ["pos"] = 5, ["hp"] = 0 });
        finishRequest["skip_stage_ids"] = new JsonArray();

        var finish = await PostEncryptedAsync(
            rebuiltProtocol,
            "/api0000",
            "/quest/battle_finish",
            session,
            finishRequest);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBodyJson = rebuiltProtocol.DecryptResponseBody(
            finish,
            session.CryptoKey).ToJsonString();
        var finishBody = JsonNode.Parse(finishBodyJson)!.AsObject();
        Assert.Equal("129", RequiredString(finishBody["reward"]!.AsObject(), "skill_point"));
        Assert.Equal(
            rewardLedgerCountBeforeFinish + 5,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            assetLedgerCountBeforeFinish + 2,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));

        var replay = await PostEncryptedAsync(
            rebuiltProtocol,
            "/api0000",
            "/quest/battle_finish",
            session,
            finishRequest);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBodyJson,
            rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            rewardLedgerCountBeforeFinish + 5,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
                userId));
        Assert.Equal(
            assetLedgerCountBeforeFinish + 2,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
                userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeSurvivorMissionsSettleOnceAfterApplicationRebuild(
        string prefix)
    {
        await using var scope = await PostgresDeckEndpointScope.CreateAsync();
        SessionCredentials session;
        long userId;

        using (var factory = scope.CreateFactory(enableBattleSettlement: true))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var tutorial = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = 4000101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

            await scope.GrantUnitsAsync(userId, 801, 901);
            var save = await protocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                session.CryptoKey,
                BuildDeckSaveBody(
                    Position(1, 101),
                    Position(2, 201),
                    Position(3, 801),
                    Position(4, 901)),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, save.StatusCode);

            var start = await protocol.PostEncryptedAsync(
                $"{prefix}/quest/battle_start",
                session.CryptoKey,
                FourUnitBattleStartBody(session),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        }

        using var rebuiltFactory = scope.CreateFactory(enableBattleSettlement: true);
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var finishRequest = FourUnitBattleFinishBody(session);
        var finish = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            finishRequest,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBodyJson = rebuiltProtocol.DecryptResponseBody(
            finish,
            session.CryptoKey).ToJsonString();
        var finishBody = JsonNode.Parse(finishBodyJson)!.AsObject();
        Assert.Equal(
            new[] { "50", "50", "50" },
            finishBody["stage_mission_statuses"]!.AsArray()
                .Select(status => status!.GetValue<string>()));
        Assert.Equal(
            new[] { "10", "20", "30", "40", "50" },
            finishBody["rewards"]!.AsArray()
                .Select(reward => RequiredString(reward!.AsObject(), "reward_type")));

        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND " +
            "((source_kind = 'mission' AND source_id IN (20012, 20013)) " +
            "OR source_kind = 'mission_all');",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stage_progress " +
            "WHERE user_id = @user_id AND stage_id = 110110101 " +
            "AND clear_count = 1 AND mission_mask = 7;",
            userId));
        var rewardLedgerCount = await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId);
        var assetLedgerCount = await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId);

        var replay = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            finishRequest,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBodyJson,
            rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(rewardLedgerCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_reward_ledger WHERE user_id = @user_id;",
            userId));
        Assert.Equal(assetLedgerCount, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_tickets " +
            "WHERE user_id = @user_id AND state = 'completed';",
            userId));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-deck-endpoint-{Guid.NewGuid():N}";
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

    private static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string uuid,
        string cryptoKey)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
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

    private static Task<ProtocolHttpResponse> PostEncryptedAsync(
        ProtocolTestClient protocol,
        string prefix,
        string route,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}{route}",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static JsonObject BuildDeckSaveBody(params JsonObject[] positions) =>
        new()
        {
            ["user_decks"] = new JsonArray(Deck(1, positions))
        };

    private static JsonObject BattleStartBody(SessionCredentials session, int authId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = FirstNormalStageSettlementPolicy.StageId,
            ["deck"] = new JsonArray(
                new JsonObject
                {
                    ["pos"] = 1,
                    ["unit_id"] = 101,
                    ["equipments"] = new JsonArray(
                        new JsonObject { ["slot"] = 1, ["auth_id"] = authId },
                        new JsonObject { ["slot"] = 2, ["auth_id"] = 0 },
                        new JsonObject { ["slot"] = 3, ["auth_id"] = 0 },
                        new JsonObject { ["slot"] = 4, ["auth_id"] = 0 }),
                    ["mercenary"] = null
                }),
            ["prologue_unit_id"] = 101
        };

    private static JsonObject BattleFinishBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                new JsonObject
                {
                    ["unit_id"] = 101,
                    ["pos"] = 1,
                    ["hp"] = 1,
                    ["life"] = 0
                }),
            ["enemies"] = new JsonArray(
                new JsonObject { ["pos"] = 1, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject FourUnitBattleStartBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = FirstNormalStageSettlementPolicy.StageId,
            ["deck"] = new JsonArray(
                BattlePosition(1, 101),
                BattlePosition(2, 201),
                BattlePosition(3, 801),
                BattlePosition(4, 901)),
            ["prologue_unit_id"] = 101
        };

    private static JsonObject FourUnitBattleFinishBody(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                FinishedUnit(1, 101),
                FinishedUnit(2, 201),
                FinishedUnit(3, 801),
                FinishedUnit(4, 901)),
            ["enemies"] = new JsonArray(
                new JsonObject { ["pos"] = 1, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject BattlePosition(int pos, int unitId) =>
        new()
        {
            ["pos"] = pos,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                new JsonObject { ["slot"] = 1, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 2, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 3, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 4, ["auth_id"] = 0 }),
            ["mercenary"] = null
        };

    private static JsonObject FinishedUnit(int pos, int unitId) =>
        new()
        {
            ["unit_id"] = unitId,
            ["pos"] = pos,
            ["hp"] = 999999,
            ["life"] = 0
        };

    private static JsonObject Deck(int deckId, params JsonObject[] positions) =>
        new()
        {
            ["deck_id"] = deckId,
            ["positions"] = new JsonArray(positions),
            ["auto_settings"] = null,
            ["ruin_id"] = 0
        };

    private static JsonObject Position(
        int pos,
        int unitId,
        params (int Slot, int AuthId)[] equipments) =>
        new()
        {
            ["pos"] = pos,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                equipments.Select(
                    equipment => new JsonObject
                    {
                        ["slot"] = equipment.Slot,
                        ["auth_id"] = equipment.AuthId
                    }).ToArray())
        };

    private static void AssertPreloadOwnsStarterAndEquipment(
        JsonObject projection,
        int authId)
    {
        Assert.False(projection.ContainsKey("user_decks"));
        AssertProjectionOwnsStarterAndEquipment(projection, authId);
    }

    private static void AssertProjectionOwnsStarterAndEquipment(
        JsonObject projection,
        int authId)
    {
        Assert.Contains(
            projection["user_units"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "unit_id") == "101");
        var equipment = Assert.Single(
            projection["user_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        // Native 1 means usable; the persisted unlocked flag is separately 0.
        Assert.Equal("1", RequiredString(equipment, "status"));
    }

    private static void AssertDeckWithEquipment(JsonObject body, int authId)
    {
        var deck = Assert.Single(body["user_decks"]!.AsArray())!.AsObject();
        Assert.Equal("1", RequiredString(deck, "deck_id"));
        Assert.Null(deck["auto_settings"]);
        var position = Assert.Single(deck["positions"]!.AsArray())!.AsObject();
        Assert.Equal("1", RequiredString(position, "pos"));
        Assert.Equal("101", RequiredString(position, "unit_id"));
        Assert.Null(position["mercenary"]);
        var equipments = position["equipments"]!.AsArray();
        Assert.Equal(4, equipments.Count);
        Assert.Equal(new[] { "1", "2", "3", "4" },
            equipments.Select(node => RequiredString(node!.AsObject(), "slot")));
        var equipment = equipments[0]!.AsObject();
        Assert.Equal("1", RequiredString(equipment, "slot"));
        Assert.Equal(
            authId.ToString(CultureInfo.InvariantCulture),
            RequiredString(equipment, "auth_id"));
        Assert.All(equipments.Skip(1), node =>
            Assert.Equal("0", RequiredString(node!.AsObject(), "auth_id")));
    }

    private static void AssertEmptyDeck(JsonObject body)
    {
        var deck = Assert.Single(body["user_decks"]!.AsArray())!.AsObject();
        Assert.Equal("1", RequiredString(deck, "deck_id"));
        Assert.Null(deck["auto_settings"]);
        Assert.Empty(deck["positions"]!.AsArray());
    }

    private static void AssertFrozenBattleUnitProjection(JsonArray units)
    {
        var unit = Assert.Single(
            units,
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "unit_id") == "101")!.AsObject();
        Assert.Equal("2", RequiredString(unit, "level"));
        Assert.Equal("40", RequiredString(unit, "exp"));
        Assert.Equal("1", RequiredString(unit, "promotion_level"));
        Assert.Equal("2", RequiredString(unit, "unit_rank"));
        Assert.Equal("4", RequiredString(unit, "skill_max_step"));
        var skill = Assert.Single(
            unit["skills"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "slot") == "1")!.AsObject();
        Assert.Equal("400010101", RequiredString(skill, "skill_id"));
        Assert.Equal("2", RequiredString(skill, "skill_level"));
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresDeckEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresDeckEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresDeckEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_deck_endpoint_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();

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
                return new PostgresDeckEndpointScope(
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

        public PostgresDeckEndpointFactory CreateFactory(
            IReadOnlyList<int>? randomValues = null,
            bool enableBattleSettlement = false) =>
            new(ConnectionString, randomValues, enableBattleSettlement);

        public Task<long> CountAsync(string sql, long userId, int? authId = null) =>
            ReadScalarAsync<long>(sql, userId, authId);

        public async Task ExecuteAsync(string sql, long userId, Guid revisionId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("revision_id", revisionId);
            await command.ExecuteNonQueryAsync();
        }

        public async Task SetBattleUnitStateAsync(
            long userId,
            int unitId,
            int level,
            int exp,
            int promotionLevel,
            int unitRank,
            int skillMaxStep,
            int skillId,
            int skillLevel)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            const string unitSql =
                """
                UPDATE player_units
                SET level = @level,
                    exp = @exp,
                    promotion_level = @promotion_level,
                    unit_rank = @unit_rank,
                    skill_max_step = @skill_max_step
                WHERE user_id = @user_id AND unit_id = @unit_id;
                """;
            await using (var unit = new NpgsqlCommand(unitSql, connection, transaction))
            {
                unit.Parameters.AddWithValue("user_id", userId);
                unit.Parameters.AddWithValue("unit_id", unitId);
                unit.Parameters.AddWithValue("level", level);
                unit.Parameters.AddWithValue("exp", exp);
                unit.Parameters.AddWithValue("promotion_level", promotionLevel);
                unit.Parameters.AddWithValue("unit_rank", unitRank);
                unit.Parameters.AddWithValue("skill_max_step", skillMaxStep);
                Assert.Equal(1, await unit.ExecuteNonQueryAsync());
            }

            const string skillSql =
                """
                INSERT INTO player_unit_skills
                    (user_id, unit_id, learning_type, skill_slot,
                     skill_id, skill_level, updated_at)
                VALUES
                    (@user_id, @unit_id, 0, 1, @skill_id, @skill_level, NOW())
                ON CONFLICT (user_id, unit_id, learning_type, skill_slot)
                DO UPDATE SET skill_id = EXCLUDED.skill_id,
                              skill_level = EXCLUDED.skill_level,
                              updated_at = EXCLUDED.updated_at;
                """;
            await using (var skill = new NpgsqlCommand(skillSql, connection, transaction))
            {
                skill.Parameters.AddWithValue("user_id", userId);
                skill.Parameters.AddWithValue("unit_id", unitId);
                skill.Parameters.AddWithValue("skill_id", skillId);
                skill.Parameters.AddWithValue("skill_level", skillLevel);
                Assert.Equal(1, await skill.ExecuteNonQueryAsync());
            }

            await transaction.CommitAsync();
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

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
        }

        private async Task<T> ReadScalarAsync<T>(string sql, long userId, int? authId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            if (authId is not null)
            {
                command.Parameters.AddWithValue("auth_id", authId.Value);
            }

            return (T)(await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("Expected PostgreSQL scalar result."));
        }

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresDeckEndpointFactory(
        string connectionString,
        IReadOnlyList<int>? randomValues = null,
        bool enableBattleSettlement = false) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "true");
            builder.UseSetting(
                "Gacha:PublishedAlphaRevision",
                NormalGachaAlphaPolicy.PoolRevision);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            if (enableBattleSettlement)
            {
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting(
                    "Quest:PublishedStageIds:0",
                    FirstNormalStageSettlementPolicy.StageId.ToString(
                        CultureInfo.InvariantCulture));
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
            }

            if (randomValues is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<INormalGachaRandomSource>();
                        services.AddSingleton<INormalGachaRandomSource>(
                            new SequenceRandomSource(randomValues));
                    });
            }
        }
    }

    private sealed class SequenceRandomSource(IReadOnlyList<int> values) :
        INormalGachaRandomSource
    {
        private int index;

        public int GetInt32(int exclusiveUpperBound)
        {
            if (index >= values.Count)
            {
                throw new InvalidOperationException(
                    "The deterministic normal-gacha test sequence was exhausted.");
            }

            var value = values[index++];
            if (value < 0 || value >= exclusiveUpperBound)
            {
                throw new InvalidOperationException(
                    $"The deterministic normal-gacha test value {value} is outside 0..{exclusiveUpperBound - 1}.");
            }

            return value;
        }
    }
}
