using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NormalGachaAlphaFlowIntegrationTests
{
    [Theory]
    [InlineData("/api", 0, "0", "0")]
    [InlineData("/api0000", 0, "0", "0")]
    [InlineData("/api", 299, "0", "0")]
    [InlineData("/api0000", 299, "0", "0")]
    [InlineData("/api", 300, "1", "0")]
    [InlineData("/api0000", 300, "1", "0")]
    [InlineData("/api", 600, "1", "0")]
    [InlineData("/api0000", 600, "1", "0")]
    [InlineData("/api", 2999, "1", "0")]
    [InlineData("/api0000", 2999, "1", "0")]
    [InlineData("/api", 3000, "1", "1")]
    [InlineData("/api0000", 3000, "1", "1")]
    public async Task TopPublishesButtonAvailabilityAtFreeJewelThresholds(
        string prefix, int initialFreeCoin, string expectedSingle, string expectedTen)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var top = await protocol.PostEncryptedAsync(
            prefix + "/gacha/top", session.CryptoKey, new JsonObject(),
            session.UserId, session.AccessToken, session.SessionId);

        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        var body = protocol.DecryptResponseBody(top, session.CryptoKey);
        Assert.Equal(initialFreeCoin.ToString(CultureInfo.InvariantCulture),
            RequiredString(Assert.Single(body["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject(), "any_num"));
        AssertNormalButtonAvailability(body, expectedSingle, expectedTen);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DrawRefreshesButtonAvailabilityAndReplayRetainsFrozenBalance(string prefix)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 3600);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);
        var draws = new[]
        {
            (ButtonId: NormalGachaAlphaPolicy.TenDrawButtonId, OperationId: "availability-ten",
                Balance: 600, Single: "1", Ten: "0"),
            (ButtonId: NormalGachaAlphaPolicy.SingleDrawButtonId, OperationId: "availability-single-1",
                Balance: 300, Single: "1", Ten: "0"),
            (ButtonId: NormalGachaAlphaPolicy.SingleDrawButtonId, OperationId: "availability-single-2",
                Balance: 0, Single: "0", Ten: "0")
        };
        var frozenBodies = new List<JsonObject>();

        async Task<JsonObject> Draw(int buttonId, string operationId)
        {
            var response = await protocol.PostEncryptedAsync(
                prefix + "/gacha/play", session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = buttonId },
                session.UserId, session.AccessToken, session.SessionId, operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }

        foreach (var draw in draws)
        {
            var body = await Draw(draw.ButtonId, draw.OperationId);
            var expectedBalance = draw.Balance.ToString(CultureInfo.InvariantCulture);
            Assert.Equal(expectedBalance, RequiredString(body["user_deposit_amount"]!.AsObject(), "free_coin"));
            Assert.Equal(expectedBalance,
                RequiredString(Assert.Single(body["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject(), "any_num"));
            AssertNormalButtonAvailability(body, draw.Single, draw.Ten);
            frozenBodies.Add(body);
        }

        // Replay older responses after later draws have exhausted the live balance.
        for (var index = 0; index < draws.Length; index++)
        {
            var draw = draws[index];
            var replay = await Draw(draw.ButtonId, draw.OperationId);
            Assert.Equal(frozenBodies[index].ToJsonString(), replay.ToJsonString());
            AssertNormalButtonAvailability(replay, draw.Single, draw.Ten);
        }

        var assets = await factory.Store.GetAssetsAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture), CancellationToken.None);
        Assert.Equal(0, assets.FreeCoin);
        Assert.Equal(3, factory.Store.CompletedSettlementCount);
    }

    [Theory]
    [InlineData("/api", 1000101, 5700)]
    [InlineData("/api0000", 1000101, 5700)]
    [InlineData("/api", 1000102, 3000)]
    [InlineData("/api0000", 1000102, 3000)]
    public async Task DrawImmediatelyUpdatesNativeJewelBalanceAndReplayDoesNotDebitAgain(
        string prefix, int buttonId, int expectedBalance)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 6000);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);
        async Task<ProtocolHttpResponse> Draw() => await protocol.PostEncryptedAsync(
            prefix + "/gacha/play", session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = buttonId },
            session.UserId, session.AccessToken, session.SessionId,
            operationId: "jewel-display-snapshot");

        var draw = await Draw();
        Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
        var body = protocol.DecryptResponseBody(draw, session.CryptoKey);
        Assert.Equal(expectedBalance.ToString(CultureInfo.InvariantCulture),
            RequiredString(body["user_deposit_amount"]!.AsObject(), "free_coin"));
        Assert.Equal("0", RequiredString(body["user_deposit_amount"]!.AsObject(), "charge_coin"));
        Assert.Equal(expectedBalance.ToString(CultureInfo.InvariantCulture),
            RequiredString(Assert.Single(body["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject(), "any_num"));

        var replay = await Draw();
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var assets = await factory.Store.GetAssetsAsync(long.Parse(session.UserId, CultureInfo.InvariantCulture), CancellationToken.None);
        Assert.Equal(expectedBalance, assets.FreeCoin);
        Assert.Equal(1, factory.Store.CompletedSettlementCount);
    }

    [Fact]
    public async Task GachaPlayProjectsTheCompleteOwnedUnitCache()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var preload = await protocol.PostEncryptedAsync(
            "/api/user/preload", session.CryptoKey, new JsonObject(),
            session.UserId, session.AccessToken, session.SessionId);
        var before = protocol.DecryptResponseBody(preload, session.CryptoKey);
        var beforeUnitIds = before["user_units"]!.AsArray()
            .Select(unit => RequiredString(unit!.AsObject(), "unit_id"))
            .ToHashSet(StringComparer.Ordinal);
        Assert.NotEmpty(beforeUnitIds);

        var draw = await protocol.PostEncryptedAsync(
            "/api/gacha/play", session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId },
            session.UserId, session.AccessToken, session.SessionId,
            operationId: "complete-owned-unit-cache");
        Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
        var body = protocol.DecryptResponseBody(draw, session.CryptoKey);
        var returnedUnitIds = body["user_units"]!.AsArray()
            .Select(unit => RequiredString(unit!.AsObject(), "unit_id"))
            .ToHashSet(StringComparer.Ordinal);

        Assert.All(beforeUnitIds, unitId => Assert.Contains(unitId, returnedUnitIds));
        Assert.Equal(
            body.ToJsonString(),
            protocol.DecryptResponseBody(
                await protocol.PostEncryptedAsync(
                    "/api/gacha/play", session.CryptoKey,
                    new JsonObject { ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId },
                    session.UserId, session.AccessToken, session.SessionId,
                    operationId: "complete-owned-unit-cache"),
                session.CryptoKey).ToJsonString());
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", false)]
    [InlineData("/api0000", true)]
    public async Task PresentationModeSurvivesEncryptedRouteAndOrderReplay(string prefix, bool customPresentation)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var app = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Gacha:EnableCustomPresentation", customPresentation.ToString()));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);
        async Task<JsonObject> Draw()
        {
            var response = await protocol.PostEncryptedAsync(
                prefix + "/gacha/play", session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId },
                session.UserId, session.AccessToken, session.SessionId,
                operationId: "pv-protocol-frozen-order");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }
        var first = await Draw();
        var replay = await Draw();
        Assert.Equal(first.ToJsonString(), replay.ToJsonString());
        Assert.Equal(customPresentation, first.ContainsKey("lf_gacha_presentation"));
        if (customPresentation)
        {
            var presentation = first["lf_gacha_presentation"]!.AsObject();
            Assert.Equal(1, presentation["version"]!.GetValue<int>());
            Assert.Equal(10001, presentation["pool_id"]!.GetValue<int>());
            Assert.Empty(presentation["clips"]!.AsArray());
            Assert.True(Guid.TryParse(presentation["presentation_id"]!.GetValue<string>(), out _));
        }
        Assert.Single(first["prizes"]!.AsArray());
        Assert.Equal(1, factory.Store.CompletedSettlementCount);
    }

    [Fact]
    public async Task CompletedTutorialPublishesNormalPoolAndReplaysTenDrawOnce()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 3000);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var top = await protocol.PostEncryptedAsync(
            "/api/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        var topBody = protocol.DecryptResponseBody(top, session.CryptoKey);
        var pool = Assert.Single(topBody["gachas"]!.AsArray())!.AsObject();
        Assert.Equal("10001", RequiredString(pool, "gacha_id"));
        Assert.Equal(
            new[] { "1000101", "1000102" },
            pool["buttons"]!.AsArray().Select(button => RequiredString(button!.AsObject(), "id")));
        var projectedPrice = Assert.Single(topBody["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject();
        Assert.Equal("1000", RequiredString(projectedPrice, "any_type"));
        Assert.Equal("0", RequiredString(projectedPrice, "any_id"));
        Assert.Equal("3000", RequiredString(projectedPrice, "any_num"));

        var first = await PlayAsync(client, protocol, session, NormalGachaAlphaPolicy.TenDrawButtonId);
        var replay = await PlayAsync(client, protocol, session, NormalGachaAlphaPolicy.TenDrawButtonId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
        Assert.Equal(firstBody.ToJsonString(), replayBody.ToJsonString());
        var prizes = firstBody["prizes"]!.AsArray();
        Assert.Equal(10, prizes.Count);
        Assert.All(prizes, prize =>
        {
            var item = prize!.AsObject();
            Assert.Equal(21, item.Count);
            Assert.Contains(RequiredString(item, "any_type"), new[] { "2102", "2201", "2501" });
            Assert.Matches("^[0-9]+$", RequiredString(item, "gacha_prize_id"));
        });
        var remainingPrice = Assert.Single(firstBody["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject();
        Assert.Equal("1000", RequiredString(remainingPrice, "any_type"));
        Assert.Equal("0", RequiredString(remainingPrice, "any_id"));
        Assert.Equal("0", RequiredString(remainingPrice, "any_num"));
        Assert.Equal(1, factory.Store.CompletedSettlementCount);
    }

    [Fact]
    public async Task PublishedPrizeListProjectsOfficialNormalAndGuaranteedGroups()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 0);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var response = await protocol.PostEncryptedAsync(
            "/api/gacha/prize_list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["gacha_id"] = NormalGachaAlphaPolicy.PoolId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var groups = protocol.DecryptResponseBody(response, session.CryptoKey)["box_groups"]!.AsArray();
        Assert.Equal(2, groups.Count);

        var normal = Assert.Single(groups, group =>
            RequiredString(group!.AsObject(), "gacha_box_group_id") == "100001")!.AsObject();
        var guaranteed = Assert.Single(groups, group =>
            RequiredString(group!.AsObject(), "gacha_box_group_id") == "100004")!.AsObject();
        var normalBoxes = normal["boxes"]!.AsArray();
        var guaranteedBoxes = guaranteed["boxes"]!.AsArray();
        Assert.Equal(6, normalBoxes.Count);
        Assert.Equal(4, guaranteedBoxes.Count);
        Assert.Equal(
            new[]
            {
                "10000101:2.0000",
                "10000102:8.0000",
                "10000103:30.0000",
                "10000104:3.0000",
                "10000105:12.0000",
                "10000106:45.0000"
            },
            normalBoxes.Select(box =>
                $"{RequiredString(box!.AsObject(), "id")}:{RequiredString(box.AsObject(), "percent")}"));
        Assert.Equal(
            new[]
            {
                "10000401:2.0000",
                "10000402:38.0000",
                "10000403:3.0000",
                "10000404:57.0000"
            },
            guaranteedBoxes.Select(box =>
                $"{RequiredString(box!.AsObject(), "id")}:{RequiredString(box.AsObject(), "percent")}"));

        var normalThreeStarCharacters = Assert.Single(normalBoxes, box =>
            RequiredString(box!.AsObject(), "id") == "10000101")!.AsObject();
        Assert.Equal("1", RequiredString(normalThreeStarCharacters, "type"));
        Assert.Equal("2.0000", RequiredString(normalThreeStarCharacters, "percent"));
        var threeStarCharacterPrizes = normalThreeStarCharacters["prizes"]!.AsArray();
        Assert.Equal(45, threeStarCharacterPrizes.Count);
        var firstPrize = threeStarCharacterPrizes[0]!.AsObject();
        Assert.Equal("10001001", RequiredString(firstPrize, "id"));
        Assert.Equal("0.0444", RequiredString(firstPrize, "percent"));
        Assert.Equal("2102", RequiredString(firstPrize, "any_type"));
        Assert.Equal("801", RequiredString(firstPrize, "any_id"));
        Assert.Equal("1", RequiredString(firstPrize, "any_num"));

        Assert.All(groups, group =>
        {
            _ = RequiredString(group!.AsObject(), "gacha_box_group_id");
            Assert.All(group["boxes"]!.AsArray(), box =>
            {
                var boxObject = box!.AsObject();
                _ = RequiredString(boxObject, "id");
                _ = RequiredString(boxObject, "type");
                _ = RequiredString(boxObject, "percent");
                Assert.All(boxObject["prizes"]!.AsArray(), prize =>
                {
                    var prizeObject = prize!.AsObject();
                    _ = RequiredString(prizeObject, "id");
                    _ = RequiredString(prizeObject, "percent");
                    _ = RequiredString(prizeObject, "any_type");
                    _ = RequiredString(prizeObject, "any_id");
                    _ = RequiredString(prizeObject, "any_num");
                });
            });
        });
    }

    [Fact]
    public async Task EquipmentSettlementAppearsInPreloadAndHomeWithTheSameInstanceId()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);
        var settlement = await factory.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [
                    new NormalGachaAlphaPrizeRoll(
                        10_001_037,
                        NormalGachaAlphaPrizeKind.Equipment,
                        1,
                        0,
                        0,
                        11_001,
                        2501,
                        11_001,
                        1)
                ],
                "normal-gacha-equipment-startup-projection",
                new DateTimeOffset(2026, 8, 27, 8, 0, 0, TimeSpan.Zero),
                _ => "{}",
                "normal-gacha-equipment-startup-projection"),
            CancellationToken.None);
        var expectedAuthId = Assert.Single(settlement.Settlement!.PrizeAcquisitions).EquipmentAuthId;

        var preload = await protocol.PostEncryptedAsync(
            "/api0000/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var home = await protocol.PostEncryptedAsync(
            "/api0000/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var warehouse = await protocol.PostEncryptedAsync(
            "/api0000/warehouse/list",
            session.CryptoKey,
            new JsonObject { ["warehouse_id"] = 1 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        Assert.Equal(HttpStatusCode.OK, warehouse.StatusCode);
        var preloadEquipments = protocol.DecryptResponseBody(preload, session.CryptoKey)
            ["user_equipments"]!.AsArray();
        var homeEquipments = protocol.DecryptResponseBody(home, session.CryptoKey)
            ["user_equipments"]!.AsArray();
        var equipment = Assert.Single(preloadEquipments)!.AsObject();
        Assert.Equal(expectedAuthId!.Value.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "auth_id"));
        Assert.Equal("11001", RequiredString(equipment, "equipment_id"));
        Assert.Equal("1", RequiredString(equipment, "level"));
        Assert.Equal("0", RequiredString(equipment, "exp"));
        Assert.Equal(preloadEquipments.ToJsonString(), homeEquipments.ToJsonString());
        Assert.Empty(protocol.DecryptResponseBody(warehouse, session.CryptoKey)
            ["user_equipment_warehouses"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DrawnEquipmentLockIsReplayableAndPersistsAcrossRelogin(string prefix)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var operationId = $"equipment-lock-{Guid.NewGuid():N}";
        var lockBody = BuildEquipmentLockBody(session, authId, isLocked: true);

        var locked = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/lock",
            session.CryptoKey,
            lockBody,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/lock",
            session.CryptoKey,
            lockBody,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        var conflict = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/lock",
            session.CryptoKey,
            BuildEquipmentLockBody(session, authId, isLocked: false),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var lockedBody = protocol.DecryptResponseBody(locked, session.CryptoKey);
        Assert.Equal(
            lockedBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            new[] { "user_equipment", "opened_event_ids" },
            lockedBody.Select(property => property.Key));
        Assert.Equal("2", RequiredString(lockedBody["user_equipment"]!.AsObject(), "status"));
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "equipment_lock_request_conflict",
            RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));

        var saveLocked = await protocol.PostEncryptedAsync(
            $"{prefix}/deck/save_decks",
            session.CryptoKey,
            BuildDeckSaveBody(Position(1, 101, (1, authId))),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, saveLocked.StatusCode);
        AssertDeckEquipment(
            protocol.DecryptResponseBody(saveLocked, session.CryptoKey),
            authId);

        var reauthenticated = await ReauthenticateAsync(protocol, session.DeviceUuid);
        var home = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeBody = protocol.DecryptResponseBody(home, reauthenticated.CryptoKey);
        Assert.Equal(
            "2",
            RequiredString(
                Assert.Single(homeBody["user_equipments"]!.AsArray())!.AsObject(),
                "status"));
        AssertDeckEquipment(homeBody, authId);

        var staleSession = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/lock",
            session.CryptoKey,
            BuildEquipmentLockBody(session, authId, isLocked: false),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, staleSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(staleSession.Envelope["error"]!.AsObject(), "code"));

        var unlocked = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/lock",
            reauthenticated.CryptoKey,
            BuildEquipmentLockBody(reauthenticated, authId, isLocked: false),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId,
            operationId: $"equipment-unlock-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.OK, unlocked.StatusCode);
        Assert.Equal(
            "1",
            RequiredString(
                protocol.DecryptResponseBody(unlocked, reauthenticated.CryptoKey)
                    ["user_equipment"]!.AsObject(),
                "status"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DrawnEquipmentSaleCreditsCoinOnceAndPersistsAcrossRelogin(string prefix)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var operationId = $"equipment-sale-{Guid.NewGuid():N}";
        var body = BuildEquipmentSaleBody(session, authId);

        var sold = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        var conflict = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/sale",
            session.CryptoKey,
            BuildEquipmentSaleBody(session, authId + 1),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var soldBody = protocol.DecryptResponseBody(sold, session.CryptoKey);
        Assert.Equal(
            soldBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var sale = Assert.Single(soldBody["sales"]!.AsArray())!.AsObject();
        Assert.Equal("1101", RequiredString(sale, "any_type"));
        Assert.Equal("0", RequiredString(sale, "any_id"));
        Assert.Equal("1000", RequiredString(sale, "any_num"));
        EquipmentProtocolAssertions.AssertDeleted(soldBody, [authId]);
        Assert.Empty(soldBody["user_growth_equipments"]!.AsArray());
        Assert.Empty(soldBody["user_ornaments"]!.AsArray());
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "equipment_sale_request_conflict",
            RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));

        var reauthenticated = await ReauthenticateAsync(protocol, session.DeviceUuid);
        var home = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeBody = protocol.DecryptResponseBody(home, reauthenticated.CryptoKey);
        Assert.Empty(homeBody["user_equipments"]!.AsArray());
        Assert.Equal(
            "1000",
            RequiredString(homeBody["user_status"]!.AsObject(), "ordinary_coin"));
    }

    [Fact]
    public async Task EquipmentSaleWithoutOperationIdUsesShortTransportReplay()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var body = BuildEquipmentSaleBody(session, authId);

        var sold = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var replay = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            protocol.DecryptResponseBody(sold, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(1000, (await factory.Store.GetAssetsAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None)).OrdinaryCoin);
        Assert.Empty(await factory.Store.GetEquipmentsAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None));
    }

    [Fact]
    public async Task EquipmentSaleRejectsLockedUnknownAndGrowthRequestsWithoutMutation()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var locked = await protocol.PostEncryptedAsync(
            "/api/equipment/lock",
            session.CryptoKey,
            BuildEquipmentLockBody(session, authId, isLocked: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, locked.StatusCode);

        var saleLocked = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            BuildEquipmentSaleBody(session, authId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var saleUnknown = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            BuildEquipmentSaleBody(session, authId + 10_000),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        // 成长素材出售已经恢复，所以这里钉的不再是「整族不支持」，而是两条仍然必须
        // 被挡住的分支：一条形状不合法，一条 ID 不在资产白名单里。两条都不能落账。
        var malformedGrowth = BuildEquipmentSaleBody(session, authId);
        malformedGrowth["growth_equipment_info"] = new JsonArray(new JsonObject());
        var saleMalformedGrowth = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            malformedGrowth,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var unknownGrowth = BuildEquipmentSaleBody(session);
        unknownGrowth["growth_equipment_info"] = new JsonArray(
            new JsonObject
            {
                ["equipment_id"] = 12_002,
                ["num"] = 1
            });
        var saleUnknownGrowth = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            unknownGrowth,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal("equipment_sale_locked", RequiredString(
            saleLocked.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal("equipment_sale_not_owned", RequiredString(
            saleUnknown.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal("invalid_equipment_sale", RequiredString(
            saleMalformedGrowth.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal("equipment_sale_growth_unsupported", RequiredString(
            saleUnknownGrowth.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal(0, (await factory.Store.GetAssetsAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None)).OrdinaryCoin);
        Assert.Single(await factory.Store.GetEquipmentsAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None));
    }

    [Fact]
    public async Task EquipmentSaleSettlesGrowthMaterialsWithoutAnyEquipmentInstance()
    {
        // 实机报的就是这一发：出售界面只勾了万华镜，auth_ids 是空数组。
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        factory.Store.SeedGrowthEquipment(12_001, 5);
        factory.Store.SeedGrowthEquipment(22_001, 2);

        var body = BuildEquipmentSaleBody(session);
        body["growth_equipment_info"] = new JsonArray(
            new JsonObject { ["equipment_id"] = 12_001, ["num"] = 3 });
        var sold = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
        var soldBody = protocol.DecryptResponseBody(sold, session.CryptoKey);
        // 12001 的 saleOrdinaryCoin 是 200，卖 3 个就是 600。
        var assets = await factory.Store.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(600, assets.OrdinaryCoin);

        // 响应体要把剩余素材全量带回去，而且两个字段都得是 string——客户端的
        // UserGrowthEquipmentResponseData 吃不下数字。
        var remaining = soldBody["user_growth_equipments"]!.AsArray();
        Assert.Equal(2, remaining.Count);
        Assert.Equal("12001", RequiredString(remaining[0]!.AsObject(), "equipment_id"));
        Assert.Equal("2", RequiredString(remaining[0]!.AsObject(), "num"));
        Assert.Equal("22001", RequiredString(remaining[1]!.AsObject(), "equipment_id"));
        Assert.Equal("2", RequiredString(remaining[1]!.AsObject(), "num"));

        // 没勾的素材和普通装备都不能被顺手动掉。
        Assert.Equal(2, assets.GrowthEquipments.Single(
            balance => balance.EquipmentId == 12_001).Amount);
        Assert.Equal(2, assets.GrowthEquipments.Single(
            balance => balance.EquipmentId == 22_001).Amount);
        var equipment = Assert.Single(
            await factory.Store.GetEquipmentsAsync(userId, CancellationToken.None));
        Assert.Equal(authId, equipment.AuthId);
    }

    [Fact]
    public async Task EquipmentSaleSettlesGrowthMaterialsAlongsideEquipmentInstances()
    {
        // 混选：一件普通装备（11001，售价 1000）加两个万华镜（12001，200 each）。
        // 金币和素材扣减在同一条事务里，所以要么都生效要么都不生效。
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        factory.Store.SeedGrowthEquipment(12_001, 5);

        var body = BuildEquipmentSaleBody(session, authId);
        body["growth_equipment_info"] = new JsonArray(
            new JsonObject { ["equipment_id"] = 12_001, ["num"] = 2 });
        var sold = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
        var assets = await factory.Store.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(1400, assets.OrdinaryCoin);
        Assert.Equal(3, assets.GrowthEquipments.Single(
            balance => balance.EquipmentId == 12_001).Amount);
        Assert.Empty(await factory.Store.GetEquipmentsAsync(userId, CancellationToken.None));
    }

    [Fact]
    public async Task EquipmentSaleRejectsGrowthMaterialsBeyondTheOwnedAmount()
    {
        // 数量不足要落成一条带中文提示的正常失败。如果漏了这层校验，负余额保护会
        // 抛 InvalidOperationException，客户端看到的是 500 空白框。
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        factory.Store.SeedGrowthEquipment(12_001, 1);

        var body = BuildEquipmentSaleBody(session);
        body["growth_equipment_info"] = new JsonArray(
            new JsonObject { ["equipment_id"] = 12_001, ["num"] = 2 });
        var rejected = await protocol.PostEncryptedAsync(
            "/api/equipment/sale",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal("equipment_sale_growth_insufficient", RequiredString(
            rejected.Envelope["error"]!.AsObject(), "code"));
        var assets = await factory.Store.GetAssetsAsync(userId, CancellationToken.None);
        Assert.Equal(0, assets.OrdinaryCoin);
        Assert.Equal(1, assets.GrowthEquipments.Single(
            balance => balance.EquipmentId == 12_001).Amount);
    }

    [Theory]
    [InlineData("0", "1")]
    [InlineData("1", "2")]
    [InlineData("false", "1")]
    [InlineData("true", "2")]
    [InlineData("2", null)]
    [InlineData("-1", null)]
    [InlineData("0.5", null)]
    [InlineData("\"1\"", null)]
    [InlineData("null", null)]
    public async Task EquipmentLockAcceptsOnlyNativeZeroOneOrLegacyBooleans(string flag, string? expectedStatus)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var body = BuildEquipmentLockBody(session, authId, isLocked: true);
        body["is_lock"] = JsonNode.Parse(flag);
        var response = await protocol.PostEncryptedAsync(
            "/api0000/equipment/lock", session.CryptoKey, body,
            session.UserId, session.AccessToken, session.SessionId);

        if (expectedStatus is null)
        {
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid_equipment_lock", RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(expectedStatus, protocol.DecryptResponseBody(response, session.CryptoKey)
                ["user_equipment"]!["status"]!.GetValue<string>());
        }
    }

    [Fact]
    public async Task EquipmentLockRejectsUnknownEquipmentMismatchedUserAndUnsupportedShape()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);

        var unknown = await protocol.PostEncryptedAsync(
            "/api/equipment/lock",
            session.CryptoKey,
            BuildEquipmentLockBody(session, authId + 10_000, isLocked: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var mismatched = await protocol.PostEncryptedAsync(
            "/api/equipment/lock",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture) + 1,
                ["auth_id"] = authId,
                ["is_lock"] = true
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var unsupported = BuildEquipmentLockBody(session, authId, isLocked: true);
        unsupported["unexpected"] = 1;
        var unsupportedResponse = await protocol.PostEncryptedAsync(
            "/api/equipment/lock",
            session.CryptoKey,
            unsupported,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.Equal(
            "equipment_not_owned",
            RequiredString(unknown.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal(HttpStatusCode.BadRequest, mismatched.StatusCode);
        Assert.Equal(
            "equipment_user_mismatch",
            RequiredString(mismatched.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal(HttpStatusCode.BadRequest, unsupportedResponse.StatusCode);
        Assert.Equal(
            "invalid_equipment_lock",
            RequiredString(unsupportedResponse.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public async Task DrawnEquipmentCanBeSavedInDeckAndPersistsAcrossRelogin()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);

        var save = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildDeckSaveBody(
                Position(1, 101, (Slot: 1, AuthId: authId))),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, save.StatusCode);
        AssertDeckEquipment(
            protocol.DecryptResponseBody(save, session.CryptoKey),
            expectedAuthId: authId);

        var reauthenticated = await ReauthenticateAsync(protocol, session.DeviceUuid);
        var home = await protocol.PostEncryptedAsync(
            "/api/user/home",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);

        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        AssertDeckEquipment(
            protocol.DecryptResponseBody(home, reauthenticated.CryptoKey),
            expectedAuthId: authId);
    }

    [Fact]
    public async Task DrawnEquipmentCanBeEquippedThenUnequippedAndStaysRemovedAfterRelogin()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);

        var equipped = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildDeckSaveBody(Position(1, 101, (1, authId))),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, equipped.StatusCode);
        AssertDeckEquipment(protocol.DecryptResponseBody(equipped, session.CryptoKey), authId);

        var unequipped = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildDeckSaveBody(Position(1, 101, (1, 0))),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, unequipped.StatusCode);
        AssertDeckHasNoEquipment(protocol.DecryptResponseBody(unequipped, session.CryptoKey));

        var reauthenticated = await ReauthenticateAsync(protocol, session.DeviceUuid);
        var home = await protocol.PostEncryptedAsync(
            "/api/user/home",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        AssertDeckHasNoEquipment(protocol.DecryptResponseBody(home, reauthenticated.CryptoKey));
    }

    [Fact]
    public async Task DrawnEquipmentCanEnterBattleAndIsFrozenInTheStartTicket()
    {
        using var factory = new PublishedNormalGachaFactory(
            initialFreeCoin: 300,
            enableBattleStart: true);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var save = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            BuildDeckSaveBody(Position(1, 101, (1, authId))),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, save.StatusCode);

        var start = await protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            session.CryptoKey,
            BuildBattleStartBody(session, BattlePosition(1, 101, (1, authId))),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var tickets = factory.Services.GetRequiredService<ActiveBattleTicketStore>();
        Assert.True(tickets.TryGet(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            session.SessionId,
            DateTimeOffset.UtcNow,
            out var ticket));
        var frozenPosition = Assert.Single(ticket!.Deck);
        var frozenEquipment = Assert.Single(frozenPosition.Equipments);
        Assert.Equal(1, frozenEquipment.Slot);
        Assert.Equal(authId, frozenEquipment.AuthId);
    }

    [Fact]
    public async Task BattleStartRejectsUnownedLockedSlotAndDuplicateEquipmentInstances()
    {
        using var factory = new PublishedNormalGachaFactory(
            initialFreeCoin: 300,
            enableBattleStart: true);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var bodies = new[]
        {
            BuildBattleStartBody(session, BattlePosition(1, 101, (1, authId + 10_000))),
            BuildBattleStartBody(session, BattlePosition(1, 101, (2, authId))),
            BuildBattleStartBody(
                session,
                BattlePosition(1, 101, (1, authId)),
                BattlePosition(3, 201, (1, authId)))
        };

        foreach (var body in bodies)
        {
            var response = await protocol.PostEncryptedAsync(
                "/api/quest/battle_start",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "unsupported_battle_start_equipment",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DeckSaveRejectsInvalidEquipmentAssignments(string prefix)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        var before = System.Text.Json.JsonSerializer.Serialize((await players.GetByUserIdAsync(
            long.Parse(session.UserId), CancellationToken.None))!.Decks);
        var cases = new (string Code, JsonObject Body)[]
        {
            (
                "invalid_deck_equipment_slot",
                BuildDeckSaveBody(Position(1, 101, (2, authId)))),
            (
                "deck_equipment_not_owned",
                BuildDeckSaveBody(Position(1, 101, (1, authId + 10_000)))),
            (
                "duplicate_deck_equipment_slot",
                BuildDeckSaveBody(Position(1, 101, (1, authId), (1, 0)))),
            (
                "duplicate_deck_equipment",
                BuildDeckSaveBody(
                    Position(1, 101, (1, authId)),
                    Position(2, 201, (1, authId)))),
            (
                "deck_equipment_without_unit",
                BuildDeckSaveBody(Position(1, 0, (1, authId))))
        };

        foreach (var (expectedCode, body) in cases)
        {
            var response = await protocol.PostEncryptedAsync(
                prefix + "/deck/save_decks",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            var recoverable = expectedCode is "invalid_deck_equipment_slot" or "deck_equipment_without_unit";
            Assert.Equal(recoverable ? HttpStatusCode.OK : HttpStatusCode.BadRequest, response.StatusCode);
            var error = response.Envelope["error"]!.AsObject();
            Assert.Equal(recoverable ? "4200" : expectedCode, RequiredString(error, "code"));
            if (recoverable)
            {
                Assert.Equal(expectedCode, error["reason"]!.ToString());
                Assert.Equal("编队未保存", error["cap"]!.ToString());
                Assert.Contains("第1队位置1", error["mes"]!.ToString());
                Assert.Equal("50", error["btns"]![0]!["type"]!.ToString());
            }
            Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize((await players.GetByUserIdAsync(
                long.Parse(session.UserId), CancellationToken.None))!.Decks));
        }
        var corrected = await protocol.PostEncryptedAsync(prefix + "/deck/save_decks", session.CryptoKey,
            BuildDeckSaveBody(Position(1, 101, (1, authId))), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, corrected.StatusCode);
        Assert.Null(corrected.Envelope["error"]);
        AssertNativeEquipmentSlots(protocol.DecryptResponseBody(corrected, session.CryptoKey)
            ["user_decks"]![0]!["positions"]![0]!.AsObject(), authId);
    }

    [Fact]
    public async Task SameEquipmentCanBeReusedAcrossDeckPresets()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var authId = await SettleEquipmentAsync(factory, session, 11_001);
        var response = await protocol.PostEncryptedAsync(
            "/api/deck/save_decks",
            session.CryptoKey,
            new JsonObject
            {
                ["user_decks"] = new JsonArray(
                    Deck(1, Position(1, 101, (1, authId))),
                    Deck(2, Position(1, 101, (1, authId))))
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var decks = protocol.DecryptResponseBody(response, session.CryptoKey)
            ["user_decks"]!.AsArray();
        Assert.Equal(2, decks.Count);
        Assert.All(
            decks,
            deck =>
            {
                var position = Assert.Single(deck!["positions"]!.AsArray())!.AsObject();
                AssertNativeEquipmentSlots(position, authId);
            });
    }

    [Theory]
    [InlineData("/api", 1000101, 0)]
    [InlineData("/api0000", 1000101, 299)]
    [InlineData("/api", 1000102, 600)]
    [InlineData("/api0000", 1000102, 2999)]
    public async Task InsufficientFreeCoinReturnsNativeReloadDialogWithoutSettling(string prefix, int button, int balance)
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: balance);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        async Task<ProtocolHttpResponse> Draw() => await protocol.PostEncryptedAsync(prefix + "/gacha/play",
            session.CryptoKey, new JsonObject { ["gacha_button_id"] = button, ["request_id"] = "insufficient-dialog" },
            session.UserId, session.AccessToken, session.SessionId);
        var response = await Draw();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal("4100", RequiredString(error, "code"));
        Assert.Equal("宝珠不足", RequiredString(error, "cap"));
        Assert.Contains("宝珠不足", RequiredString(error, "mes"));
        var confirm = Assert.Single(error["btns"]!.AsArray())!.AsObject();
        Assert.Equal("70", RequiredString(confirm, "type"));
        Assert.Equal("确定", RequiredString(confirm, "cap"));
        Assert.Empty(RequiredString(confirm, "url"));
        Assert.Equal("1", RequiredString(confirm, "highlighted"));
        Assert.Empty(protocol.DecryptResponseBody(response, session.CryptoKey));
        var retry = await Draw();
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.True(JsonNode.DeepEquals(error, retry.Envelope["error"]));
        Assert.Equal(0, factory.Store.CompletedSettlementCount);
        Assert.Equal(balance, (await factory.Store.GetAssetsAsync(long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None)).FreeCoin);
    }

    [Fact]
    public async Task TutorialCompletionRejectsAnotherPublishedRewardRevisionBeforeChangingState()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 0);
        await factory.Services.GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"tutorial-reward-mismatch-{Guid.NewGuid():N}",
                Guid.NewGuid().ToString("D"),
                DateTimeOffset.UtcNow,
                CancellationToken.None,
                rewardRevision: "another-reward-revision");
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "content_release_reward_unavailable",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        var player = await factory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None);
        Assert.NotNull(player);
        Assert.False(player!.TutorialGachaPlayed);
    }

    [Fact]
    public async Task PublishedContentReleaseWithAnotherGachaRevisionFailsClosed()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 3000);
        await factory.Services.GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"gacha-mismatch-{Guid.NewGuid():N}",
                Guid.NewGuid().ToString("D"),
                DateTimeOffset.UtcNow,
                CancellationToken.None);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var top = await protocol.PostEncryptedAsync(
            "/api/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var gachas = protocol.DecryptResponseBody(top, session.CryptoKey)["gachas"]!.AsArray();
        Assert.DoesNotContain(gachas, item =>
            item is not null && RequiredString(item.AsObject(), "gacha_id") == "10001");

        var play = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId);
        Assert.Equal(HttpStatusCode.BadRequest, play.StatusCode);
        Assert.Equal(
            "unsupported_gacha_button",
            RequiredString(play.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData(RuntimeTier.Formal)]
    [InlineData(RuntimeTier.PublicBeta)]
    public async Task PublicRuntimeWithoutPublishedContentReleaseKeepsNormalPoolClosed(
        RuntimeTier runtimeTier)
    {
        using var factory = new PublishedNormalGachaFactory(
            initialFreeCoin: 300,
            runtimeTier: runtimeTier);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var top = await protocol.PostEncryptedAsync(
            "/api/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.Empty(protocol.DecryptResponseBody(top, session.CryptoKey)["gachas"]!.AsArray());
        var play = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId);
        Assert.Equal(HttpStatusCode.BadRequest, play.StatusCode);
        Assert.Equal(
            "unsupported_gacha_button",
            RequiredString(play.Envelope["error"]!.AsObject(), "code"));
    }

    [Fact]
    public void StartupRejectsConfiguredRevisionOutsideTheImmutableCatalog()
    {
        using var factory = new PublishedNormalGachaFactory(
            initialFreeCoin: 300,
            configuredRevision: "lostflag-normal-gacha-master-57201/unknown");

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());

        Assert.Contains("not in the immutable Master catalog", exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishedHistoricalRevisionFreezesPrizeListDrawAndSettlement()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 300);
        var historicalRevision = factory.Services
            .GetRequiredService<NormalGachaPoolRevisionCatalog>()
            .List()[0];
        await factory.Services.GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"historical-gacha-{Guid.NewGuid():N}",
                Guid.NewGuid().ToString("D"),
                DateTimeOffset.UtcNow,
                CancellationToken.None,
                gachaRevision: historicalRevision.Id);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var top = await protocol.PostEncryptedAsync(
            "/api/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        var pool = Assert.Single(
            protocol.DecryptResponseBody(top, session.CryptoKey)["gachas"]!.AsArray())!
            .AsObject();
        Assert.Equal(
            NormalGachaAlphaPolicy.PoolId.ToString(CultureInfo.InvariantCulture),
            RequiredString(pool, "gacha_id"));

        var prizeList = await protocol.PostEncryptedAsync(
            "/api/gacha/prize_list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["gacha_id"] = NormalGachaAlphaPolicy.PoolId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, prizeList.StatusCode);
        var groups = protocol.DecryptResponseBody(prizeList, session.CryptoKey)["box_groups"]!.AsArray();
        var projectedPrizeIds = groups
            .SelectMany(group => group!["boxes"]!.AsArray())
            .SelectMany(box => box!["prizes"]!.AsArray())
            .Select(prize => long.Parse(
                RequiredString(prize!.AsObject(), "id"),
                CultureInfo.InvariantCulture))
            .ToArray();
        Assert.Equal(historicalRevision.PrizeCount, projectedPrizeIds.Distinct().Count());

        var play = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId);
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);
        Assert.NotNull(factory.Store.LastSettlement);
        Assert.Equal(historicalRevision.Id, factory.Store.LastSettlement!.PoolRevision);
        Assert.All(
            factory.Store.LastSettlement.PrizeAcquisitions,
            acquisition => Assert.Contains(acquisition.SourcePrizeId, projectedPrizeIds));
    }

    [Fact]
    public async Task OperationIdPreventsASecondSettlementAndRejectsChangedButtons()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 3300);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        const string operationId = "normal-gacha-draw-001";
        var first = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.TenDrawButtonId,
            operationId);
        var replay = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.TenDrawButtonId,
            operationId);
        var conflict = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            operationId);

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "normal_gacha_request_conflict",
            RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));
        Assert.Equal(1, factory.Store.CompletedSettlementCount);
    }

    [Fact]
    public async Task NewOperationIdStartsANewDrawWhileHeaderlessRetryReplaysTheLatestOrder()
    {
        using var factory = new PublishedNormalGachaFactory(initialFreeCoin: 900);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        await CompleteTutorialGachaAsync(protocol, session);

        var legacyFirst = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId);
        var operationFirst = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            "normal-gacha-draw-transition-001");
        var operationReplay = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId,
            "normal-gacha-draw-transition-001");
        var headerlessReplay = await PlayAsync(
            client,
            protocol,
            session,
            NormalGachaAlphaPolicy.SingleDrawButtonId);

        Assert.Equal(HttpStatusCode.OK, legacyFirst.StatusCode);
        Assert.Equal(HttpStatusCode.OK, operationFirst.StatusCode);
        Assert.Equal(
            protocol.DecryptResponseBody(operationFirst, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(operationReplay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            protocol.DecryptResponseBody(operationFirst, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(headerlessReplay, session.CryptoKey).ToJsonString());
        Assert.Equal(2, factory.Store.CompletedSettlementCount);
    }

    [Fact]
    public async Task InMemoryOperationIdReplayOutlivesTheLegacyWindowAndPersistsFailure()
    {
        using var completedFactory = new PublishedNormalGachaFactory(initialFreeCoin: 3000);
        using var completedClient = completedFactory.CreateClient();
        _ = completedFactory.Services.GetRequiredService<INormalGachaAlphaStore>();
        var requestedAt = new DateTimeOffset(2026, 8, 27, 3, 0, 0, TimeSpan.Zero);
        var completed = await completedFactory.Store.SettleAsync(
            Command(
                NormalGachaAlphaPolicy.TenDrawButtonId,
                Enumerable.Repeat(301, 10).ToArray(),
                "button:1000102",
                requestedAt,
                "normal-gacha-draw-002",
                _ => "{\"result\":\"stored\"}"),
            CancellationToken.None);
        var replay = await completedFactory.Store.SettleAsync(
            Command(
                NormalGachaAlphaPolicy.TenDrawButtonId,
                Enumerable.Repeat(401, 10).ToArray(),
                "button:1000102",
                requestedAt.AddDays(1),
                "normal-gacha-draw-002",
                _ => throw new InvalidOperationException("A durable replay must not redraw.")),
            CancellationToken.None);
        var conflict = await completedFactory.Store.SettleAsync(
            Command(
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [401],
                "button:1000101",
                requestedAt.AddDays(1),
                "normal-gacha-draw-002",
                _ => throw new InvalidOperationException("A conflicting operation must not redraw.")),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.Completed, completed.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Replayed, replay.Status);
        Assert.Equal("{\"result\":\"stored\"}", replay.ResponseJson);
        Assert.Equal(NormalGachaAlphaSettlementStatus.Conflict, conflict.Status);
        Assert.Equal(1, completedFactory.Store.CompletedSettlementCount);

        using var insufficientFactory = new PublishedNormalGachaFactory(initialFreeCoin: 0);
        using var insufficientClient = insufficientFactory.CreateClient();
        _ = insufficientFactory.Services.GetRequiredService<INormalGachaAlphaStore>();
        var insufficient = await insufficientFactory.Store.SettleAsync(
            Command(
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [301],
                "button:1000101",
                requestedAt,
                "normal-gacha-draw-003",
                _ => throw new InvalidOperationException("Insufficient draws do not create a response.")),
            CancellationToken.None);
        var failedReplay = await insufficientFactory.Store.SettleAsync(
            Command(
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [401],
                "button:1000101",
                requestedAt.AddDays(1),
                "normal-gacha-draw-003",
                _ => throw new InvalidOperationException("A stored failure must not redraw.")),
            CancellationToken.None);

        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, insufficient.Status);
        Assert.Equal(NormalGachaAlphaSettlementStatus.InsufficientBalance, failedReplay.Status);
        Assert.Equal(
            NormalGachaAlphaPolicy.BuildInsufficientBalanceFailureResponse(),
            failedReplay.ResponseJson);
        Assert.Equal(0, insufficientFactory.Store.CompletedSettlementCount);
    }

    private static async Task CompleteTutorialGachaAsync(
        ProtocolTestClient protocol,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static Task<ProtocolHttpResponse> PlayAsync(
        HttpClient client,
        ProtocolTestClient protocol,
        SessionCredentials session,
        int buttonId,
        string? operationId = null)
    {
        var body = new JsonObject { ["gacha_button_id"] = buttonId };
        if (operationId is null)
        {
            return protocol.PostEncryptedAsync(
                "/api/gacha/play",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
        }

        return PostWithOperationIdAsync(client, protocol, session, body, operationId);
    }

    private static async Task<ProtocolHttpResponse> PostWithOperationIdAsync(
        HttpClient client,
        ProtocolTestClient protocol,
        SessionCredentials session,
        JsonObject body,
        string operationId)
    {
        var payload = protocol.BuildEncryptedEnvelope(
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/gacha/play")
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-LF-Operation-Id", operationId);
        using var response = await client.SendAsync(request);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        return new ProtocolHttpResponse(response.StatusCode, envelope);
    }

    private static NormalGachaAlphaSettleCommand Command(
        int buttonId,
        IReadOnlyList<int> unitIds,
        string fingerprint,
        DateTimeOffset requestedAtUtc,
        string? operationId,
        Func<NormalGachaAlphaSettlement, string> responseFactory) =>
        new(
            UserId: 1,
            ButtonId: buttonId,
            DrawPrizes: unitIds.Select(UnitPrize).ToArray(),
            RequestFingerprint: fingerprint,
            RequestedAtUtc: requestedAtUtc,
            ResponseFactory: responseFactory,
            OperationId: operationId);

    private static NormalGachaAlphaPrizeRoll UnitPrize(int unitId) =>
        new(
            90_000_000L + unitId,
            NormalGachaAlphaPrizeKind.Unit,
            3,
            unitId,
            unitId,
            0,
            2102,
            unitId,
            1);

    private static async Task<int> SettleEquipmentAsync(
        PublishedNormalGachaFactory factory,
        SessionCredentials session,
        int equipmentId)
    {
        var operationId = $"normal-gacha-equipment-{Guid.NewGuid():N}";
        var result = await factory.Store.SettleAsync(
            new NormalGachaAlphaSettleCommand(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                NormalGachaAlphaPolicy.SingleDrawButtonId,
                [
                    new NormalGachaAlphaPrizeRoll(
                        90_000_000L + equipmentId,
                        NormalGachaAlphaPrizeKind.Equipment,
                        1,
                        0,
                        0,
                        equipmentId,
                        2501,
                        equipmentId,
                        1)
                ],
                operationId,
                DateTimeOffset.UtcNow,
                _ => "{}",
                operationId),
            CancellationToken.None);
        return Assert.Single(result.Settlement!.PrizeAcquisitions).EquipmentAuthId!.Value;
    }

    private static JsonObject BuildDeckSaveBody(params JsonObject[] positions) =>
        new()
        {
            ["user_decks"] = new JsonArray(Deck(1, positions))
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

    private static JsonObject BattlePosition(
        int pos,
        int unitId,
        params (int Slot, int AuthId)[] equipments)
    {
        var authIdsBySlot = equipments.ToDictionary(entry => entry.Slot, entry => entry.AuthId);
        return new JsonObject
        {
            ["pos"] = pos,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                Enumerable.Range(1, 4)
                    .Select(
                        slot => new JsonObject
                        {
                            ["slot"] = slot,
                            ["auth_id"] = authIdsBySlot.GetValueOrDefault(slot)
                        })
                    .ToArray()),
            ["mercenary"] = null
        };
    }

    private static JsonObject BuildBattleStartBody(
        SessionCredentials session,
        params JsonObject[] positions) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = QuestOptions.FirstNormalStageId,
            ["deck"] = new JsonArray(positions),
            ["prologue_unit_id"] = 101
        };

    private static JsonObject BuildEquipmentLockBody(
        SessionCredentials session,
        int authId,
        bool isLocked) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["auth_id"] = authId,
            ["is_lock"] = isLocked
        };

    private static JsonObject BuildEquipmentSaleBody(
        SessionCredentials session,
        params int[] authIds) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["auth_ids"] = new JsonArray(
                authIds.Select(authId => JsonValue.Create(authId)).ToArray()),
            ["growth_equipment_info"] = new JsonArray()
        };

    private static void AssertDeckEquipment(JsonObject body, int expectedAuthId)
    {
        var deck = Assert.Single(body["user_decks"]!.AsArray())!.AsObject();
        var position = Assert.Single(deck["positions"]!.AsArray())!.AsObject();
        AssertNativeEquipmentSlots(position, expectedAuthId);
    }

    private static void AssertDeckHasNoEquipment(JsonObject body)
    {
        var deck = Assert.Single(body["user_decks"]!.AsArray())!.AsObject();
        var position = Assert.Single(deck["positions"]!.AsArray())!.AsObject();
        AssertNativeEquipmentSlots(position, 0);
    }

    /// <summary>
    /// The deck projection replays all four native equipment slots, filling the
    /// unused ones with the zero placeholder the client originally sent. Battle
    /// start rejects a deck that is missing a slot, so asserting the whole shape
    /// keeps the equip flow honest about what the client replays into combat.
    /// </summary>
    private static void AssertNativeEquipmentSlots(JsonObject position, int expectedSlotOneAuthId)
    {
        var equipments = position["equipments"]!.AsArray();
        Assert.Equal(
            new[]
            {
                ("1", expectedSlotOneAuthId.ToString(CultureInfo.InvariantCulture)),
                ("2", "0"),
                ("3", "0"),
                ("4", "0")
            },
            equipments.Select(value =>
            {
                var equipment = value!.AsObject();
                return (
                    RequiredString(equipment, "slot"),
                    RequiredString(equipment, "auth_id"));
            }));
    }

    private static Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol) =>
        EstablishSessionAsync(protocol, $"normal-gacha-flow-{Guid.NewGuid():N}");

    private static Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string uuid) =>
        EstablishSessionAsync(protocol, uuid);

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string uuid)
    {
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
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
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static void AssertNormalButtonAvailability(JsonObject body, string expectedSingle, string expectedTen)
    {
        var pool = Assert.Single(body["gachas"]!.AsArray(), gacha =>
            RequiredString(gacha!.AsObject(), "gacha_id") == NormalGachaAlphaPolicy.PoolId.ToString(CultureInfo.InvariantCulture))!;
        var buttons = pool["buttons"]!.AsArray();
        Assert.Equal(expectedSingle, RequiredString(Assert.Single(buttons, button =>
            RequiredString(button!.AsObject(), "id") == NormalGachaAlphaPolicy.SingleDrawButtonId.ToString(CultureInfo.InvariantCulture))!.AsObject(), "is_playable"));
        Assert.Equal(expectedTen, RequiredString(Assert.Single(buttons, button =>
            RequiredString(button!.AsObject(), "id") == NormalGachaAlphaPolicy.TenDrawButtonId.ToString(CultureInfo.InvariantCulture))!.AsObject(), "is_playable"));
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PublishedNormalGachaFactory(
        long initialFreeCoin,
        bool enableBattleStart = false,
        RuntimeTier runtimeTier = RuntimeTier.Diagnostic,
        string? configuredRevision = null) :
        WebApplicationFactory<Program>
    {
        public PublishedNormalGachaTestStore Store { get; private set; } = null!;

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", runtimeTier.ToString());
            builder.UseSetting("Storage:Provider", "InMemory");
            // This fixture isolates publication and protocol; its tiny resource snapshot
            // cannot establish native combat closure for the PublicBeta runtime tier.
            builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("LostFlag:ResourceServer", "http://127.0.0.1:8080/resources");

            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "true");
            builder.UseSetting(
                "Gacha:PublishedAlphaRevision",
                configuredRevision ?? GachaOptions.AlphaRevision);
            if (enableBattleStart)
            {
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting(
                    "Quest:PublishedStageIds:0",
                    QuestOptions.FirstNormalStageId.ToString(CultureInfo.InvariantCulture));
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            }

            builder.ConfigureServices(services =>
            {
                // This protocol fixture does not exercise registration gifts.
                // Avoid the baseline identity/present-box constructor cycle.

                services.RemoveAll<INormalGachaAlphaStore>();
                services.RemoveAll<IPlayerAssetReader>();
                services.RemoveAll<IPlayerEquipmentReader>();
                services.RemoveAll<IPlayerEquipmentLockStore>();
                services.RemoveAll<IPlayerEquipmentSaleStore>();
                services.AddSingleton(serviceProvider =>
                {
                    Store = new PublishedNormalGachaTestStore(
                        serviceProvider.GetRequiredService<AlphaPlayableUnitCatalog>(),
                        initialFreeCoin,
                        serviceProvider.GetRequiredService<IInMemoryPlayerSessionGate>());
                    return Store;
                });
                services.AddSingleton<INormalGachaAlphaStore>(
                    serviceProvider => serviceProvider.GetRequiredService<PublishedNormalGachaTestStore>());
                services.AddSingleton<IPlayerAssetReader>(
                    serviceProvider => serviceProvider.GetRequiredService<PublishedNormalGachaTestStore>());
                services.AddSingleton<IPlayerEquipmentReader>(
                    serviceProvider => serviceProvider.GetRequiredService<PublishedNormalGachaTestStore>());
                services.AddSingleton<IPlayerEquipmentLockStore>(
                    serviceProvider => serviceProvider.GetRequiredService<PublishedNormalGachaTestStore>());
                services.AddSingleton<IPlayerEquipmentSaleStore>(
                    serviceProvider => serviceProvider.GetRequiredService<PublishedNormalGachaTestStore>());
            });
        }
    }

    private sealed class PublishedNormalGachaTestStore(
        AlphaPlayableUnitCatalog catalog,
        long initialFreeCoin,
        IInMemoryPlayerSessionGate sessionGate) :
        INormalGachaAlphaStore,
        IPlayerAssetReader,
        IPlayerEquipmentLockStore,
        IPlayerEquipmentSaleStore
    {
        private readonly HashSet<int> ownedUnitIds = [101, 201];
        private readonly Dictionary<long, List<PlayerEquipmentRecord>> equipmentsByUser = [];
        private int nextEquipmentAuthId = 1000;
        private PlayerAssetBalances assets = new(0, 0, initialFreeCoin, []);
        private NormalGachaAlphaSettlement? storedSettlement;
        private string? storedFingerprint;
        private string? storedResponse;
        private DateTimeOffset replayUntilUtc;
        private readonly Dictionary<string, StoredOperation> operations =
            new(StringComparer.Ordinal);
        private readonly Dictionary<(long UserId, string OperationId), StoredEquipmentLockOperation>
            equipmentLockOperations = [];
        private readonly Dictionary<(long UserId, string OperationId), StoredEquipmentSaleOperation>
            equipmentSaleOperations = [];
        private readonly Dictionary<(long UserId, string Fingerprint), StoredTransportSale>
            transportSales = [];

        public string ProviderName => "Postgres";

        public int CompletedSettlementCount { get; private set; }

        public NormalGachaAlphaSettlement? LastSettlement => storedSettlement;

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<PlayerAssetBalances> GetAssetsAsync(
            long userId,
            CancellationToken cancellationToken) => Task.FromResult(assets);

        // 成长素材只能靠掉落/兑换拿到，测试里没有那条链路。这里走的仍然是正常的
        // ApplyMutations 正 delta，不是直接改余额，所以白名单校验依然生效。
        public void SeedGrowthEquipment(int equipmentId, long num) =>
            assets = PlayerAssetPolicy.ApplyMutations(
                assets,
                [
                    new PlayerAssetMutation(
                        PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                        equipmentId,
                        num)
                ]);

        public Task<IReadOnlyList<PlayerEquipmentRecord>> GetEquipmentsAsync(
            long userId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<PlayerEquipmentRecord>>(
                equipmentsByUser.TryGetValue(userId, out var equipments)
                    ? equipments.ToArray()
                    : []);

        public Task<PlayerEquipmentLockResult> SetLockAsync(
            PlayerEquipmentLockCommand command,
            CancellationToken cancellationToken)
        {
            PlayerEquipmentLockPolicy.Validate(command);
            return sessionGate.ExecuteAuthorizedAsync(
                command.UserId,
                command.AccessToken,
                command.SessionId,
                command.DeviceUuid,
                _ => SetLockAuthorized(command),
                () => new PlayerEquipmentLockResult(
                    PlayerEquipmentLockStatus.Unauthorized,
                    null,
                    null),
                cancellationToken);
        }

        public Task<PlayerEquipmentSaleResult> SellAsync(
            PlayerEquipmentSaleCommand command,
            CancellationToken cancellationToken)
        {
            PlayerEquipmentSalePolicy.Validate(command);
            return sessionGate.ExecuteAuthorizedAsync(
                command.UserId,
                command.AccessToken,
                command.SessionId,
                command.DeviceUuid,
                _ => SellAuthorized(command),
                () => new PlayerEquipmentSaleResult(
                    PlayerEquipmentSaleStatus.Unauthorized,
                    null,
                    null),
                cancellationToken);
        }

        public Task<NormalGachaAlphaSettlementResult> SettleAsync(
            NormalGachaAlphaSettleCommand command,
            CancellationToken cancellationToken)
        {
            NormalGachaAlphaPolicy.ValidateCommand(command);
            if (command.OperationId is not null &&
                operations.TryGetValue(command.OperationId, out var operation))
            {
                if (!string.Equals(
                        operation.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal))
                {
                    return Task.FromResult(new NormalGachaAlphaSettlementResult(
                        NormalGachaAlphaSettlementStatus.Conflict,
                        null,
                        null));
                }

                return Task.FromResult(operation.Result.Status switch
                {
                    NormalGachaAlphaSettlementStatus.Completed => operation.Result with
                    {
                        Status = NormalGachaAlphaSettlementStatus.Replayed
                    },
                    NormalGachaAlphaSettlementStatus.InsufficientBalance => operation.Result,
                    _ => throw new InvalidOperationException(
                        "The in-memory Normal Alpha operation has an invalid state.")
                });
            }

            if (storedSettlement is not null &&
                command.OperationId is null &&
                string.Equals(storedFingerprint, command.RequestFingerprint, StringComparison.Ordinal) &&
                command.RequestedAtUtc <= replayUntilUtc)
            {
                return Task.FromResult(new NormalGachaAlphaSettlementResult(
                    NormalGachaAlphaSettlementStatus.Replayed,
                    storedSettlement,
                    storedResponse));
            }

            var button = NormalGachaAlphaPolicy.GetButton(command.ButtonId);
            var drawPrizes = NormalGachaAlphaPolicy.ResolveDrawPrizes(command);
            if (assets.FreeCoin < button.FreePreciousCoinCost)
            {
                var insufficient = new NormalGachaAlphaSettlementResult(
                    NormalGachaAlphaSettlementStatus.InsufficientBalance,
                    null,
                    command.OperationId is null
                        ? null
                        : NormalGachaAlphaPolicy.BuildInsufficientBalanceFailureResponse());
                StoreOperation(command, insufficient);
                return Task.FromResult(insufficient);
            }

            var acquisitions = drawPrizes.Select((prize, index) =>
            {
                if (prize.PrizeKind == NormalGachaAlphaPrizeKind.Equipment)
                {
                    if (!equipmentsByUser.TryGetValue(command.UserId, out var equipments))
                    {
                        equipments = [];
                        equipmentsByUser[command.UserId] = equipments;
                    }

                    var equipment = new PlayerEquipmentRecord(
                        AuthId: nextEquipmentAuthId++,
                        EquipmentId: prize.EquipmentId,
                        Status: 0,
                        Level: 1,
                        Exp: 0,
                        ExtendedCount: 0,
                        GotAtUtc: command.RequestedAtUtc);
                    equipments.Add(equipment);
                    return NormalGachaAlphaPolicy.Equipment(index, prize, equipment);
                }

                Assert.True(catalog.TryGetUnit(prize.UnitId, out var unit));
                return ownedUnitIds.Add(prize.UnitId)
                    ? NormalGachaAlphaPolicy.NewUnit(index, prize, unit!)
                    : NormalGachaAlphaPolicy.DuplicateSegment(index, prize, unit!);
            }).ToArray();
            var before = assets;
            assets = PlayerAssetPolicy.ApplyMutations(
                before,
                NormalGachaAlphaPolicy.BuildAssetMutations(button, acquisitions));
            storedSettlement = new NormalGachaAlphaSettlement(
                command.UserId,
                NormalGachaAlphaPolicy.PoolId,
                command.PoolRevision,
                command.ButtonId,
                button.FreePreciousCoinCost,
                command.RequestedAtUtc,
                before,
                assets,
                acquisitions);
            storedResponse = command.ResponseFactory(storedSettlement);
            storedFingerprint = command.RequestFingerprint;
            replayUntilUtc = command.RequestedAtUtc + NormalGachaAlphaPolicy.ReplayWindow;
            CompletedSettlementCount++;
            var completed = new NormalGachaAlphaSettlementResult(
                NormalGachaAlphaSettlementStatus.Completed,
                storedSettlement,
                storedResponse);
            StoreOperation(command, completed);
            return Task.FromResult(completed);
        }

        private void StoreOperation(
            NormalGachaAlphaSettleCommand command,
            NormalGachaAlphaSettlementResult result)
        {
            if (command.OperationId is not null)
            {
                operations.Add(command.OperationId, new StoredOperation(
                    command.RequestFingerprint,
                    result));
            }
        }

        private PlayerEquipmentLockResult SetLockAuthorized(PlayerEquipmentLockCommand command)
        {
            var operationKey = command.OperationId is null
                ? ((long UserId, string OperationId)?)null
                : (command.UserId, command.OperationId);
            if (operationKey is { } key &&
                equipmentLockOperations.TryGetValue(key, out var operation))
            {
                return string.Equals(
                    operation.RequestFingerprint,
                    command.RequestFingerprint,
                    StringComparison.Ordinal)
                        ? operation.Result.Status switch
                        {
                            PlayerEquipmentLockStatus.Completed => operation.Result with
                            {
                                Status = PlayerEquipmentLockStatus.Replayed,
                                Equipment = null
                            },
                            PlayerEquipmentLockStatus.NotOwned => operation.Result,
                            _ => throw new InvalidOperationException(
                                "The in-memory equipment-lock operation has an invalid state.")
                        }
                        : new PlayerEquipmentLockResult(
                            PlayerEquipmentLockStatus.Conflict,
                            null,
                            null);
            }

            if (!equipmentsByUser.TryGetValue(command.UserId, out var equipments))
            {
                return StoreEquipmentLockOperation(
                    operationKey,
                    command,
                    new PlayerEquipmentLockResult(
                        PlayerEquipmentLockStatus.NotOwned,
                        null,
                        command.OperationId is null
                            ? null
                            : PlayerEquipmentLockPolicy.BuildNotOwnedFailureResponse()));
            }

            var index = equipments.FindIndex(equipment => equipment.AuthId == command.AuthId);
            if (index < 0)
            {
                return StoreEquipmentLockOperation(
                    operationKey,
                    command,
                    new PlayerEquipmentLockResult(
                        PlayerEquipmentLockStatus.NotOwned,
                        null,
                        command.OperationId is null
                            ? null
                            : PlayerEquipmentLockPolicy.BuildNotOwnedFailureResponse()));
            }

            var updated = equipments[index] with
            {
                Status = PlayerEquipmentLockPolicy.ToStatus(command.IsLocked)
            };
            equipments[index] = updated;
            var completed = new PlayerEquipmentLockResult(
                PlayerEquipmentLockStatus.Completed,
                updated,
                command.ResponseFactory(updated));
            return StoreEquipmentLockOperation(operationKey, command, completed);
        }

        private PlayerEquipmentSaleResult SellAuthorized(PlayerEquipmentSaleCommand command)
        {
            var operationKey = command.OperationId is null
                ? ((long UserId, string OperationId)?)null
                : (command.UserId, command.OperationId);
            if (operationKey is { } key &&
                equipmentSaleOperations.TryGetValue(key, out var operation))
            {
                return string.Equals(
                    operation.RequestFingerprint,
                    command.RequestFingerprint,
                    StringComparison.Ordinal)
                        ? operation.Result.Status == PlayerEquipmentSaleStatus.Completed
                            ? operation.Result with
                            {
                                Status = PlayerEquipmentSaleStatus.Replayed,
                                Settlement = null
                            }
                            : operation.Result
                        : new PlayerEquipmentSaleResult(
                            PlayerEquipmentSaleStatus.Conflict,
                            null,
                            null);
            }

            var transportKey = (command.UserId, command.RequestFingerprint);
            if (command.OperationId is null &&
                transportSales.TryGetValue(transportKey, out var transport) &&
                command.RequestedAtUtc <= transport.ReplayUntilUtc)
            {
                return new PlayerEquipmentSaleResult(
                    PlayerEquipmentSaleStatus.Replayed,
                    null,
                    transport.ResponseJson);
            }

            if (!equipmentsByUser.TryGetValue(command.UserId, out var equipments))
            {
                // 纯成长素材出售不需要任何装备实例，所以「这个玩家一件装备都没有」
                // 只有在真的勾了装备时才等于 NotOwned。生产实现查表拿到空集合后靠
                // selected.Count != AuthIds.Count 自然覆盖这两种情况，字典缺 key 是
                // 内存实现独有的形状，得在这里补齐。
                if (command.AuthIds.Count > 0)
                {
                    return StoreEquipmentSaleOperation(
                        operationKey,
                        command,
                        SaleFailure(PlayerEquipmentSaleStatus.NotOwned));
                }

                equipments = [];
                equipmentsByUser[command.UserId] = equipments;
            }

            var selected = equipments
                .Where(equipment => command.AuthIds.Contains(equipment.AuthId))
                .OrderBy(equipment => equipment.AuthId)
                .ToArray();
            if (selected.Length != command.AuthIds.Count)
            {
                return StoreEquipmentSaleOperation(
                    operationKey,
                    command,
                    SaleFailure(PlayerEquipmentSaleStatus.NotOwned));
            }

            if (selected.Any(equipment =>
                    equipment.Status == PlayerEquipmentLockPolicy.LockedStatus))
            {
                return StoreEquipmentSaleOperation(
                    operationKey,
                    command,
                    SaleFailure(PlayerEquipmentSaleStatus.Locked));
            }

            if (selected.Any(equipment => !PlayerEquipmentSalePolicy.IsSaleableState(equipment)))
            {
                return StoreEquipmentSaleOperation(
                    operationKey,
                    command,
                    SaleFailure(PlayerEquipmentSaleStatus.UnsupportedState));
            }

            var prices = selected
                .Select(equipment => command.PriceResolver(equipment.EquipmentId))
                .ToArray();
            if (prices.Any(price => price is null ||
                    !PlayerEquipmentSalePolicy.IsSupported(price)))
            {
                return StoreEquipmentSaleOperation(
                    operationKey,
                    command,
                    SaleFailure(PlayerEquipmentSaleStatus.UnsupportedEquipment));
            }

            // 成长素材（万华镜 / 写镜）没有实例 ID，按数量从资产余额里扣。
            var growthPrices = command.GrowthEquipments
                .Select(item => command.PriceResolver(item.EquipmentId))
                .ToArray();
            if (growthPrices.Any(price => price is null ||
                    !PlayerEquipmentSalePolicy.IsSupportedGrowth(price)))
            {
                return StoreEquipmentSaleOperation(
                    operationKey,
                    command,
                    SaleFailure(PlayerEquipmentSaleStatus.UnsupportedGrowthEquipment));
            }

            if (command.GrowthEquipments.Any(requested =>
                    (assets.GrowthEquipments.SingleOrDefault(balance =>
                        balance.EquipmentId == requested.EquipmentId)?.Amount ?? 0) <
                    requested.Num))
            {
                return StoreEquipmentSaleOperation(
                    operationKey,
                    command,
                    SaleFailure(PlayerEquipmentSaleStatus.InsufficientGrowthEquipment));
            }

            var growthLines = command.GrowthEquipments
                .Zip(growthPrices, (requested, price) =>
                {
                    var beforeNum = assets.GrowthEquipments
                        .Single(balance => balance.EquipmentId == requested.EquipmentId)
                        .Amount;
                    return new PlayerEquipmentSaleGrowthLine(
                        requested.EquipmentId,
                        beforeNum,
                        requested.Num,
                        beforeNum - requested.Num,
                        (long)price!.SaleOrdinaryCoin * requested.Num);
                })
                .ToArray();
            var totalCoin = prices.Sum(price => (long)price!.SaleOrdinaryCoin) +
                growthLines.Sum(line => line.OrdinaryCoin);
            var before = assets;
            var mutations = new List<PlayerAssetMutation>(growthLines.Length + 1)
            {
                new(1101, 0, totalCoin)
            };
            mutations.AddRange(growthLines.Select(line => new PlayerAssetMutation(
                PlayerAssetPolicy.GrowthEquipmentAssortmentType,
                line.EquipmentId,
                -line.SoldNum)));
            assets = PlayerAssetPolicy.ApplyMutations(before, mutations);
            equipments.RemoveAll(equipment => command.AuthIds.Contains(equipment.AuthId));
            var settlement = new PlayerEquipmentSaleSettlement(
                Guid.NewGuid(),
                command.UserId,
                selected,
                equipments.ToArray(),
                totalCoin,
                before,
                assets,
                command.RequestedAtUtc)
            {
                SoldGrowthEquipments = growthLines,
                RemainingGrowthEquipments = assets.GrowthEquipments
                    .OrderBy(balance => balance.EquipmentId)
                    .Select(balance => new PlayerGrowthEquipmentRecord(
                        (int)balance.EquipmentId,
                        balance.Amount))
                    .ToArray()
            };
            var responseJson = command.ResponseFactory(settlement);
            var completed = new PlayerEquipmentSaleResult(
                PlayerEquipmentSaleStatus.Completed,
                settlement,
                responseJson);
            if (command.OperationId is null)
            {
                transportSales[transportKey] = new StoredTransportSale(
                    command.RequestedAtUtc + PlayerEquipmentSalePolicy.TransportReplayWindow,
                    responseJson);
            }

            return StoreEquipmentSaleOperation(operationKey, command, completed);
        }

        private static PlayerEquipmentSaleResult SaleFailure(PlayerEquipmentSaleStatus status) =>
            new(status, null, PlayerEquipmentSalePolicy.BuildFailureResponse(status));

        private PlayerEquipmentSaleResult StoreEquipmentSaleOperation(
            (long UserId, string OperationId)? operationKey,
            PlayerEquipmentSaleCommand command,
            PlayerEquipmentSaleResult result)
        {
            if (operationKey is { } key)
            {
                equipmentSaleOperations.Add(
                    key,
                    new StoredEquipmentSaleOperation(command.RequestFingerprint, result));
            }

            return result;
        }

        private PlayerEquipmentLockResult StoreEquipmentLockOperation(
            (long UserId, string OperationId)? operationKey,
            PlayerEquipmentLockCommand command,
            PlayerEquipmentLockResult result)
        {
            if (operationKey is { } key)
            {
                equipmentLockOperations.Add(
                    key,
                    new StoredEquipmentLockOperation(command.RequestFingerprint, result));
            }

            return result;
        }

        private sealed record StoredOperation(
            string RequestFingerprint,
            NormalGachaAlphaSettlementResult Result);

        private sealed record StoredEquipmentLockOperation(
            string RequestFingerprint,
            PlayerEquipmentLockResult Result);

        private sealed record StoredEquipmentSaleOperation(
            string RequestFingerprint,
            PlayerEquipmentSaleResult Result);

        private sealed record StoredTransportSale(
            DateTimeOffset ReplayUntilUtc,
            string ResponseJson);
    }
}
