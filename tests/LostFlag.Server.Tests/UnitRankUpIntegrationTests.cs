using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitRankUpIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly LostFlagFactory factory;

    public UnitRankUpIntegrationTests(LostFlagFactory factory)
    {
        this.factory = factory;
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RankUpConsumesExclusiveSoulFirstThenCommonAndReplaysExactly(string prefix)
    {
        using var enabledFactory = CreateEnabledFactory(
            new Material(2000201, 25),
            new Material(2000001, 25));
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        const string operationId = "rank-up-minagi-r2";

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/rank_up",
            session.CryptoKey,
            BuildRequest(201, 2),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var ciphertext = completed.Envelope["body"]!.GetValue<string>();
        var body = protocol.DecryptResponseBody(completed, session.CryptoKey);
        Assert.Equal(
            new[] { "before_user_unit", "user_unit", "before_user_items", "user_items", "opened_event_ids" },
            body.Select(property => property.Key));
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        Assert.Equal("1", body["before_user_unit"]!["unit_rank"]!.GetValue<string>());
        Assert.Equal("2", body["user_unit"]!["unit_rank"]!.GetValue<string>());
        AssertItem(body["before_user_items"]!.AsArray(), 2000201, 25);
        AssertItem(body["before_user_items"]!.AsArray(), 2000001, 25);
        AssertItem(body["user_items"]!.AsArray(), 2000201, 0);
        AssertItem(body["user_items"]!.AsArray(), 2000001, 0);

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/rank_up",
            session.CryptoKey,
            BuildRequest(201, 2, session, includeIdentity: true, stringify: true),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(ciphertext, replay.Envelope["body"]!.GetValue<string>());
        Assert.Equal(
            body.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var player = await enabledFactory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None);
        Assert.Equal(2, Assert.Single(player!.Units, unit => unit.UnitId == 201).UnitRank);
        var debits = (await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitRankUpProgressionPolicy.Operation)
            .OrderBy(entry => entry.AssetId)
            .ToArray();
        Assert.Equal(2, debits.Length);
        Assert.All(debits, entry => Assert.Equal(-25, entry.Delta));
    }

    [Fact]
    public async Task FourExplicitOperationsReachRankFiveAndOldOperationStillReplays()
    {
        using var enabledFactory = CreateEnabledFactory(new Material(2000201, 1250));
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        JsonObject? firstBody = null;

        for (var targetRank = 2; targetRank <= 5; targetRank++)
        {
            var response = await protocol.PostEncryptedAsync(
                "/api/unit/rank_up",
                session.CryptoKey,
                BuildRequest(201, targetRank),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: $"rank-up-stage-{targetRank}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.Equal((targetRank - 1).ToString(CultureInfo.InvariantCulture),
                body["before_user_unit"]!["unit_rank"]!.GetValue<string>());
            Assert.Equal(targetRank.ToString(CultureInfo.InvariantCulture),
                body["user_unit"]!["unit_rank"]!.GetValue<string>());
            firstBody ??= body;
        }

        var delayedReplay = await protocol.PostEncryptedAsync(
            "/api/unit/rank_up",
            session.CryptoKey,
            BuildRequest(201, 2),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "rank-up-stage-2");
        Assert.Equal(HttpStatusCode.OK, delayedReplay.StatusCode);
        Assert.Equal(
            firstBody!.ToJsonString(),
            protocol.DecryptResponseBody(delayedReplay, session.CryptoKey).ToJsonString());

        var conflict = await protocol.PostEncryptedAsync(
            "/api/unit/rank_up",
            session.CryptoKey,
            BuildRequest(101, 2),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "rank-up-stage-2");
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal("unit_rank_up_operation_conflict",
            conflict.Envelope["error"]!["code"]!.GetValue<string>());

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var player = await enabledFactory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None);
        Assert.Equal(5, Assert.Single(player!.Units, unit => unit.UnitId == 201).UnitRank);
        var assets = await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
            .GetAssetsAsync(userId, CancellationToken.None);
        AssertItemBalance(assets, 2000201, 0);
    }

    [Fact]
    public async Task InsufficientCombinedMaterialsRollBackUnitAndLedger()
    {
        using var enabledFactory = CreateEnabledFactory(
            new Material(2000201, 20),
            new Material(2000001, 29));
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var response = await protocol.PostEncryptedAsync(
            "/api0000/unit/rank_up",
            session.CryptoKey,
            BuildRequest(201, 2),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("insufficient_rank_up_materials",
            response.Envelope["error"]!["code"]!.GetValue<string>());
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var player = await enabledFactory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None);
        Assert.Equal(1, Assert.Single(player!.Units, unit => unit.UnitId == 201).UnitRank);
        Assert.DoesNotContain(
            await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == UnitRankUpProgressionPolicy.Operation);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CompleteUnitProgressionProjectsRankAndPromotionSettingsTogether(string prefix)
    {
        using var progressionFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnableDecryptedRequestCapture", "false");
                builder.UseSetting("Unit:EnableSkillLevelUp", "true");
                builder.UseSetting("Unit:EnableExpItemUse", "true");
                builder.UseSetting("Unit:EnableRankUpCapture", "false");
                builder.UseSetting("Unit:EnableRankUpCaptureUiProjection", "false");
                builder.UseSetting("Unit:EnableRankUp", "true");
                builder.UseSetting("Unit:EnablePromotionCapture", "false");
                builder.UseSetting("Unit:EnablePromotion", "true");
            });
        using var client = progressionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var preload = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var settings = protocol.DecryptResponseBody(preload, session.CryptoKey)["game_settings"]!
            .AsArray();
        var unitSettings = settings
            .Where(node =>
                node!["key_category"]!.GetValue<string>() is
                    "unit_segment_item_id" or "unit_rankup_item_num" or
                    "promotion_unlock_episode_id" or "unit_view_change_level")
            .Select(node => node!.ToJsonString())
            .ToArray();
        Assert.Equal(
            new[]
            {
                "{\"id\":\"4001\",\"key_category\":\"unit_segment_item_id\",\"key_id\":\"0\",\"value\":\"2000001\"}",
                "{\"id\":\"4002\",\"key_category\":\"unit_rankup_item_num\",\"key_id\":\"1\",\"value\":\"50\"}",
                "{\"id\":\"4003\",\"key_category\":\"unit_rankup_item_num\",\"key_id\":\"2\",\"value\":\"300\"}",
                "{\"id\":\"4004\",\"key_category\":\"unit_rankup_item_num\",\"key_id\":\"3\",\"value\":\"400\"}",
                "{\"id\":\"4005\",\"key_category\":\"unit_rankup_item_num\",\"key_id\":\"4\",\"value\":\"500\"}",
                "{\"id\":\"1\",\"key_category\":\"promotion_unlock_episode_id\",\"key_id\":\"0\",\"value\":\"10010001\"}",
                "{\"id\":\"4006\",\"key_category\":\"unit_view_change_level\",\"key_id\":\"5\",\"value\":\"1\"}"
            },
            unitSettings);
    }

    /// <summary>
    /// The awakening window asks for <c>current + 1</c>, so a unit already at the
    /// top rank sends 6. That reached
    /// <see cref="UnitRankUpProgressionPolicy.Validate"/>, which throws
    /// <see cref="ArgumentException"/> rather than <see cref="ProtocolException"/>,
    /// and the route answered HTTP 500 with an empty body.
    /// </summary>
    [Theory]
    [InlineData("/api/unit/rank_up")]
    [InlineData("/api/unit/exchange_rank_up_material")]
    public async Task MaxedUnitRefusesTheNextRankWithTheCapErrorInsteadOfCrashing(string route)
    {
        using var enabledFactory = CreateEnabledFactory(new Material(2000201, 1250));
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        for (var targetRank = 2; targetRank <= 5; targetRank++)
        {
            Assert.Equal(
                HttpStatusCode.OK,
                (await protocol.PostEncryptedAsync(
                    "/api/unit/rank_up",
                    session.CryptoKey,
                    BuildRequest(201, targetRank),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: $"cap-stage-{targetRank}")).StatusCode);
        }

        var response = await protocol.PostEncryptedAsync(
            route,
            session.CryptoKey,
            route.EndsWith("exchange_rank_up_material", StringComparison.Ordinal)
                ? BuildExchangeRequest(201, 6, 1)
                : BuildRequest(201, 6),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "cap-overflow");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_rank_up_cap_reached",
            response.Envelope["error"]!["code"]!.GetValue<string>());
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var player = await enabledFactory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None);
        Assert.Equal(5, Assert.Single(player!.Units, unit => unit.UnitId == 201).UnitRank);
    }

    [Theory]
    [InlineData("/api/unit/rank_up", 201, 0, "invalid_unit_rank_up_body")]
    [InlineData("/api/unit/rank_up", 201, 99, "invalid_unit_rank_up_body")]
    [InlineData("/api/unit/rank_up", 0, 2, "invalid_unit_rank_up_body")]
    [InlineData("/api/unit/exchange_rank_up_material", 201, 1, "invalid_unit_exchange_rank_up_material_body")]
    [InlineData("/api/unit/exchange_rank_up_material", 201, 99, "invalid_unit_exchange_rank_up_material_body")]
    [InlineData("/api/unit/exchange_rank_up_material", -5, 2, "invalid_unit_exchange_rank_up_material_body")]
    public async Task OutOfRangeAwakeningRequestsAreRefusedWithoutTouchingTheUnit(
        string route,
        int unitId,
        int rank,
        string expectedErrorCode)
    {
        using var enabledFactory = CreateEnabledFactory(new Material(2000201, 1250));
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            route,
            session.CryptoKey,
            route.EndsWith("exchange_rank_up_material", StringComparison.Ordinal)
                ? BuildExchangeRequest(unitId, rank, 1)
                : BuildRequest(unitId, rank),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            expectedErrorCode,
            response.Envelope["error"]!["code"]!.GetValue<string>());
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var player = await enabledFactory.Services.GetRequiredService<IPlayerStore>()
            .GetByUserIdAsync(userId, CancellationToken.None);
        Assert.Equal(1, Assert.Single(player!.Units, unit => unit.UnitId == 201).UnitRank);
        Assert.DoesNotContain(
            await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == UnitRankUpProgressionPolicy.Operation);
    }

    private WebApplicationFactory<Program> CreateEnabledFactory(params Material[] materials) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnableRankUp", "true");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<InMemoryBattleSettlementStore>();
                        services.RemoveAll<IBattleSettlementStore>();
                        services.AddSingleton<InMemoryBattleSettlementStore>(
                            provider => new InMemoryBattleSettlementStore(
                                provider.GetRequiredService<IInMemoryPlayerSessionGate>(),
                                _ => new PlayerAssetBalances(
                                    0,
                                    0,
                                    0,
                                    materials.Select(material =>
                                        new PlayerAssetItemBalance(material.ItemId, material.Amount)).ToArray())));
                        services.AddSingleton<IBattleSettlementStore>(
                            provider => provider.GetRequiredService<InMemoryBattleSettlementStore>());
                    });
            });

    private static JsonObject BuildRequest(
        int unitId,
        int rank,
        SessionCredentials? session = null,
        bool includeIdentity = false,
        bool stringify = false)
    {
        var body = new JsonObject
        {
            ["unit_id"] = stringify ? unitId.ToString(CultureInfo.InvariantCulture) : unitId,
            ["rank"] = stringify ? rank.ToString(CultureInfo.InvariantCulture) : rank
        };
        if (includeIdentity)
        {
            ArgumentNullException.ThrowIfNull(session);
            body["user_id"] = session.UserId;
            body["uuid"] = session.DeviceUuid;
        }

        return body;
    }

    /// <summary>
    /// The exchange route names the unit <c>character_id</c> and carries a shard
    /// count, so it cannot reuse <see cref="BuildRequest"/>'s shape.
    /// </summary>
    private static JsonObject BuildExchangeRequest(int unitId, int rank, int exchangeCount) =>
        new()
        {
            ["character_id"] = unitId,
            ["rank"] = rank,
            ["exchange_num"] = exchangeCount
        };

    private static void AssertItem(JsonArray items, int itemId, long amount)
    {
        var item = Assert.Single(items,
            node => node!["item_id"]!.GetValue<string>() == itemId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(amount.ToString(CultureInfo.InvariantCulture), item!["item_num"]!.GetValue<string>());
    }

    private static void AssertItemBalance(PlayerAssetBalances assets, int itemId, long amount) =>
        Assert.Equal(amount,
            assets.Items.SingleOrDefault(item => item.ItemId == itemId)?.Amount ?? 0);

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"unit-rank-up-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!["access_token"]!.GetValue<string>();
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
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!["session_id"]!.GetValue<string>(),
            uuid);
    }

    private sealed record Material(long ItemId, long Amount);

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
