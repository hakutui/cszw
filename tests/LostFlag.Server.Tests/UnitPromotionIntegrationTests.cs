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

public sealed class UnitPromotionIntegrationTests : IClassFixture<LostFlagFactory>
{
    private static readonly PromotionMaterial[] ExactMaterials =
    [
        new(4000201, 1),
        new(4000301, 1),
        new(4000601, 2)
    ];

    private readonly LostFlagFactory factory;

    public UnitPromotionIntegrationTests(LostFlagFactory factory)
    {
        this.factory = factory;
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EnabledExactPromotionSucceedsOnceReplaysByteForByteAndProjectsEverywhere(
        string prefix)
    {
        using var enabledFactory = CreateEnabledFactory(ExactMaterials);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var before = await ReadHomeAsync(protocol, prefix, session);
        AssertPromotionLevel(before["user_units"]!.AsArray(), "0");

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var completedCiphertext = completed.Envelope["body"]!.GetValue<string>();
        var completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
        Assert.Equal(
            new[]
            {
                "before_user_unit",
                "user_unit",
                "user_units",
                "before_user_items",
                "user_items"
            },
            completedBody.Select(entry => entry.Key).Where(key => key != "opened_event_ids"));
        AssertPromotionLevel(completedBody["before_user_unit"]!.AsObject(), "0");
        AssertPromotionLevel(completedBody["user_unit"]!.AsObject(), "1");
        AssertPromotionLevel(completedBody["user_units"]!.AsArray(), "1");
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterUnitRank.ToString(CultureInfo.InvariantCulture),
            completedBody["before_user_unit"]!["unit_rank"]!.GetValue<string>());
        Assert.Equal(
            CompatibilityPlayerDefaults.StarterUnitRank.ToString(CultureInfo.InvariantCulture),
            completedBody["user_unit"]!["unit_rank"]!.GetValue<string>());
        AssertPromotionItems(completedBody["before_user_items"]!.AsArray(), ExactMaterials);
        AssertPromotionItems(
            completedBody["user_items"]!.AsArray(),
            ExactMaterials.Select(material => material with { Amount = 0 }).ToArray());

        var preload = await ReadPreloadAsync(protocol, prefix, session);
        var home = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal(
            preload["user_units"]!.ToJsonString(),
            home["user_units"]!.ToJsonString());
        AssertPromotionLevel(preload["user_units"]!.AsArray(), "1");
        AssertPromotionLevel(home["user_units"]!.AsArray(), "1");

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(
                session,
                includeBodyIdentity: true,
                stringifyUnitId: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(completedCiphertext, replay.Envelope["body"]!.GetValue<string>());
        Assert.Equal(
            completedBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var playerStore = enabledFactory.Services.GetRequiredService<IPlayerStore>();
        var persistedPlayer = await playerStore.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.NotNull(persistedPlayer);
        Assert.Equal(
            1,
            Assert.Single(persistedPlayer!.Units, unit => unit.UnitId == 201).PromotionLevel);

        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var debits = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation)
            .ToArray();
        Assert.Equal(ExactMaterials.Length, debits.Length);
        foreach (var material in ExactMaterials)
        {
            var debit = Assert.Single(debits, entry => entry.AssetId == material.ItemId);
            Assert.Equal(-material.Amount, debit.Delta);
            Assert.Equal(2201, debit.AssortmentType);
        }
    }

    [Fact]
    public async Task ExplicitOperationsSupportConsecutiveStagesAndRejectCrossUnitReuse()
    {
        var secondStageMaterials = new[]
        {
            new PromotionMaterial(4000101, 3),
            new PromotionMaterial(4000301, 3),
            new PromotionMaterial(4000601, 5)
        };
        var initialMaterials = ExactMaterials
            .Concat(secondStageMaterials)
            .GroupBy(material => material.ItemId)
            .Select(group => new PromotionMaterial(group.Key, group.Sum(item => item.Amount)))
            .ToArray();
        using var enabledFactory = CreateEnabledFactory(initialMaterials);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        const string firstOperationId = "promotion-stage-one";
        const string secondOperationId = "promotion-stage-two";

        var first = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: firstOperationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        AssertPromotionLevel(firstBody["before_user_unit"]!.AsObject(), "0");
        AssertPromotionLevel(firstBody["user_unit"]!.AsObject(), "1");

        var second = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: secondOperationId);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondBody = protocol.DecryptResponseBody(second, session.CryptoKey);
        AssertPromotionLevel(secondBody["before_user_unit"]!.AsObject(), "1");
        AssertPromotionLevel(secondBody["user_unit"]!.AsObject(), "2");

        var delayedFirstReplay = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: firstOperationId);
        Assert.Equal(HttpStatusCode.OK, delayedFirstReplay.StatusCode);
        var delayedBody = protocol.DecryptResponseBody(delayedFirstReplay, session.CryptoKey);
        AssertPromotionLevel(delayedBody["user_units"]!.AsArray(), "2");
        Assert.Equal(delayedBody["user_unit"]!.ToJsonString(), delayedBody["user_units"]![0]!.ToJsonString());
        AssertPromotionItems(delayedBody["user_items"]!.AsArray(),
            ExactMaterials.Select(material => material with { Amount = 0 }).ToArray());
        // Before state remains frozen; native cache fields reflect current state.
        Assert.Equal(firstBody["before_user_unit"]!.ToJsonString(), delayedBody["before_user_unit"]!.ToJsonString());
        Assert.Equal(firstBody["before_user_items"]!.ToJsonString(), delayedBody["before_user_items"]!.ToJsonString());
        delayedBody["user_unit"] = firstBody["user_unit"]!.DeepClone();
        delayedBody["user_units"] = firstBody["user_units"]!.DeepClone();
        delayedBody["user_items"] = firstBody["user_items"]!.DeepClone();
        Assert.Equal(
            firstBody.ToJsonString(),
            delayedBody.ToJsonString());

        var conflict = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(unitId: 101),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: firstOperationId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "unit_promotion_operation_conflict",
            conflict.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var playerStore = enabledFactory.Services.GetRequiredService<IPlayerStore>();
        var persistedPlayer = await playerStore.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.NotNull(persistedPlayer);
        Assert.Equal(
            2,
            Assert.Single(persistedPlayer!.Units, unit => unit.UnitId == 201).PromotionLevel);

        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var debits = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation)
            .ToArray();
        Assert.Equal(6, debits.Length);
        Assert.Equal(
            3,
            debits.Count(entry => entry.SourceKey.Contains(firstOperationId, StringComparison.Ordinal)));
        Assert.Equal(
            3,
            debits.Count(entry => entry.SourceKey.Contains(secondOperationId, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task DefaultPromotionRouteRemainsCaptureDisabledWithoutWrites()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        await AssertNoPromotionMutationAsync(factory, session, expectedMaterials: null);
    }

    [Fact]
    public async Task EnabledPromotionRejectsInvalidBodyAndForgedIdentityWithoutWrites()
    {
        using var enabledFactory = CreateEnabledFactory(ExactMaterials);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var forgedIdentity = BuildExactRequest(session, includeBodyIdentity: true);
        forgedIdentity["uuid"] = "other-device";

        var invalidRequests = new (JsonObject Body, string ErrorCode)[]
        {
            (
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["unexpected"] = true
                },
                "invalid_unit_promotion_body"),
            (forgedIdentity, "invalid_unit_promotion_identity")
        };

        foreach (var (body, expectedErrorCode) in invalidRequests)
        {
            var response = await protocol.PostEncryptedAsync(
                "/api/unit/promotion",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                expectedErrorCode,
                response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        }

        await AssertNoPromotionMutationAsync(enabledFactory, session, ExactMaterials);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(-5, false)]
    [InlineData(int.MinValue, false)]
    [InlineData(0, true)]
    [InlineData(-5, true)]
    public async Task NonPositiveUnitIdsAreRefusedWithAMessageInsteadOfCrashing(
        int unitId,
        bool stringifyUnitId)
    {
        using var enabledFactory = CreateEnabledFactory(ExactMaterials);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(stringifyUnitId: stringifyUnitId, unitId: unitId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        // UnitPromotionProgressionPolicy.Validate answers a non-positive unit id
        // with ArgumentException, which the protocol middleware does not
        // translate -- the route used to reply HTTP 500 with an empty body and
        // the client rendered a dialog with no text in it.
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal("invalid_unit_promotion_body", error["code"]!.GetValue<string>());
        Assert.Equal("角色编号无效。", error["mes"]!.GetValue<string>());
        await AssertNoPromotionMutationAsync(enabledFactory, session, ExactMaterials);
    }

    [Fact]
    public async Task EnabledPromotionRejectsASessionThatRotatedBeforeCommitWithoutWrites()
    {
        using var enabledFactory = CreateEnabledFactory(ExactMaterials);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var playerStore = enabledFactory.Services.GetRequiredService<IPlayerStore>();

        await playerStore.LoginAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);

        var response = await protocol.PostEncryptedAsync(
            "/api0000/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        await AssertNoPromotionMutationAsync(enabledFactory, session, ExactMaterials);
    }

    [Fact]
    public async Task EnabledPromotionRejectsInsufficientMaterialsWithoutWrites()
    {
        var insufficientMaterials = ExactMaterials
            .Select(
                material => material.ItemId == 4000601
                    ? material with { Amount = 1 }
                    : material)
            .ToArray();
        using var enabledFactory = CreateEnabledFactory(insufficientMaterials);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/promotion",
            session.CryptoKey,
            BuildExactRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "insufficient_promotion_materials",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        await AssertNoPromotionMutationAsync(enabledFactory, session, insufficientMaterials);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeBodyOperationsSeparateFastActionsAndKeepRetriesIdempotent(string prefix)
    {
        var materials = ExactMaterials.Concat(new[] {
            new PromotionMaterial(4000101, 3), new PromotionMaterial(4000301, 3),
            new PromotionMaterial(4000601, 5) })
            .GroupBy(m => m.ItemId).Select(g => new PromotionMaterial(g.Key, g.Sum(m => m.Amount))).ToArray();
        using var enabled = CreateEnabledFactory(materials).WithWebHostBuilder(builder =>
            builder.ConfigureServices(services => services.AddSingleton<TimeProvider>(new FrozenPromotionTime())));
        using var client = enabled.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        JsonObject Body(string id, int unit = 201) { var body = BuildExactRequest(unitId: unit); body["request_id"] = id; return body; }
        Task<ProtocolHttpResponse> Send(JsonObject body, string? header = null) => protocol.PostEncryptedAsync(
            prefix + "/unit/promotion", session.CryptoKey, body, session.UserId,
            session.AccessToken, session.SessionId, operationId: header);
        var firstRetries = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Send(Body("native-contract-first"))));
        foreach (var response in firstRetries)
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertPromotionLevel(protocol.DecryptResponseBody(response, session.CryptoKey)["user_unit"]!.AsObject(), "1");
        }
        var second = await Send(Body("native-contract-second"));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        AssertPromotionLevel(protocol.DecryptResponseBody(second, session.CryptoKey)["user_unit"]!.AsObject(), "2");
        var delayed = await Send(Body("native-contract-first"));
        Assert.Equal(HttpStatusCode.OK, delayed.StatusCode);
        var delayedBody = protocol.DecryptResponseBody(delayed, session.CryptoKey);
        AssertPromotionLevel(delayedBody["user_unit"]!.AsObject(), "2");
        Assert.Equal(delayedBody["user_unit"]!.ToJsonString(), delayedBody["user_units"]![0]!.ToJsonString());
        var conflict = await Send(Body("native-contract-first", 101));
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal("unit_promotion_operation_conflict", conflict.Envelope["error"]!["code"]!.GetValue<string>());
        var store = enabled.Services.GetRequiredService<IBattleSettlementStore>();
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var before = (await store.ListAssetLedgerAsync(userId, CancellationToken.None)).Count;
        foreach (JsonNode? id in new JsonNode?[] {null, JsonValue.Create(123), JsonValue.Create(""), JsonValue.Create("bad id")})
        {
            var body = BuildExactRequest(); body["request_id"] = id;
            var invalid = await Send(body);
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Equal("operation_id_invalid", invalid.Envelope["error"]!["code"]!.GetValue<string>());
        }
        var mismatch = await Send(Body("native-contract-third"), "different-header");
        Assert.Equal(HttpStatusCode.BadRequest, mismatch.StatusCode);
        Assert.Equal("unit_promotion_operation_conflict", mismatch.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(before, (await store.ListAssetLedgerAsync(userId, CancellationToken.None)).Count);
        var balances = await enabled.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(userId, CancellationToken.None);
        var ledger = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(e => e.SourceKind == UnitPromotionProgressionPolicy.Operation).ToArray();
        foreach (var material in materials)
        {
            Assert.Equal(0, balances.Items.Where(i => i.ItemId == material.ItemId).Sum(i => i.Amount));
            Assert.Equal(-material.Amount, ledger.Where(e => e.AssetId == material.ItemId).Sum(e => e.Delta));
        }
    }

    private sealed class FrozenPromotionTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 10, 13, 1, 0, 0, TimeSpan.Zero);
    }

    private WebApplicationFactory<Program> CreateEnabledFactory(
        IReadOnlyList<PromotionMaterial> initialMaterials) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnablePromotion", "true");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<InMemoryBattleSettlementStore>();
                        services.RemoveAll<IBattleSettlementStore>();
                        services.RemoveAll<IStageProgressReader>();
                        services.RemoveAll<IStageMissionProgressReader>();
                        services.RemoveAll<IPlayerStaminaReader>();
                        services.RemoveAll<IPlayerAssetReader>();
                        services.RemoveAll<IPlayerUnitSkillReader>();
                        services.RemoveAll<IUnitSkillLevelUpStore>();
                        services.RemoveAll<IUnitExpItemUseStore>();
                        services.RemoveAll<IUnitPromotionStore>();
                        services.AddSingleton<InMemoryBattleSettlementStore>(
                            serviceProvider => new InMemoryBattleSettlementStore(
                                serviceProvider.GetRequiredService<IInMemoryPlayerSessionGate>(),
                                _ => new PlayerAssetBalances(
                                    SkillPoints: 0,
                                    OrdinaryCoin: 0,
                                    FreeCoin: 0,
                                    Items: initialMaterials
                                        .Select(material => new PlayerAssetItemBalance(
                                            material.ItemId,
                                            material.Amount))
                                        .ToArray())));
                        services.AddSingleton<IBattleSettlementStore>(
                            serviceProvider => serviceProvider
                                .GetRequiredService<InMemoryBattleSettlementStore>());
                        services.AddSingleton<IStageProgressReader>(
                            serviceProvider => serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IStageMissionProgressReader>(
                            serviceProvider => serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IPlayerStaminaReader>(
                            serviceProvider => serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IPlayerAssetReader>(
                            serviceProvider => serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IPlayerUnitSkillReader>(
                            serviceProvider => (IPlayerUnitSkillReader)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IUnitSkillLevelUpStore>(
                            serviceProvider => (IUnitSkillLevelUpStore)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IUnitExpItemUseStore>(
                            serviceProvider => (IUnitExpItemUseStore)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IUnitPromotionStore>(
                            serviceProvider => (IUnitPromotionStore)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                    });
            });

    private static JsonObject BuildExactRequest(
        SessionCredentials? session = null,
        bool includeBodyIdentity = false,
        bool stringifyUnitId = false,
        int unitId = 201)
    {
        var request = new JsonObject
        {
            ["unit_id"] = stringifyUnitId
                ? unitId.ToString(CultureInfo.InvariantCulture)
                : unitId
        };
        if (includeBodyIdentity)
        {
            ArgumentNullException.ThrowIfNull(session);
            request["user_id"] = session.UserId;
            request["uuid"] = session.DeviceUuid;
        }

        return request;
    }

    private static async Task AssertNoPromotionMutationAsync(
        WebApplicationFactory<Program> selectedFactory,
        SessionCredentials session,
        IReadOnlyList<PromotionMaterial>? expectedMaterials)
    {
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var playerStore = selectedFactory.Services.GetRequiredService<IPlayerStore>();
        var player = await playerStore.GetByUserIdAsync(userId, CancellationToken.None);
        Assert.NotNull(player);
        Assert.Equal(
            0,
            Assert.Single(player!.Units, unit => unit.UnitId == 201).PromotionLevel);

        var store = selectedFactory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.DoesNotContain(
            await store.ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation);
        if (expectedMaterials is not null)
        {
            var assets = await store.GetAssetsAsync(userId, CancellationToken.None);
            Assert.Equal(
                expectedMaterials
                    .OrderBy(material => material.ItemId)
                    .Select(material => new PlayerAssetItemBalance(material.ItemId, material.Amount)),
                assets.Items.OrderBy(item => item.ItemId));
        }
    }

    private static void AssertPromotionLevel(JsonArray units, string expectedPromotionLevel)
    {
        var minagi = Assert.Single(
            units,
            unit => unit!["unit_id"]!.GetValue<string>() == "201");
        AssertPromotionLevel(minagi!.AsObject(), expectedPromotionLevel);
    }

    private static void AssertPromotionLevel(JsonObject unit, string expectedPromotionLevel)
    {
        Assert.Equal("201", unit["unit_id"]!.GetValue<string>());
        Assert.Equal(expectedPromotionLevel, unit["promotion_level"]!.GetValue<string>());
    }

    private static void AssertPromotionItems(
        JsonArray items,
        IReadOnlyList<PromotionMaterial> expectedMaterials)
    {
        Assert.Equal(expectedMaterials.Count, items.Count);
        foreach (var material in expectedMaterials.OrderBy(material => material.ItemId))
        {
            var item = Assert.Single(
                items,
                candidate => candidate!["item_id"]!.GetValue<string>() ==
                    material.ItemId.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(
                material.Amount.ToString(CultureInfo.InvariantCulture),
                item!["item_num"]!.GetValue<string>());
        }
    }

    private static async Task<JsonObject> ReadPreloadAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<JsonObject> ReadHomeAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"unit-promotion-{Guid.NewGuid():N}";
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

    private sealed record PromotionMaterial(long ItemId, long Amount);

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
