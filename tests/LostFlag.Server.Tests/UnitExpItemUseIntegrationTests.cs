using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitExpItemUseIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly WebApplicationFactory<Program> factory;

    public UnitExpItemUseIntegrationTests(LostFlagFactory factory)
    {
        // EXP-item tests do not need account-registration gifts.
        this.factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {

            }));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EnabledExactPreviewUseSucceedsOnceReplaysByteForByteAndProjectsEverywhere(
        string prefix)
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var before = await ReadHomeAsync(protocol, prefix, session);
        AssertUnitLevelAndExp(before["user_units"]!.AsArray(), "1", "0");

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var completedCiphertext = completed.Envelope["body"]!.GetValue<string>();
        var completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
        Assert.Equal(
            new[] { "user_status", "user_units", "user_items", "opened_event_ids" },
            completedBody.Select(entry => entry.Key));
        Assert.IsType<JsonArray>(completedBody["opened_event_ids"]);
        Assert.Equal(
            "2",
            completedBody["user_status"]!["rank"]!.GetValue<string>());
        AssertUnitLevelAndExp(completedBody["user_units"]!.AsArray(), "2", "40");
        AssertPreviewItemAmount(completedBody["user_items"]!.AsArray(), "9");

        var preload = await ReadPreloadAsync(protocol, prefix, session);
        var home = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal(
            preload["user_units"]!.ToJsonString(),
            home["user_units"]!.ToJsonString());
        AssertUnitLevelAndExp(preload["user_units"]!.AsArray(), "2", "40");
        AssertPreviewItemAmount(preload["user_items"]!.AsArray(), "9");
        AssertPreviewItemAmount(home["user_items"]!.AsArray(), "9");

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            BuildExactRequest(
                session,
                reversePropertyOrder: true,
                includeBodyIdentity: true,
                stringifyNumbers: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(completedCiphertext, replay.Envelope["body"]!.GetValue<string>());
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
        Assert.Equal(completedBody.ToJsonString(), replayBody.ToJsonString());

        var playerStore = enabledFactory.Services.GetRequiredService<IPlayerStore>();
        var persistedPlayer = await playerStore.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(persistedPlayer);
        var persistedMinagi = Assert.Single(persistedPlayer!.Units, unit => unit.UnitId == 201);
        Assert.Equal(2, persistedMinagi.Level);
        Assert.Equal(40, persistedMinagi.Exp);

        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var expItemDebits = (await store.ListAssetLedgerAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                CancellationToken.None))
            .Where(entry =>
                entry.SourceKind == UnitExpItemProgressionPolicy.Operation &&
                entry.AssortmentType == PreviewBoundMinagiExpItemUsePolicy.ItemAssortmentType &&
                entry.AssetId == PreviewBoundMinagiExpItemUsePolicy.ItemId)
            .ToArray();
        var debit = Assert.Single(expItemDebits);
        Assert.Equal(-1, debit.Delta);
    }

    [Fact]
    public async Task EnabledUseSupportsEveryBookForAnotherOwnedUnitAndExplicitReplayConflict()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var request = BuildRequest(
            CompatibilityPlayerDefaults.FirstStarterUnitId,
            (3000001, 1),
            (3000002, 2),
            (3000003, 1),
            (3000004, 1));
        request["request_id"] = "unit-exp-multi-001";

        var completed = await protocol.PostEncryptedAsync(
            "/api/unit/use_exp_items",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: null);

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var ciphertext = completed.Envelope["body"]!.GetValue<string>();
        var body = protocol.DecryptResponseBody(completed, session.CryptoKey);
        AssertUnitLevelAndExp(
            body["user_units"]!.AsArray(),
            CompatibilityPlayerDefaults.FirstStarterUnitId,
            "2",
            "47");
        AssertItemAmount(body["user_items"]!.AsArray(), 3000001, "9");
        AssertItemAmount(body["user_items"]!.AsArray(), 3000002, "8");
        AssertItemAmount(body["user_items"]!.AsArray(), 3000003, "9");
        AssertItemAmount(body["user_items"]!.AsArray(), 3000004, "9");

        var replay = await protocol.PostEncryptedAsync(
            "/api/unit/use_exp_items",
            session.CryptoKey,
            BuildNativeRequest(
                CompatibilityPlayerDefaults.FirstStarterUnitId,
                (3000004, 1),
                (3000003, 1),
                (3000002, 2),
                (3000001, 1)),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: null);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(ciphertext, replay.Envelope["body"]!.GetValue<string>());

        var conflict = await protocol.PostEncryptedAsync(
            "/api/unit/use_exp_items",
            session.CryptoKey,
            BuildNativeRequest(CompatibilityPlayerDefaults.FirstStarterUnitId, (3000001, 2)),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: null);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "unit_exp_item_operation_conflict",
            conflict.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        static JsonObject BuildNativeRequest(int unitId, params (int ItemId, int ItemCount)[] items)
        {
            var body = BuildRequest(unitId, items);
            body["request_id"] = "unit-exp-multi-001";
            return body;
        }

        var home = await ReadHomeAsync(protocol, "/api", session);
        AssertUnitLevelAndExp(
            home["user_units"]!.AsArray(),
            CompatibilityPlayerDefaults.FirstStarterUnitId,
            "2",
            "47");
        AssertUnitLevelAndExp(
            home["user_units"]!.AsArray(),
            CompatibilityPlayerDefaults.FavoriteUnitId,
            "1",
            "0");
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", false)]
    [InlineData("/api0000", true)]
    public async Task ExhaustedBooksReturnZeroAndReplayWithoutAnotherDebit(
        string prefix,
        bool explicitOperation)
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await SetPlayerRankAsync(enabledFactory, session, 150);
        var bookIds = UnitExpItemProgressionPolicy.ExperienceByItemId.Keys.ToArray();
        var request = BuildRequest(201, bookIds.Select(itemId => (itemId, 10)).ToArray());
        var operationId = explicitOperation ? "unit-exp-exhaust-all" : null;

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var body = protocol.DecryptResponseBody(completed, session.CryptoKey);
        foreach (var itemId in bookIds)
        {
            AssertItemAmount(body["user_items"]!.AsArray(), itemId, "0");
        }

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            BuildRequest(201, bookIds.Reverse().Select(itemId => (itemId, 10)).ToArray()),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            completed.Envelope["body"]!.GetValue<string>(),
            replay.Envelope["body"]!.GetValue<string>());

        var staleUse = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "unit-exp-exhaust-stale");
        Assert.Equal(HttpStatusCode.BadRequest, staleUse.StatusCode);
        Assert.Equal(
            "insufficient_exp_items",
            staleUse.Envelope["error"]!["code"]!.GetValue<string>());

        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        var assets = await store.GetAssetsAsync(userId, CancellationToken.None);
        foreach (var itemId in bookIds)
        {
            Assert.Equal(0, assets.Items.Where(item => item.ItemId == itemId).Sum(item => item.Amount));
        }

        var debits = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitExpItemProgressionPolicy.Operation)
            .ToArray();
        Assert.Equal(bookIds.Length, debits.Length);
        foreach (var itemId in bookIds)
        {
            Assert.Equal(-10, Assert.Single(debits, entry => entry.AssetId == itemId).Delta);
        }

        foreach (var refreshed in new[]
                 {
                     await ReadHomeAsync(protocol, prefix, session),
                     await ReadPreloadAsync(protocol, prefix, session)
                 })
        {
            foreach (var itemId in bookIds)
            {
                Assert.DoesNotContain(
                    refreshed["user_items"]!.AsArray(),
                    item => item!["item_id"]!.GetValue<string>() == itemId.ToString(CultureInfo.InvariantCulture));
            }

            AssertUnitLevelAndExp(
                refreshed["user_units"]!.AsArray(),
                body["user_units"]![0]!["level"]!.GetValue<string>(),
                body["user_units"]![0]!["exp"]!.GetValue<string>());
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MixedBookUseSynchronizesExhaustedPartialAndUntouchedQuantities(string prefix)
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        await SetPlayerRankAsync(enabledFactory, session, 150);

        var first = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            BuildRequest(201, (3000001, 10), (3000002, 3)),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "unit-exp-mixed-first");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstItems = protocol.DecryptResponseBody(first, session.CryptoKey)["user_items"]!.AsArray();
        AssertItemAmount(firstItems, 3000001, "0");
        AssertItemAmount(firstItems, 3000002, "7");
        AssertItemAmount(firstItems, 3000003, "10");
        AssertItemAmount(firstItems, 3000004, "10");

        var second = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            BuildRequest(201, (3000002, 7)),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "unit-exp-mixed-second");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondItems = protocol.DecryptResponseBody(second, session.CryptoKey)["user_items"]!.AsArray();
        AssertItemAmount(secondItems, 3000002, "0");
        AssertItemAmount(secondItems, 3000003, "10");
        AssertItemAmount(secondItems, 3000004, "10");

        var home = await ReadHomeAsync(protocol, prefix, session);
        Assert.DoesNotContain(
            home["user_items"]!.AsArray(),
            item => item!["item_id"]!.GetValue<string>() is "3000001" or "3000002");
        AssertItemAmount(home["user_items"]!.AsArray(), 3000003, "10");
        AssertItemAmount(home["user_items"]!.AsArray(), 3000004, "10");
    }

    [Fact]
    public async Task EnabledUseRejectsPlaintextBeforeAnyMutation()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var plaintextEnvelope = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "7.4.0-local",
                ["user_id"] = session.UserId,
                ["access_token"] = session.AccessToken,
                ["device_type"] = "1",
                ["session_id"] = session.SessionId,
                ["crypto_key"] = session.CryptoKey
            },
            ["body"] = BuildExactRequest(session)
        };

        using var response = await client.PostAsJsonAsync(
            "/api0000/unit/use_exp_items",
            plaintextEnvelope);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "plaintext_disabled",
            envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        await AssertNoExpItemMutationAsync(enabledFactory, protocol, "/api0000", session);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DefaultP7ProfileKeepsExpUseClosedWithoutMutation(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/use_exp_items",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_capture_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        await AssertNoExpItemMutationAsync(factory, protocol, prefix, session);
    }

    [Fact]
    public async Task EnabledUseRequiresTheExactBodyAndPairedOptionalIdentityWithoutWrites()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var invalidRequests = new (JsonObject Body, string ErrorCode)[]
        {
            (
                WithProperty(
                    BuildExactRequest(session),
                    "unexpected",
                    JsonValue.Create(true)),
                "invalid_unit_exp_item_body"),
            (
                new JsonObject { ["unit_id"] = 201 },
                "invalid_unit_exp_item_body"),
            (
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["items"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["item_id"] = 3000001,
                            ["item_num"] = 1,
                            ["extra"] = "not-supported"
                        }
                    }
                },
                "invalid_unit_exp_item_body"),
            (
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["items"] = new JsonArray
                    {
                        new JsonObject { ["item_id"] = 3000001, ["item_num"] = 1 },
                        new JsonObject { ["item_id"] = 3000001, ["item_num"] = 1 }
                    }
                },
                "invalid_unit_exp_item_body"),
            (
                WithProperty(
                    BuildExactRequest(session),
                    "user_id",
                    JsonValue.Create(session.UserId)),
                "invalid_unit_exp_item_body"),
            (
                WithProperty(
                    BuildExactRequest(session),
                    "uuid",
                    JsonValue.Create(session.DeviceUuid)),
                "invalid_unit_exp_item_body"),
            (
                WithProperty(
                    BuildExactRequest(session, includeBodyIdentity: true),
                    "uuid",
                    JsonValue.Create("other-device")),
                "invalid_unit_exp_item_identity"),
            (
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["items"] = new JsonArray
                    {
                        new JsonObject { ["item_id"] = 3000999, ["item_num"] = 1 }
                    }
                },
                "unsupported_unit_exp_item_use")
        };

        foreach (var (body, expectedErrorCode) in invalidRequests)
        {
            var response = await protocol.PostEncryptedAsync(
                "/api/unit/use_exp_items",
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

        await AssertNoExpItemMutationAsync(enabledFactory, protocol, "/api", session);
    }

    [Fact]
    public async Task EnabledUseRejectsASessionThatRotatedBeforeCommitWithoutWrites()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var playerStore = enabledFactory.Services.GetRequiredService<IPlayerStore>();

        await playerStore.LoginAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/use_exp_items",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var persistedPlayer = await playerStore.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(persistedPlayer);
        var minagi = Assert.Single(persistedPlayer!.Units, unit => unit.UnitId == 201);
        Assert.Equal(1, minagi.Level);
        Assert.Equal(0, minagi.Exp);
        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.DoesNotContain(
            await store.ListAssetLedgerAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                CancellationToken.None),
            entry => entry.SourceKind == UnitExpItemProgressionPolicy.Operation);
    }

    private WebApplicationFactory<Program> CreateEnabledFactory() =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("LostFlag:CompatibilityPlayerRank", "2");
                builder.UseSetting("Unit:EnableSkillLevelUp", "false");
                builder.UseSetting("Unit:EnableExpItemUse", "true");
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
                        services.AddSingleton<InMemoryBattleSettlementStore>(
                            serviceProvider => new InMemoryBattleSettlementStore(
                                serviceProvider.GetRequiredService<IInMemoryPlayerSessionGate>(),
                                _ => new PlayerAssetBalances(
                                    SkillPoints: 0,
                                    OrdinaryCoin: 0,
                                    FreeCoin: 0,
                                    Items:
                                    [
                                        new PlayerAssetItemBalance(3000001, 10),
                                        new PlayerAssetItemBalance(3000002, 10),
                                        new PlayerAssetItemBalance(3000003, 10),
                                        new PlayerAssetItemBalance(3000004, 10)
                                    ]),
                                battleGrowthCatalog: serviceProvider
                                    .GetRequiredService<BattleGrowthCatalog>()));
                        services.AddSingleton<IBattleSettlementStore>(
                            serviceProvider => serviceProvider.GetRequiredService<InMemoryBattleSettlementStore>());
                        services.AddSingleton<IStageProgressReader>(
                            serviceProvider => serviceProvider.GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IStageMissionProgressReader>(
                            serviceProvider => serviceProvider.GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IPlayerStaminaReader>(
                            serviceProvider => serviceProvider.GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IPlayerAssetReader>(
                            serviceProvider => serviceProvider.GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IPlayerUnitSkillReader>(
                            serviceProvider => (IPlayerUnitSkillReader)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IUnitSkillLevelUpStore>(
                            serviceProvider => (IUnitSkillLevelUpStore)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                        services.AddSingleton<IUnitExpItemUseStore>(
                            serviceProvider => (IUnitExpItemUseStore)serviceProvider
                                .GetRequiredService<IBattleSettlementStore>());
                    });
            });

    private static async Task SetPlayerRankAsync(
        WebApplicationFactory<Program> enabledFactory,
        SessionCredentials session,
        int rank)
    {
        var gate = (IInMemoryPlayerMutationSessionGate)enabledFactory.Services
            .GetRequiredService<IInMemoryPlayerSessionGate>();
        var changed = await gate.ExecuteAuthorizedPlayerMutationAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            session.AccessToken,
            session.SessionId,
            session.DeviceUuid,
            player => new InMemoryAuthorizedPlayerMutation<bool>(player with { UserRank = rank }, true),
            () => false,
            CancellationToken.None);
        Assert.True(changed);
    }

    private static JsonObject WithProperty(
        JsonObject request,
        string propertyName,
        JsonNode? value)
    {
        var copy = request.DeepClone().AsObject();
        copy[propertyName] = value;
        return copy;
    }

    private static JsonObject BuildExactRequest(
        SessionCredentials session,
        bool reversePropertyOrder = false,
        bool includeBodyIdentity = false,
        bool stringifyNumbers = false)
    {
        JsonNode Number(int value) => stringifyNumbers
            ? JsonValue.Create(value.ToString(CultureInfo.InvariantCulture))!
            : JsonValue.Create(value)!;
        var item = reversePropertyOrder
            ? new JsonObject
            {
                ["item_num"] = Number(1),
                ["item_id"] = Number(3000001)
            }
            : new JsonObject
            {
                ["item_id"] = Number(3000001),
                ["item_num"] = Number(1)
            };
        var request = reversePropertyOrder
            ? new JsonObject
            {
                ["items"] = new JsonArray(item),
                ["unit_id"] = Number(201)
            }
            : new JsonObject
            {
                ["unit_id"] = Number(201),
                ["items"] = new JsonArray(item)
            };
        if (includeBodyIdentity)
        {
            request["user_id"] = session.UserId;
            request["uuid"] = session.DeviceUuid;
        }

        return request;
    }

    private static JsonObject BuildRequest(
        int unitId,
        params (int ItemId, int ItemCount)[] itemLines) =>
        new()
        {
            ["unit_id"] = unitId,
            ["items"] = new JsonArray(
                itemLines
                    .Select(line => (JsonNode?)new JsonObject
                    {
                        ["item_id"] = line.ItemId,
                        ["item_num"] = line.ItemCount
                    })
                    .ToArray())
        };

    private static async Task AssertNoExpItemMutationAsync(
        WebApplicationFactory<Program> enabledFactory,
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var playerStore = enabledFactory.Services.GetRequiredService<IPlayerStore>();
        var persistedPlayer = await playerStore.GetByUserIdAsync(
            long.Parse(session.UserId, CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.NotNull(persistedPlayer);
        var minagi = Assert.Single(persistedPlayer!.Units, unit => unit.UnitId == 201);
        Assert.Equal(1, minagi.Level);
        Assert.Equal(0, minagi.Exp);

        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.DoesNotContain(
            await store.ListAssetLedgerAsync(
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                CancellationToken.None),
            entry => entry.SourceKind == UnitExpItemProgressionPolicy.Operation);

        var home = await ReadHomeAsync(protocol, prefix, session);
        AssertUnitLevelAndExp(home["user_units"]!.AsArray(), "1", "0");
    }

    private static void AssertUnitLevelAndExp(
        JsonArray units,
        string expectedLevel,
        string expectedExp) =>
        AssertUnitLevelAndExp(
            units,
            CompatibilityPlayerDefaults.FavoriteUnitId,
            expectedLevel,
            expectedExp);

    private static void AssertUnitLevelAndExp(
        JsonArray units,
        int unitId,
        string expectedLevel,
        string expectedExp)
    {
        var unit = Assert.Single(
            units,
            candidate => candidate!["unit_id"]!.GetValue<string>() ==
                unitId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(expectedLevel, unit!["level"]!.GetValue<string>());
        Assert.Equal(expectedExp, unit["exp"]!.GetValue<string>());
    }

    private static void AssertPreviewItemAmount(JsonArray items, string expectedAmount)
        => AssertItemAmount(
            items,
            PreviewBoundMinagiExpItemUsePolicy.ItemId,
            expectedAmount);

    private static void AssertItemAmount(JsonArray items, int itemId, string expectedAmount)
    {
        var previewItem = Assert.Single(
            items,
            item => item!["item_id"]!.GetValue<string>() ==
                itemId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(expectedAmount, previewItem!["item_num"]!.GetValue<string>());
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
        var uuid = $"unit-exp-item-{Guid.NewGuid():N}";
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
}
