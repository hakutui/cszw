using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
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

public sealed class PostgresEquipmentEnhancementEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MirrorTraitsAndProgressionSurviveEnhancementBreakthroughWarehouseAndRelogin(string prefix)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var ids = await scope.InsertEquipmentSetAsync(userId, 31013, 31013, 31013, 31013);
        var target = ids[0];
        var preload = await PostPreloadAsync(protocol, prefix, session);
        var initialLevel = AssertMirrorTraitSkills(protocol.DecryptResponseBody(preload, session.CryptoKey), "user_equipments", target, 0);
        Assert.Equal(1, initialLevel);

        var enhanced = await protocol.PostEncryptedAsync($"{prefix}/equipment/enhance", session.CryptoKey,
            BuildEnhancementBody(session, target, ids[1]), session.UserId, session.AccessToken,
            session.SessionId, operationId: "status-traits-enhance");
        Assert.Equal(HttpStatusCode.OK, enhanced.StatusCode);
        var enhancedLevel = AssertMirrorTraitSkills(protocol.DecryptResponseBody(enhanced, session.CryptoKey), "user_equipments", target, 0);
        Assert.True(enhancedLevel > initialLevel);

        var extensionRequest = BuildEnhancementBody(session, target, ids[2], ids[3]);
        extensionRequest["extended_count"] = 2;
        var extended = await protocol.PostEncryptedAsync($"{prefix}/equipment/extend", session.CryptoKey,
            extensionRequest, session.UserId, session.AccessToken, session.SessionId,
            operationId: "status-traits-extend");
        Assert.Equal(HttpStatusCode.OK, extended.StatusCode);
        var extendedLevel = AssertMirrorTraitSkills(protocol.DecryptResponseBody(extended, session.CryptoKey), "user_equipments", target, 2);
        Assert.True(extendedLevel >= enhancedLevel);

        foreach (var route in new[] { "warehouse/stock", "warehouse/take_out" })
        {
            var moved = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.CryptoKey,
                BuildWarehouseBody(target), session.UserId, session.AccessToken, session.SessionId,
                operationId: "status-traits-" + route.Replace('/', '-'));
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
            Assert.Equal(extendedLevel, AssertMirrorTraitSkills(protocol.DecryptResponseBody(moved, session.CryptoKey),
                route == "warehouse/stock" ? "user_equipment_warehouses" : "user_equipments", target, 2));
        }
        var relogin = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid, session.CryptoKey);
        var home = await protocol.PostEncryptedAsync($"{prefix}/user/home", relogin.CryptoKey,
            new JsonObject(), relogin.UserId, relogin.AccessToken, relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal(extendedLevel, AssertMirrorTraitSkills(protocol.DecryptResponseBody(home, relogin.CryptoKey), "user_equipments", target, 2));
        var replay = await protocol.PostEncryptedAsync($"{prefix}/equipment/extend", relogin.CryptoKey,
            extensionRequest, relogin.UserId, relogin.AccessToken, relogin.SessionId,
            operationId: "status-traits-extend");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(protocol.DecryptResponseBody(extended, session.CryptoKey),
            protocol.DecryptResponseBody(replay, relogin.CryptoKey)));
    }

    private static int AssertMirrorTraitSkills(JsonObject response, string key, int authId, int extendedCount)
    {
        var row = Assert.Single(response[key]!.AsArray(), item =>
            item!["auth_id"]!.GetValue<string>() == authId.ToString(CultureInfo.InvariantCulture));
        var skills = row!["skills"]!.AsArray();
        Assert.Equal(2, skills.Count);
        Assert.Contains(extendedCount, new[] { 0, 2 });
        for (var index = 0; index < 2; index++)
        {
            Assert.Equal((index + 1).ToString(CultureInfo.InvariantCulture), skills[index]!["slot"]!.GetValue<string>());
            Assert.Equal((303101301 + index).ToString(CultureInfo.InvariantCulture), skills[index]!["skill_id"]!.GetValue<string>());
            Assert.Equal(index == 0 && extendedCount == 2 ? "2" : "1",
                skills[index]!["skill_level"]!.GetValue<string>());
        }
        Assert.Equal(extendedCount.ToString(CultureInfo.InvariantCulture), row["extended_count"]!.GetValue<string>());
        var level = int.Parse(row["level"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Assert.InRange(level, 1, 250);
        return level;
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedEnhancementConsumesMaterialAndReplaysAcrossApplicationRebuild(
        string prefix)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject completedBody;
        int targetAuthId;
        int materialAuthId;
        long userId;
        const string operationId = "postgres-equipment-enhance-endpoint-001";

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            (targetAuthId, materialAuthId) =
                await scope.InsertEquipmentPairAsync(userId);
            await scope.UpdateEquipmentGrowthStateAsync(
                userId, materialAuthId, level: 10, exp: 888, extendedCount: 1);

            var before = await PostPreloadAsync(protocol, prefix, session);
            Assert.Equal(HttpStatusCode.OK, before.StatusCode);
            var beforeBody = protocol.DecryptResponseBody(before, session.CryptoKey);
            AssertEquipment(beforeBody, targetAuthId, level: 1, exp: 0);
            AssertEquipment(beforeBody, materialAuthId, level: 10, exp: 888);
            await scope.InsertUnrelatedEquipmentsAsync(userId, count: 1_200);

            var request = BuildEnhancementBody(session, targetAuthId, materialAuthId);
            var completed = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            var conflict = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildEnhancementBody(session, materialAuthId, targetAuthId),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);

            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
            Assert.True(JsonNode.DeepEquals(
                completedBody,
                protocol.DecryptResponseBody(replay, session.CryptoKey)));
            AssertActiveEnhancementProjection(
                completedBody,
                targetAuthId,
                materialAuthId,
                isDelta: true);
            MirrorErrorAssertions.Rejected(conflict);
            Assert.Equal(
                "equipment_enhance_request_conflict",
                ErrorCode(conflict));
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

            var replayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                reauthenticated.CryptoKey,
                BuildEnhancementBody(
                    reauthenticated,
                    targetAuthId,
                    materialAuthId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, replayAfterRebuild.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                completedBody,
                rebuiltProtocol.DecryptResponseBody(
                    replayAfterRebuild,
                    reauthenticated.CryptoKey)));

            var preload = await PostPreloadAsync(
                rebuiltProtocol,
                prefix,
                reauthenticated);
            var home = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/user/home",
                reauthenticated.CryptoKey,
                new JsonObject(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            AssertActiveEnhancementProjection(
                rebuiltProtocol.DecryptResponseBody(
                    preload,
                    reauthenticated.CryptoKey),
                targetAuthId,
                materialAuthId);
            AssertActiveEnhancementProjection(
                rebuiltProtocol.DecryptResponseBody(
                    home,
                    reauthenticated.CryptoKey),
                targetAuthId,
                materialAuthId);

            var sale = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/sale",
                reauthenticated.CryptoKey,
                BuildSaleBody(reauthenticated, materialAuthId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: "consumed-material-sale-check");
            var stock = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/warehouse/stock",
                reauthenticated.CryptoKey,
                BuildWarehouseBody(materialAuthId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: "consumed-material-stock-check");
            var saveDeck = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                reauthenticated.CryptoKey,
                BuildDeckSaveBody(materialAuthId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);

            MirrorErrorAssertions.Rejected(sale);
            Assert.Equal("equipment_sale_not_owned", ErrorCode(sale));
            MirrorErrorAssertions.Rejected(stock);
            Assert.Equal("warehouse_retired", ErrorCode(stock));
            MirrorErrorAssertions.Rejected(saveDeck);
            Assert.Equal("deck_equipment_not_owned", ErrorCode(saveDeck));
        }

        var state = await scope.ReadStateAsync(
            userId,
            targetAuthId,
            materialAuthId);
        Assert.Equal(2, state.TargetLevel);
        Assert.Equal(24, state.TargetExp);
        Assert.Null(state.TargetConsumedAtUtc);
        Assert.Equal(10, state.MaterialLevel);
        Assert.Equal(888, state.MaterialExp);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_order_materials WHERE user_id = @user_id AND material_exp = 24 AND before_level = 10 AND before_exp = 888 AND before_extended_count = 1;",
            userId));
        Assert.NotNull(state.MaterialConsumedAtUtc);
        Assert.NotNull(state.MaterialEnhancementId);
        Assert.Equal(state.MaterialEnhancementId, state.OrderId);
        Assert.Equal(
            PlayerEquipmentEnhancementPolicy.LocalRuleRevision,
            state.RuleRevision);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'completed';",
            userId));

        await scope.DeletePlayerAsync(userId);
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id;",
            userId));
    }

    [Fact]
    public async Task MultiMaterialEnhancementUsesOfficialCurveAndCanonicalReplay()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId,
            31_001,
            11_002,
            21_001,
            31_002);
        var targetAuthId = authIds[0];
        var materialAuthIds = authIds.Skip(1).ToArray();
        const string operationId = "equipment-enhance-multi-material-001";

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildEnhancementBody(
                session,
                targetAuthId,
                materialAuthIds.Reverse().ToArray()),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildEnhancementBody(session, targetAuthId, materialAuthIds),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
        Assert.True(JsonNode.DeepEquals(
            completedBody,
            protocol.DecryptResponseBody(replay, session.CryptoKey)));
        AssertEquipment(completedBody, targetAuthId, level: 7, exp: 414);
        EquipmentProtocolAssertions.AssertDeleted(completedBody, materialAuthIds);

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_order_materials WHERE user_id = @user_id;",
            userId));
        Assert.Equal(414, await scope.CountAsync(
            "SELECT offered_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(414, await scope.CountAsync(
            "SELECT applied_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT overflow_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
    }

    [Theory]
    [InlineData("/api", 101)]
    [InlineData("/api0000", 500)]
    public async Task EnhancementAcceptsLargeInstanceBatchesAndStoresAtomicDelta(
        string prefix, int count)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId,
            new[] { 31_001 }.Concat(Enumerable.Repeat(11_001, count)).ToArray());
        var targetAuthId = authIds[0];
        var materialAuthIds = authIds.Skip(1).ToArray();

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildEnhancementBody(session, targetAuthId, materialAuthIds),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "equipment-enhance-large-batch");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertEquipmentExp(body, targetAuthId, Math.Min(4128, count * 24));
        EquipmentProtocolAssertions.AssertDeleted(body, materialAuthIds);
        Assert.Equal(count + 1, body["user_equipments"]!.AsArray().Count);
        Assert.Equal(count, await scope.CountAsync(
            "SELECT material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(count, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_order_materials WHERE user_id = @user_id;",
            userId));
    }

    [Fact]
    public async Task InstanceBatchBeyondResponseBoundRejectsWithoutConsumingEquipment()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId, new[] { 31_001 }.Concat(Enumerable.Repeat(11_001, 501)).ToArray());
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance", session.CryptoKey,
            BuildEnhancementBody(session, authIds[0], authIds.Skip(1).ToArray()),
            session.UserId, session.AccessToken, session.SessionId,
            operationId: "equipment-enhance-over-bound");
        MirrorErrorAssertions.Rejected(response);
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND consumed_at IS NOT NULL;", userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaleAndWarehouseHandleMaximumBatchesWithLargeInventories(string prefix)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(userId, Enumerable.Repeat(11_001, 501).ToArray());
        await scope.InsertUnrelatedEquipmentsAsync(userId, 1200);

        foreach (var route in new[] { "warehouse/stock", "equipment/sale" })
        {
            var oversized = route == "equipment/sale"
                ? BuildSaleBody(session, authIds.ToArray())
                : BuildWarehouseBody(authIds.ToArray());
            var rejected = await protocol.PostEncryptedAsync(
                $"{prefix}/{route}", session.CryptoKey, oversized,
                session.UserId, session.AccessToken, session.SessionId,
                operationId: "equipment-over-bound-" + route.Replace('/', '-'));
            MirrorErrorAssertions.Rejected(rejected);
        }

        var selected = authIds.Take(500).ToArray();
        // Native warehouse responses replace complete lists, including no-ID replays.
        foreach (var route in new[] { "warehouse/stock", "warehouse/take_out" })
        {
            var request = BuildWarehouseBody(selected);
            var moved = await protocol.PostEncryptedAsync(
                $"{prefix}/{route}", session.CryptoKey, request,
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, moved.StatusCode);
            var body = protocol.DecryptResponseBody(moved, session.CryptoKey);
            Assert.True(body.ToJsonString().Length > 262144);
            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/{route}", session.CryptoKey, request,
                session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        }

        var saleRequest = BuildSaleBody(session, selected);
        var sold = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/sale", session.CryptoKey, saleRequest,
            session.UserId, session.AccessToken, session.SessionId,
            operationId: "equipment-sale-500");
        Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
        var soldBody = protocol.DecryptResponseBody(sold, session.CryptoKey);
        Assert.Equal(500, soldBody["user_equipments"]!.AsArray().Count);
        EquipmentProtocolAssertions.AssertDeleted(soldBody, selected);
        var saleReplay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/sale", session.CryptoKey, saleRequest,
            session.UserId, session.AccessToken, session.SessionId,
            operationId: "equipment-sale-500");
        Assert.Equal(HttpStatusCode.OK, saleReplay.StatusCode);
        Assert.True(JsonNode.DeepEquals(soldBody, protocol.DecryptResponseBody(saleReplay, session.CryptoKey)));
        Assert.Equal(500, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND sold_at IS NOT NULL;", userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_sale_orders WHERE user_id = @user_id;", userId));
    }

    [Fact]
    public async Task EnhancementTruncatesOverflowAtTheCurrentBreakthroughLevelCap()
    {
        const string prefix = "/api0000";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId,
            31_001,
            31_002,
            31_003,
            31_004,
            31_005,
            31_006);
        var targetAuthId = authIds[0];
        var materialAuthIds = authIds.Skip(1).ToArray();
        await scope.UpdateEquipmentGrowthStateAsync(
            userId,
            targetAuthId,
            level: 49,
            exp: 30_996,
            extendedCount: 4);

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildEnhancementBody(session, targetAuthId, materialAuthIds),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "equipment-enhance-cap-truncation-001");

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var body = protocol.DecryptResponseBody(completed, session.CryptoKey);
        AssertEquipment(body, targetAuthId, level: 50, exp: 32_460);
        Assert.Equal(1_500, await scope.CountAsync(
            "SELECT offered_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1_464, await scope.CountAsync(
            "SELECT applied_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(36, await scope.CountAsync(
            "SELECT overflow_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(5, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id " +
            "AND consumed_by_enhancement_v2_id IS NOT NULL;",
            userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EquippedMaterialFailureRemainsTerminalAfterDeckIsCleared(
        string prefix)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        SessionCredentials session;
        int targetAuthId;
        int materialAuthId;
        long userId;
        const string failedOperationId = "postgres-equipment-enhance-equipped-001";

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            (targetAuthId, materialAuthId) =
                await scope.InsertEquipmentPairAsync(userId);

            var saveDeck = await protocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                session.CryptoKey,
                BuildDeckSaveBody(materialAuthId),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, saveDeck.StatusCode);

            var rejected = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildEnhancementBody(session, targetAuthId, materialAuthId),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: failedOperationId);
            MirrorErrorAssertions.Rejected(rejected);
            Assert.Equal("equipment_enhance_material_equipped", ErrorCode(rejected));
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var protocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                protocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);

            var clearDeck = await protocol.PostEncryptedAsync(
                $"{prefix}/deck/save_decks",
                reauthenticated.CryptoKey,
                BuildDeckSaveBody(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            Assert.Equal(HttpStatusCode.OK, clearDeck.StatusCode);
            var clearedDeck = Assert.Single(
                protocol.DecryptResponseBody(clearDeck, reauthenticated.CryptoKey)["user_decks"]!
                    .AsArray(),
                deck => RequiredString(deck!.AsObject(), "deck_id") == "1")!.AsObject();
            Assert.Empty(clearedDeck["positions"]!.AsArray());

            var replayedFailure = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                reauthenticated.CryptoKey,
                BuildEnhancementBody(
                    reauthenticated,
                    targetAuthId,
                    materialAuthId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: failedOperationId);
            MirrorErrorAssertions.Rejected(replayedFailure);
            Assert.Equal(
                "equipment_enhance_material_equipped",
                ErrorCode(replayedFailure));

            var completed = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                reauthenticated.CryptoKey,
                BuildEnhancementBody(
                    reauthenticated,
                    targetAuthId,
                    materialAuthId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: "postgres-equipment-enhance-after-clear-001");
            Assert.True(
                completed.StatusCode == HttpStatusCode.OK,
                completed.Envelope.ToJsonString());
        }

        var state = await scope.ReadStateAsync(
            userId,
            targetAuthId,
            materialAuthId);
        Assert.Equal(2, state.TargetLevel);
        Assert.Equal(24, state.TargetExp);
        Assert.NotNull(state.MaterialConsumedAtUtc);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'failed';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'completed';",
            userId));
    }

    [Fact]
    public async Task LockedAndEquippedTargetCanStillBeEnhanced()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var (targetAuthId, materialAuthId) =
            await scope.InsertEquipmentPairAsync(userId);
        await scope.SetEquipmentStatusAsync(userId, targetAuthId, status: 1);

        var saveDeck = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            BuildDeckSaveBody(targetAuthId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, saveDeck.StatusCode);

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildEnhancementBody(session, targetAuthId, materialAuthId),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "equipment-enhance-locked-equipped-target");

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        AssertEquipment(
            protocol.DecryptResponseBody(completed, session.CryptoKey),
            targetAuthId,
            level: 2,
            exp: 24);
    }

    [Fact]
    public async Task RequestWithoutOperationIdUsesOneTransportReplaySnapshot()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 8, 31, 0, 0, 0, TimeSpan.Zero));
        using var factory = scope.CreateFactory(clock);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var (targetAuthId, materialAuthId) =
            await scope.InsertEquipmentPairAsync(userId);
        var request = BuildEnhancementBody(session, targetAuthId, materialAuthId);

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(completed, session.CryptoKey),
            protocol.DecryptResponseBody(replay, session.CryptoKey)));

        clock.Advance(TimeSpan.FromSeconds(16));
        var outsideReplayWindow = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        MirrorErrorAssertions.Rejected(outsideReplayWindow);
        Assert.Equal("equipment_enhance_not_owned", ErrorCode(outsideReplayWindow));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id AND operation_id IS NULL;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance';",
            userId));
    }

    [Theory]
    [InlineData("locked", "equipment_enhance_material_locked")]
    [InlineData("warehouse", "equipment_enhance_in_warehouse")]
    [InlineData("target-level", "equipment_enhance_target_state_unsupported")]
    [InlineData("target-cap", "equipment_enhance_target_at_cap")]
    [InlineData("unsupported-master", "equipment_enhance_master_unsupported")]
    [InlineData("not-owned", "equipment_enhance_not_owned")]
    public async Task RejectedEnhancementLeavesEquipmentAndEconomicStateUnchanged(
        string scenario,
        string expectedCode)
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var (targetAuthId, materialAuthId) =
            await scope.InsertEquipmentPairAsync(userId);
        await scope.PrepareFailureScenarioAsync(
            userId,
            targetAuthId,
            materialAuthId,
            scenario);
        var requestedMaterialAuthId = scenario == "not-owned"
            ? materialAuthId + 100_000
            : materialAuthId;
        var before = await scope.ReadPairSnapshotAsync(
            userId,
            targetAuthId,
            materialAuthId);
        var assetLedgerBefore = await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId);

        var rejected = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildEnhancementBody(
                session,
                targetAuthId,
                requestedMaterialAuthId),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"equipment-enhance-rejected-{scenario}");

        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(expectedCode, ErrorCode(rejected));
        Assert.Equal(
            before,
            await scope.ReadPairSnapshotAsync(
                userId,
                targetAuthId,
                materialAuthId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'failed';",
            userId));
        Assert.Equal(assetLedgerBefore, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM battle_tickets WHERE user_id = @user_id;",
            userId));
    }

    [Fact]
    public async Task ConcurrentRequestsForSameMaterialSettleExactlyOnce()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var (targetAuthId, materialAuthId) =
            await scope.InsertEquipmentPairAsync(userId);
        var responses = await Task.WhenAll(
            protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildEnhancementBody(session, targetAuthId, materialAuthId),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "equipment-enhance-concurrent-a"),
            protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildEnhancementBody(session, targetAuthId, materialAuthId),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "equipment-enhance-concurrent-b"));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null);
        var rejected = Assert.Single(
            responses,
            response => response.Envelope["error"] is not null);
        Assert.Equal("equipment_enhance_not_owned", ErrorCode(rejected));
        MirrorErrorAssertions.Rejected(rejected);

        var state = await scope.ReadStateAsync(
            userId,
            targetAuthId,
            materialAuthId);
        Assert.Equal(2, state.TargetLevel);
        Assert.Equal(24, state.TargetExp);
        Assert.NotNull(state.MaterialConsumedAtUtc);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'completed';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'failed';",
            userId));
    }

    [Fact]
    public async Task ConcurrentOverlappingMaterialSetsConsumeOnlyTheWinningSet()
    {
        const string prefix = "/api0000";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId,
            31_001,
            11_002,
            21_001,
            31_002);
        var targetAuthId = authIds[0];
        var materialAuthIds = authIds.Skip(1).ToArray();

        var responses = await Task.WhenAll(
            protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildEnhancementBody(
                    session,
                    targetAuthId,
                    materialAuthIds[0],
                    materialAuthIds[1]),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "equipment-enhance-overlap-a"),
            protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildEnhancementBody(
                    session,
                    targetAuthId,
                    materialAuthIds[1],
                    materialAuthIds[2]),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "equipment-enhance-overlap-b"));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null);
        var rejected = Assert.Single(
            responses,
            response => response.Envelope["error"] is not null);
        Assert.Equal("equipment_enhance_not_owned", ErrorCode(rejected));
        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders " +
            "WHERE user_id = @user_id AND material_count = 2;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_order_materials " +
            "WHERE user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id " +
            "AND consumed_by_enhancement_v2_id IS NOT NULL;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/enhance' AND state = 'completed';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/enhance' AND state = 'failed';",
            userId));
        Assert.Contains(
            await scope.CountAsync(
                $"SELECT exp FROM player_equipments WHERE user_id = @user_id " +
                $"AND auth_id = {targetAuthId};",
                userId),
            new long[] { 114, 390 });
    }

    [Fact]
    public async Task MalformedGrowthAndDuplicateMaterialsAreRejectedBeforeOperationClaim()
    {
        const string prefix = "/api0000";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var (targetAuthId, materialAuthId) =
            await scope.InsertEquipmentPairAsync(userId);
        var before = await scope.ReadPairSnapshotAsync(
            userId,
            targetAuthId,
            materialAuthId);

        var growthBody = BuildEnhancementBody(
            session,
            targetAuthId,
            materialAuthId);
        growthBody["growth_equipment_info"] = new JsonArray(
            new JsonObject { ["auth_id"] = 1 });
        var growth = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            growthBody,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "equipment-enhance-growth-rejected");

        var multipleBody = BuildEnhancementBody(
            session,
            targetAuthId,
            materialAuthId);
        multipleBody["material_auth_ids"] = new JsonArray(
            materialAuthId,
            materialAuthId);
        var multiple = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            multipleBody,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "equipment-enhance-multiple-rejected");

        MirrorErrorAssertions.Rejected(growth);
        Assert.Equal("invalid_equipment_enhance", ErrorCode(growth));
        MirrorErrorAssertions.Rejected(multiple);
        Assert.Equal("invalid_equipment_enhance", ErrorCode(multiple));
        Assert.Equal(
            before,
            await scope.ReadPairSnapshotAsync(
                userId,
                targetAuthId,
                materialAuthId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance';",
            userId));
    }

    [Theory]
    [InlineData("/api", 12_001, 40)]
    [InlineData("/api", 22_001, 150)]
    [InlineData("/api", 32_001, 500)]
    [InlineData("/api0000", 12_001, 40)]
    [InlineData("/api0000", 22_001, 150)]
    [InlineData("/api0000", 32_001, 500)]
    public async Task PureGrowthEnhancementUsesCatalogExperienceAndReturnsUpdatedBalance(
        string prefix,
        int growthEquipmentId,
        int expectedExp)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var targetAuthId = Assert.Single(
            await scope.InsertEquipmentSetAsync(userId, 31_001));
        await scope.SetGrowthEquipmentBalanceAsync(userId, growthEquipmentId, 2);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildGrowthEnhancementBody(
                session,
                targetAuthId,
                [],
                (growthEquipmentId, 1)),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"equipment-enhance-growth-{growthEquipmentId}-{prefix.Length}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertEquipmentExp(body, targetAuthId, expectedExp);
        AssertGrowthEquipment(body, growthEquipmentId, 1);
        Assert.Equal(expectedExp, await scope.CountAsync(
            "SELECT offered_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT growth_material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_order_growth_materials WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';",
            userId));
    }

    [Theory]
    [InlineData("/api", 99)]
    [InlineData("/api", 100)]
    [InlineData("/api", 101)]
    [InlineData("/api0000", 99)]
    [InlineData("/api0000", 100)]
    [InlineData("/api0000", 101)]
    [InlineData("/api0000", 10000)]
    [InlineData("/api0000", int.MaxValue)]
    public async Task GrowthStackQuantityIsIndependentOfInstanceCountAndReplaysExactly(
        string prefix, int count)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var targetAuthId = Assert.Single(await scope.InsertEquipmentSetAsync(userId, 31_001));
        await scope.SetGrowthEquipmentBalanceAsync(userId, 12_001, count);
        var request = BuildGrowthEnhancementBody(session, targetAuthId, [], (12_001, count));
        // Both native string quantities and integer quantities are supported.
        request["growth_equipment_info"]![0]!["num"] = count.ToString(CultureInfo.InvariantCulture);
        var operationId = $"equipment-enhance-stack-{count}";
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance", session.CryptoKey, request,
            session.UserId, session.AccessToken, session.SessionId, operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        AssertEquipmentExp(body, targetAuthId, (int)Math.Min(4128L, (long)count * 40));
        AssertGrowthEquipment(body, 12_001, 0);
        Assert.Single(body["user_equipments"]!.AsArray());

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance", session.CryptoKey, request,
            session.UserId, session.AccessToken, session.SessionId, operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(body, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(0, await scope.ReadGrowthEquipmentBalanceAsync(userId, 12_001));
        Assert.Equal((long)count * 40, await scope.CountAsync(
            "SELECT offered_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
        Assert.Equal(count, await scope.CountAsync(
            "SELECT growth_material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';", userId));
    }

    [Fact]
    public async Task ThreeMaximumGrowthStacksKeepInt64AuditTotalsAndRollbackOnCommitFailure()
    {
        const string prefix = "/api0000";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var targetAuthId = Assert.Single(await scope.InsertEquipmentSetAsync(userId, 31_001));
        foreach (var id in new[] { 12_001, 22_001, 32_001 })
        {
            await scope.SetGrowthEquipmentBalanceAsync(userId, id, int.MaxValue);
        }
        var request = BuildGrowthEnhancementBody(session, targetAuthId, [],
            (12_001, int.MaxValue), (22_001, int.MaxValue), (32_001, int.MaxValue));
        const string operationId = "equipment-enhance-three-stacks";
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var injectFailure = new NpgsqlCommand(
                """
                CREATE FUNCTION fail_equipment_batch_commit() RETURNS TRIGGER LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'injected equipment commit failure' USING ERRCODE = '23514'; END; $$;
                CREATE CONSTRAINT TRIGGER fail_equipment_batch_commit
                AFTER INSERT ON equipment_enhancement_v2_orders DEFERRABLE INITIALLY DEFERRED
                FOR EACH ROW EXECUTE FUNCTION fail_equipment_batch_commit();
                """, connection);
            await injectFailure.ExecuteNonQueryAsync();
        }
        using var failureRequest = new HttpRequestMessage(HttpMethod.Post, $"{prefix}/equipment/enhance")
        {
            Content = System.Net.Http.Json.JsonContent.Create(protocol.BuildEncryptedEnvelope(
                session.CryptoKey, request, session.UserId, session.AccessToken, session.SessionId))
        };
        failureRequest.Headers.Add("X-LF-Operation-Id", operationId);
        using var failed = await client.SendAsync(failureRequest);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Contains("injected equipment commit failure", await failed.Content.ReadAsStringAsync());
        foreach (var id in new[] { 12_001, 22_001, 32_001 })
        {
            Assert.Equal(int.MaxValue, await scope.ReadGrowthEquipmentBalanceAsync(userId, id));
        }
        Assert.Equal(0, await scope.CountAsync(
            "SELECT exp FROM player_equipments WHERE user_id = @user_id AND equipment_id = 31001;", userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';", userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';", userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance';", userId));
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var removeFailure = new NpgsqlCommand(
                "DROP TRIGGER fail_equipment_batch_commit ON equipment_enhancement_v2_orders; DROP FUNCTION fail_equipment_batch_commit();",
                connection);
            await removeFailure.ExecuteNonQueryAsync();
        }
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance", session.CryptoKey, request,
            session.UserId, session.AccessToken, session.SessionId, operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3L * int.MaxValue, await scope.CountAsync(
            "SELECT growth_material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
        Assert.Equal(690L * int.MaxValue, await scope.CountAsync(
            "SELECT offered_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
        Assert.Equal(690L * int.MaxValue - 4128, await scope.CountAsync(
            "SELECT overflow_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;", userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MixedEnhancementExplicitReplaySurvivesApplicationRebuild(string prefix)
    {
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject completedBody;
        long userId;
        int targetAuthId;
        int materialAuthId;
        const string operationId = "equipment-enhance-mixed-growth-rebuild";

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            (targetAuthId, materialAuthId) = await scope.InsertEquipmentPairAsync(userId);
            await scope.SetGrowthEquipmentBalanceAsync(userId, 12_001, 3);

            var completed = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildGrowthEnhancementBody(
                    session,
                    targetAuthId,
                    [materialAuthId],
                    (12_001, 2)),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildGrowthEnhancementBody(
                    session,
                    targetAuthId,
                    [materialAuthId],
                    (12_001, 2)),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);

            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
            Assert.True(JsonNode.DeepEquals(
                completedBody,
                protocol.DecryptResponseBody(replay, session.CryptoKey)));
            AssertEquipmentExp(completedBody, targetAuthId, 104);
            EquipmentProtocolAssertions.AssertDeleted(completedBody, [materialAuthId]);
            AssertGrowthEquipment(completedBody, 12_001, 1);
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
            var replayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                reauthenticated.CryptoKey,
                BuildGrowthEnhancementBody(
                    reauthenticated,
                    targetAuthId,
                    [materialAuthId],
                    (12_001, 2)),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: operationId);

            Assert.Equal(HttpStatusCode.OK, replayAfterRebuild.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                completedBody,
                rebuiltProtocol.DecryptResponseBody(
                    replayAfterRebuild,
                    reauthenticated.CryptoKey)));
        }

        Assert.Equal(104, await scope.CountAsync(
            "SELECT offered_exp FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT growth_material_count FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
    }

    [Fact]
    public async Task GrowthEnhancementWithoutOperationIdUsesFifteenSecondReplaySnapshot()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 9, 30, 0, 0, 0, TimeSpan.Zero));
        using var factory = scope.CreateFactory(clock);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var targetAuthId = Assert.Single(
            await scope.InsertEquipmentSetAsync(userId, 11_001));
        await scope.SetGrowthEquipmentBalanceAsync(userId, 12_001, 1);
        var request = BuildGrowthEnhancementBody(
            session,
            targetAuthId,
            [],
            (12_001, 1));

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            protocol.DecryptResponseBody(completed, session.CryptoKey),
            protocol.DecryptResponseBody(replay, session.CryptoKey)));

        clock.Advance(TimeSpan.FromSeconds(16));
        var outsideWindow = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        MirrorErrorAssertions.Rejected(outsideWindow);
        Assert.Equal("equipment_enhance_growth_insufficient", ErrorCode(outsideWindow));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id AND operation_id IS NULL;",
            userId));
    }

    [Theory]
    [InlineData("write-mirror", 13_001, 2, 1, "equipment_enhance_growth_unsupported")]
    [InlineData("insufficient", 12_001, 1, 2, "equipment_enhance_growth_insufficient")]
    [InlineData("insufficient-large", 12_001, 100, 101, "equipment_enhance_growth_insufficient")]
    [InlineData("target-cap", 12_001, 2, 1, "equipment_enhance_target_at_cap")]
    public async Task RejectedGrowthEnhancementDoesNotDebitAssets(
        string scenario,
        int growthEquipmentId,
        int balance,
        int requested,
        string expectedCode)
    {
        const string prefix = "/api0000";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var targetAuthId = Assert.Single(
            await scope.InsertEquipmentSetAsync(userId, 11_001));
        await scope.SetGrowthEquipmentBalanceAsync(userId, growthEquipmentId, balance);
        if (scenario == "target-cap")
        {
            await scope.UpdateEquipmentGrowthStateAsync(
                userId,
                targetAuthId,
                level: 10,
                exp: 888,
                extendedCount: 0);
        }

        var rejected = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/enhance",
            session.CryptoKey,
            BuildGrowthEnhancementBody(
                session,
                targetAuthId,
                [],
                (growthEquipmentId, requested)),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"equipment-enhance-growth-rejected-{scenario}");

        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(expectedCode, ErrorCode(rejected));
        Assert.Equal(balance, await scope.ReadGrowthEquipmentBalanceAsync(
            userId,
            growthEquipmentId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/enhance' AND state = 'failed';",
            userId));
    }

    [Fact]
    public async Task ConcurrentGrowthEnhancementsDebitTheSingleAvailableMaterialOnce()
    {
        const string prefix = "/api";
        await using var scope = await EnhancementEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var targets = await scope.InsertEquipmentSetAsync(userId, 11_001, 11_002);
        await scope.SetGrowthEquipmentBalanceAsync(userId, 12_001, 1);

        var responses = await Task.WhenAll(
            targets.Select((targetAuthId, index) => protocol.PostEncryptedAsync(
                $"{prefix}/equipment/enhance",
                session.CryptoKey,
                BuildGrowthEnhancementBody(
                    session,
                    targetAuthId,
                    [],
                    (12_001, 1)),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: $"equipment-enhance-growth-concurrent-{index}")));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null);
        var rejected = Assert.Single(
            responses,
            response => response.Envelope["error"] is not null);
        Assert.Equal("equipment_enhance_growth_insufficient", ErrorCode(rejected));
        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(0, await scope.ReadGrowthEquipmentBalanceAsync(userId, 12_001));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';",
            userId));
        Assert.Equal(-1, await scope.CountAsync(
            "SELECT delta FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_enhancement';",
            userId));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-equipment-enhancement-{Guid.NewGuid():N}";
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

    private static Task<ProtocolHttpResponse> PostPreloadAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static JsonObject BuildEnhancementBody(
        SessionCredentials session,
        int targetAuthId,
        params int[] materialAuthIds) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["base_auth_id"] = targetAuthId,
            ["material_auth_ids"] = new JsonArray(
                materialAuthIds.Select(authId => JsonValue.Create(authId)).ToArray()),
            ["growth_equipment_info"] = new JsonArray()
        };

    private static JsonObject BuildGrowthEnhancementBody(
        SessionCredentials session,
        int targetAuthId,
        IReadOnlyList<int> materialAuthIds,
        params (int EquipmentId, int Num)[] growthMaterials) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["base_auth_id"] = targetAuthId,
            ["material_auth_ids"] = new JsonArray(
                materialAuthIds.Select(authId => JsonValue.Create(authId)).ToArray()),
            ["growth_equipment_info"] = new JsonArray(
                growthMaterials.Select(material => new JsonObject
                {
                    ["equipment_id"] = material.EquipmentId,
                    ["num"] = material.Num
                }).ToArray())
        };

    private static JsonObject BuildSaleBody(
        SessionCredentials session,
        params int[] authIds) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["auth_ids"] = new JsonArray(authIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()),
            ["growth_equipment_info"] = new JsonArray()
        };

    private static JsonObject BuildWarehouseBody(params int[] authIds) =>
        new()
        {
            ["warehouse_id"] = 1,
            ["equipment_auth_ids"] = new JsonArray(authIds.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())
        };

    private static JsonObject BuildDeckSaveBody(params int[] equipmentAuthIds) =>
        new()
        {
            ["user_decks"] = new JsonArray(
                    new JsonObject
                    {
                        ["deck_id"] = 1,
                        ["positions"] = equipmentAuthIds.Length == 0
                            ? new JsonArray()
                            : new JsonArray(
                            new JsonObject
                            {
                                ["pos"] = 1,
                                ["unit_id"] = 101,
                                ["equipments"] = new JsonArray(
                                    equipmentAuthIds.Select(
                                        (authId, index) => new JsonObject
                                        {
                                            ["slot"] = index + 1,
                                            ["auth_id"] = authId
                                        }).ToArray())
                            }),
                        ["auto_settings"] = null,
                        ["ruin_id"] = 0
                    })
        };

    private static void AssertActiveEnhancementProjection(
        JsonObject projection,
        int targetAuthId,
        int materialAuthId,
        bool isDelta = false)
    {
        AssertEquipment(projection, targetAuthId, level: 2, exp: 24);
        if (isDelta)
        {
            Assert.Equal(2, projection["user_equipments"]!.AsArray().Count);
            EquipmentProtocolAssertions.AssertDeleted(projection, [materialAuthId]);
            return;
        }

        Assert.DoesNotContain(
            projection["user_equipments"]!.AsArray(),
            equipment => equipment is not null &&
                RequiredString(equipment.AsObject(), "auth_id") ==
                    materialAuthId.ToString(CultureInfo.InvariantCulture));
    }

    private static void AssertEquipment(
        JsonObject projection,
        int authId,
        int level,
        int exp)
    {
        var equipment = Assert.Single(
            projection["user_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal(level.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "level"));
        Assert.Equal(exp.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "exp"));
    }

    private static void AssertEquipmentExp(
        JsonObject projection,
        int authId,
        int exp)
    {
        var equipment = Assert.Single(
            projection["user_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                    authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal(exp.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "exp"));
    }

    private static void AssertGrowthEquipment(
        JsonObject projection,
        int equipmentId,
        int num)
    {
        var equipment = Assert.Single(
            projection["user_growth_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "equipment_id") ==
                    equipmentId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal(num.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "num"));
    }

    private static string ErrorCode(ProtocolHttpResponse response) =>
        MirrorErrorAssertions.Reason(response);

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed record EnhancementDatabaseState(
        int TargetLevel,
        int TargetExp,
        DateTimeOffset? TargetConsumedAtUtc,
        int MaterialLevel,
        int MaterialExp,
        DateTimeOffset? MaterialConsumedAtUtc,
        Guid? MaterialEnhancementId,
        Guid? OrderId,
        string? RuleRevision);

    private sealed class EnhancementEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private EnhancementEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<EnhancementEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_equipment_enhancement_{Guid.NewGuid():N}";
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
                return new EnhancementEndpointScope(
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

        public EnhancementEndpointFactory CreateFactory(TimeProvider? timeProvider = null) =>
            new(ConnectionString, timeProvider);

        public async Task<(int TargetAuthId, int MaterialAuthId)> InsertEquipmentPairAsync(
            long userId)
        {
            const string sql =
                """
                WITH inserted AS (
                    INSERT INTO player_equipments
                        (user_id, equipment_id, status, level, exp,
                         extended_count, got_at, updated_at)
                    VALUES
                        (@user_id, 11001, 0, 1, 0, 0, @got_at, @got_at),
                        (@user_id, 11002, 0, 1, 0, 0, @got_at, @got_at)
                    RETURNING auth_id, equipment_id)
                SELECT auth_id, equipment_id
                FROM inserted
                ORDER BY equipment_id;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("got_at", DateTimeOffset.UtcNow);
            await using var reader = await command.ExecuteReaderAsync();
            var rows = new List<(int AuthId, int EquipmentId)>();
            while (await reader.ReadAsync())
            {
                rows.Add((reader.GetInt32(0), reader.GetInt32(1)));
            }

            Assert.Equal([11_001, 11_002], rows.Select(row => row.EquipmentId));
            return (rows[0].AuthId, rows[1].AuthId);
        }

        public async Task InsertUnrelatedEquipmentsAsync(long userId, int count)
        {
            const string sql =
                """
                INSERT INTO player_equipments
                    (user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                SELECT @user_id, 11001, 0, 1, 0, 0, @got_at, @got_at
                FROM generate_series(1, @count);
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("got_at", DateTimeOffset.UtcNow);
            command.Parameters.AddWithValue("count", count);
            Assert.Equal(count, await command.ExecuteNonQueryAsync());
        }

        public async Task<IReadOnlyList<int>> InsertEquipmentSetAsync(
            long userId,
            params int[] equipmentIds)
        {
            Assert.NotEmpty(equipmentIds);
            var authIds = new List<int>(equipmentIds.Length);
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            foreach (var equipmentId in equipmentIds)
            {
                await using var command = new NpgsqlCommand(
                    """
                    INSERT INTO player_equipments
                        (user_id, equipment_id, status, level, exp,
                         extended_count, got_at, updated_at)
                    VALUES
                        (@user_id, @equipment_id, 0, 1, 0, 0, @got_at, @got_at)
                    RETURNING auth_id;
                    """,
                    connection,
                    transaction);
                command.Parameters.AddWithValue("user_id", userId);
                command.Parameters.AddWithValue("equipment_id", equipmentId);
                command.Parameters.AddWithValue("got_at", DateTimeOffset.UtcNow);
                authIds.Add(Convert.ToInt32(await command.ExecuteScalarAsync()));
            }

            await transaction.CommitAsync();
            return authIds;
        }

        public async Task SetGrowthEquipmentBalanceAsync(
            long userId,
            int equipmentId,
            int amount)
        {
            const string sql =
                """
                INSERT INTO player_asset_balances
                    (user_id, assortment_type, asset_id, amount, updated_at)
                VALUES
                    (@user_id, @assortment_type, @equipment_id, @amount, @updated_at)
                ON CONFLICT (user_id, assortment_type, asset_id) DO UPDATE SET
                    amount = EXCLUDED.amount,
                    updated_at = EXCLUDED.updated_at;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue(
                "assortment_type",
                PlayerAssetPolicy.GrowthEquipmentAssortmentType);
            command.Parameters.AddWithValue("equipment_id", (long)equipmentId);
            command.Parameters.AddWithValue("amount", (long)amount);
            command.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<long> ReadGrowthEquipmentBalanceAsync(
            long userId,
            int equipmentId)
        {
            const string sql =
                """
                SELECT amount
                FROM player_asset_balances
                WHERE user_id = @user_id
                  AND assortment_type = @assortment_type
                  AND asset_id = @equipment_id;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue(
                "assortment_type",
                PlayerAssetPolicy.GrowthEquipmentAssortmentType);
            command.Parameters.AddWithValue("equipment_id", (long)equipmentId);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task UpdateEquipmentGrowthStateAsync(
            long userId,
            int authId,
            int level,
            int exp,
            int extendedCount)
        {
            const string sql =
                """
                UPDATE player_equipments
                SET level = @level,
                    exp = @exp,
                    extended_count = @extended_count,
                    updated_at = @updated_at
                WHERE user_id = @user_id
                  AND auth_id = @auth_id;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("level", level);
            command.Parameters.AddWithValue("exp", exp);
            command.Parameters.AddWithValue("extended_count", extendedCount);
            command.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("auth_id", authId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SetEquipmentStatusAsync(long userId, int authId, int status)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_equipments SET status = @status " +
                "WHERE user_id = @user_id AND auth_id = @auth_id;",
                connection);
            command.Parameters.AddWithValue("status", status);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("auth_id", authId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<EnhancementDatabaseState> ReadStateAsync(
            long userId,
            int targetAuthId,
            int materialAuthId)
        {
            const string sql =
                """
                SELECT target.level,
                       target.exp,
                       target.consumed_at,
                       material.level,
                       material.exp,
                       material.consumed_at,
                       material.consumed_by_enhancement_v2_id,
                       orders.enhancement_id,
                       orders.rule_revision
                FROM player_equipments AS target
                INNER JOIN player_equipments AS material
                    ON material.user_id = target.user_id
                   AND material.auth_id = @material_auth_id
                LEFT JOIN equipment_enhancement_v2_order_materials AS order_material
                    ON order_material.enhancement_id =
                        material.consumed_by_enhancement_v2_id
                   AND order_material.user_id = material.user_id
                   AND order_material.material_index =
                        material.consumed_by_enhancement_v2_material_index
                   AND order_material.material_auth_id = material.auth_id
                LEFT JOIN equipment_enhancement_v2_orders AS orders
                    ON orders.enhancement_id = order_material.enhancement_id
                   AND orders.user_id = order_material.user_id
                WHERE target.user_id = @user_id
                  AND target.auth_id = @target_auth_id;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("target_auth_id", targetAuthId);
            command.Parameters.AddWithValue("material_auth_id", materialAuthId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return new EnhancementDatabaseState(
                reader.GetInt32(0),
                reader.GetInt32(1),
                reader.IsDBNull(2) ? null : reader.GetFieldValue<DateTimeOffset>(2),
                reader.GetInt32(3),
                reader.GetInt32(4),
                reader.IsDBNull(5) ? null : reader.GetFieldValue<DateTimeOffset>(5),
                reader.IsDBNull(6) ? null : reader.GetGuid(6),
                reader.IsDBNull(7) ? null : reader.GetGuid(7),
                reader.IsDBNull(8) ? null : reader.GetString(8));
        }

        public async Task<string> ReadPairSnapshotAsync(
            long userId,
            int targetAuthId,
            int materialAuthId)
        {
            const string sql =
                """
                SELECT jsonb_agg(to_jsonb(snapshot) ORDER BY snapshot.auth_id)::text
                FROM (
                    SELECT auth_id, equipment_id, status, level, exp,
                           extended_count, warehouse_id, sold_at, sale_id,
                           sold_ordinary_coin, consumed_at,
                           consumed_by_enhancement_id, got_at, updated_at
                    FROM player_equipments
                    WHERE user_id = @user_id
                      AND auth_id = ANY(@auth_ids)
                ) AS snapshot;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue(
                "auth_ids",
                new[] { targetAuthId, materialAuthId });
            return (string)(await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException(
                    "Expected an equipment pair snapshot."));
        }

        public async Task PrepareFailureScenarioAsync(
            long userId,
            int targetAuthId,
            int materialAuthId,
            string scenario)
        {
            var sql = scenario switch
            {
                "locked" =>
                    "UPDATE player_equipments SET status = 1 WHERE user_id = @user_id AND auth_id = @material_auth_id;",
                "warehouse" =>
                    "UPDATE player_equipments SET warehouse_id = 1 WHERE user_id = @user_id AND auth_id = @material_auth_id;",
                "target-level" =>
                    "UPDATE player_equipments SET level = 2 WHERE user_id = @user_id AND auth_id = @target_auth_id;",
                "target-cap" =>
                    "UPDATE player_equipments SET level = 10, exp = 888 WHERE user_id = @user_id AND auth_id = @target_auth_id;",
                "unsupported-master" =>
                    "UPDATE player_equipments SET equipment_id = 91001 WHERE user_id = @user_id AND auth_id = @material_auth_id;",
                "not-owned" => "SELECT 1;",
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("target_auth_id", targetAuthId);
            command.Parameters.AddWithValue("material_auth_id", materialAuthId);
            await command.ExecuteNonQueryAsync();
        }

        public async Task<long> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task DeletePlayerAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "DELETE FROM players WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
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

    private sealed class EnhancementEndpointFactory(
        string connectionString,
        TimeProvider? timeProvider) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            if (timeProvider is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<TimeProvider>();
                        services.AddSingleton(timeProvider);
                    });
            }
        }
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;

        public void Advance(TimeSpan elapsed)
        {
            ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(elapsed, TimeSpan.Zero);
            utcNow += elapsed;
        }
    }
}
