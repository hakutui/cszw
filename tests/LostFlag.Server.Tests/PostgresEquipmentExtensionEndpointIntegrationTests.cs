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

public sealed class PostgresEquipmentExtensionEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedExtensionSupportsBothPrefixesAndConsumesSingleStageNormalMaterials(
        string prefix)
    {
        await using var scope = await ExtensionEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(userId, 11_001, 11_001, 11_001);
        var targetAuthId = authIds[0];
        var materialAuthIds = authIds.Skip(1).ToArray();
        await scope.InsertUnrelatedEquipmentsAsync(userId, count: 1_200);

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/extend",
            session.CryptoKey,
            BuildExtensionBody(session, targetAuthId, 1, materialAuthIds),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"equipment-extend-prefix-{prefix.TrimStart('/')}");

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var body = protocol.DecryptResponseBody(completed, session.CryptoKey);
        AssertEquipment(body, targetAuthId, level: 1, exp: 0, extendedCount: 1);
        Assert.Equal(3, body["user_equipments"]!.AsArray().Count);
        EquipmentProtocolAssertions.AssertDeleted(body, materialAuthIds);
        Assert.Empty(body["user_growth_equipments"]!.AsArray());
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_order_materials WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_order_growth_materials WHERE user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id " +
            "AND consumed_by_extension_id IS NOT NULL;",
            userId));
    }

    [Fact]
    public async Task MultiStageExtensionConsumesNormalMaterialsAndMatchingGrowthMirror()
    {
        const string prefix = "/api0000";
        await using var scope = await ExtensionEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId,
            31_001,
            31_001,
            31_001,
            31_001);
        var targetAuthId = authIds[0];
        await scope.SetExtendedCountAsync(userId, targetAuthId, 1);
        await scope.SetGrowthEquipmentAsync(userId, 33_001, 3);

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/extend",
            session.CryptoKey,
            BuildExtensionBody(
                session,
                targetAuthId,
                5,
                authIds.Skip(1).ToArray(),
                [(33_001, 1)]),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "equipment-extend-multi-stage-001");

        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var body = protocol.DecryptResponseBody(completed, session.CryptoKey);
        AssertEquipment(body, targetAuthId, level: 1, exp: 0, extendedCount: 5);
        EquipmentProtocolAssertions.AssertDeleted(body, authIds.Skip(1));
        AssertGrowthEquipment(body, 33_001, "2");
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id " +
            "AND before_extended_count = 1 AND after_extended_count = 5 " +
            "AND required_material_count = 4 AND required_growth_material_count = 1 " +
            "AND normal_material_count = 3 AND growth_material_count = 1;",
            userId));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_order_materials WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_order_growth_materials WHERE user_id = @user_id " +
            "AND equipment_id = 33001 AND before_num = 3 AND consumed_num = 1 AND after_num = 2;",
            userId));
    }

    [Fact]
    public async Task FinalThreeStarGrowthOnlyExtensionReplaysPermanentlyAndSurvivesApplicationRebuild()
    {
        const string prefix = "/api";
        var clock = new ManualTimeProvider(new DateTimeOffset(2030, 9, 1, 0, 0, 0, TimeSpan.Zero));
        await using var scope = await ExtensionEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject completedBody;
        int targetAuthId;
        long userId;
        const string operationId = "equipment-extend-three-star-final-001";

        using (var factory = scope.CreateFactory(clock))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            targetAuthId = (await scope.InsertEquipmentSetAsync(userId, 31_001))[0];
            await scope.SetExtendedCountAsync(userId, targetAuthId, 4);
            await scope.SetGrowthEquipmentAsync(userId, 33_001, 1);

            var request = BuildExtensionBody(
                session,
                targetAuthId,
                5,
                [],
                [(33_001, 1)],
                numericStrings: true);
            var completed = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/extend",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);

            Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
            completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
            AssertEquipment(completedBody, targetAuthId, level: 1, exp: 0, extendedCount: 5);
            AssertGrowthEquipment(completedBody, 33_001, "0");

            clock.Advance(TimeSpan.FromSeconds(16));
            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/extend",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            var conflict = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/extend",
                session.CryptoKey,
                BuildExtensionBody(
                    session,
                    targetAuthId,
                    4,
                    [],
                    [(33_001, 1)],
                    numericStrings: true),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);

            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                completedBody,
                protocol.DecryptResponseBody(replay, session.CryptoKey)));
            MirrorErrorAssertions.Rejected(conflict);
            Assert.Equal("equipment_extend_request_conflict", ErrorCode(conflict));
        }

        using (var rebuiltFactory = scope.CreateFactory(clock))
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var protocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                protocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);
            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/extend",
                reauthenticated.CryptoKey,
                BuildExtensionBody(
                    reauthenticated,
                    targetAuthId,
                    5,
                    [],
                    [(33_001, 1)],
                    numericStrings: true),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: operationId);
            var preload = await PostPreloadAsync(protocol, prefix, reauthenticated);
            var home = await protocol.PostEncryptedAsync(
                $"{prefix}/user/home",
                reauthenticated.CryptoKey,
                new JsonObject(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);

            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                completedBody,
                protocol.DecryptResponseBody(replay, reauthenticated.CryptoKey)));
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            var preloadBody = protocol.DecryptResponseBody(preload, reauthenticated.CryptoKey);
            var homeBody = protocol.DecryptResponseBody(home, reauthenticated.CryptoKey);
            AssertEquipment(preloadBody, targetAuthId, level: 1, exp: 0, extendedCount: 5);
            AssertEquipment(homeBody, targetAuthId, level: 1, exp: 0, extendedCount: 5);
            AssertGrowthEquipment(preloadBody, 33_001, "0");
            AssertGrowthEquipment(homeBody, 33_001, "0");
        }

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id " +
            "AND operation_id = 'equipment-extend-three-star-final-001' " +
            "AND normal_material_count = 0 AND growth_material_count = 1;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_order_growth_materials WHERE user_id = @user_id " +
            "AND equipment_id = 33001 AND before_num = 1 AND after_num = 0;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id = @user_id " +
            "AND assortment_type = 2501 AND asset_id = 33001;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_transactions WHERE user_id = @user_id " +
            "AND source_kind = 'equipment_extension' AND source_id = 31001;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id " +
            "AND source_kind = 'equipment_extension' AND assortment_type = 2501 " +
            "AND asset_id = 33001 AND delta = -1;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/extend' AND state = 'completed';",
            userId));
    }

    [Fact]
    public async Task ExtensionWithoutOperationIdReplaysOnlyInsideFifteenSeconds()
    {
        const string prefix = "/api0000";
        var clock = new ManualTimeProvider(new DateTimeOffset(2030, 9, 1, 0, 0, 0, TimeSpan.Zero));
        await using var scope = await ExtensionEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory(clock);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(userId, 11_001, 11_001, 11_001);
        var request = BuildExtensionBody(session, authIds[0], 1, authIds.Skip(1).ToArray());

        var completed = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/extend",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        clock.Advance(TimeSpan.FromSeconds(14));
        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/extend",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        clock.Advance(TimeSpan.FromSeconds(2));
        var afterWindow = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/extend",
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
        MirrorErrorAssertions.Rejected(afterWindow);
        Assert.Equal("equipment_extend_not_owned", ErrorCode(afterWindow));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id " +
            "AND operation_id IS NULL;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/extend';",
            userId));
    }

    [Theory]
    [InlineData("growth-insufficient", "equipment_extend_growth_insufficient")]
    [InlineData("wrong-growth-rarity", "equipment_extend_growth_mismatch")]
    [InlineData("wrong-normal-name", "equipment_extend_material_mismatch")]
    [InlineData("locked", "equipment_extend_material_locked")]
    [InlineData("equipped", "equipment_extend_material_equipped")]
    [InlineData("warehouse", "equipment_extend_in_warehouse")]
    public async Task RejectedExtensionsLeaveEquipmentAndGrowthStateUnchanged(
        string scenario,
        string expectedErrorCode)
    {
        const string prefix = "/api";
        await using var scope = await ExtensionEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        JsonObject request;

        if (scenario is "growth-insufficient" or "wrong-growth-rarity")
        {
            var targetAuthId = (await scope.InsertEquipmentSetAsync(userId, 31_001))[0];
            await scope.SetExtendedCountAsync(userId, targetAuthId, 4);
            request = BuildExtensionBody(
                session,
                targetAuthId,
                5,
                [],
                [(scenario == "growth-insufficient" ? 33_001 : 23_001, 1)]);
        }
        else
        {
            var equipmentIds = scenario == "wrong-normal-name"
                ? new[] { 11_001, 11_002, 11_001 }
                : new[] { 11_001, 11_001, 11_001 };
            var authIds = await scope.InsertEquipmentSetAsync(userId, equipmentIds);
            var targetAuthId = authIds[0];
            var materialAuthIds = authIds.Skip(1).ToArray();
            switch (scenario)
            {
                case "locked":
                    await scope.SetEquipmentLockStateAsync(userId, materialAuthIds[0], locked: true);
                    break;
                case "warehouse":
                    await scope.SetEquipmentWarehouseAsync(userId, materialAuthIds[0], 1);
                    break;
                case "equipped":
                    {
                        var saveDeck = await protocol.PostEncryptedAsync(
                            $"{prefix}/deck/save_decks",
                            session.CryptoKey,
                            BuildDeckSaveBody(materialAuthIds[0]),
                            session.UserId,
                            session.AccessToken,
                            session.SessionId);
                        Assert.Equal(HttpStatusCode.OK, saveDeck.StatusCode);
                        break;
                    }
            }

            request = BuildExtensionBody(session, targetAuthId, 1, materialAuthIds);
        }

        var before = await scope.ReadPlayerEquipmentAndGrowthSnapshotAsync(userId);
        var rejected = await protocol.PostEncryptedAsync(
            $"{prefix}/equipment/extend",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(expectedErrorCode, ErrorCode(rejected));
        Assert.Equal(before, await scope.ReadPlayerEquipmentAndGrowthSnapshotAsync(userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/extend';",
            userId));
    }

    [Fact]
    public async Task ConcurrentOverlappingExtensionMaterialsCommitOnlyOneOrder()
    {
        const string prefix = "/api0000";
        await using var scope = await ExtensionEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var authIds = await scope.InsertEquipmentSetAsync(
            userId,
            11_001,
            11_001,
            11_001,
            11_001,
            11_001);
        var targetA = authIds[0];
        var targetB = authIds[1];
        var sharedMaterial = authIds[2];
        var materialA = authIds[3];
        var materialB = authIds[4];

        var responses = await Task.WhenAll(
            protocol.PostEncryptedAsync(
                $"{prefix}/equipment/extend",
                session.CryptoKey,
                BuildExtensionBody(session, targetA, 1, [sharedMaterial, materialA]),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "equipment-extend-overlap-a"),
            protocol.PostEncryptedAsync(
                $"{prefix}/equipment/extend",
                session.CryptoKey,
                BuildExtensionBody(session, targetB, 1, [sharedMaterial, materialB]),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "equipment-extend-overlap-b"));

        Assert.Single(responses, response => response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null);
        var rejected = Assert.Single(
            responses,
            response => response.Envelope["error"] is not null);
        Assert.Equal("equipment_extend_not_owned", ErrorCode(rejected));
        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id " +
            "AND normal_material_count = 2;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_extension_order_materials WHERE user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id " +
            "AND consumed_by_extension_id IS NOT NULL;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/extend' AND state = 'completed';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id " +
            "AND route = 'equipment/extend' AND state = 'failed';",
            userId));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-equipment-extension-{Guid.NewGuid():N}";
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

    private static JsonObject BuildExtensionBody(
        SessionCredentials session,
        int targetAuthId,
        int targetExtendedCount,
        IReadOnlyList<int> materialAuthIds,
        IReadOnlyList<(int EquipmentId, int Num)>? growthMaterials = null,
        bool numericStrings = false) =>
        new()
        {
            ["user_id"] = numericStrings
                ? session.UserId
                : long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["base_auth_id"] = NumericNode(targetAuthId, numericStrings),
            ["material_auth_ids"] = new JsonArray(
                materialAuthIds.Select(authId => NumericNode(authId, numericStrings)).ToArray()),
            ["extended_count"] = NumericNode(targetExtendedCount, numericStrings),
            ["growth_equipment_info"] = new JsonArray((growthMaterials ?? [])
                .Select(item => new JsonObject
                {
                    ["equipment_id"] = NumericNode(item.EquipmentId, numericStrings),
                    ["num"] = NumericNode(item.Num, numericStrings)
                })
                .ToArray())
        };

    private static JsonValue NumericNode(int value, bool numericStrings) =>
        numericStrings
            ? JsonValue.Create(value.ToString(CultureInfo.InvariantCulture))!
            : JsonValue.Create(value)!;

    private static JsonObject BuildDeckSaveBody(int equipmentAuthId) =>
        new()
        {
            ["user_decks"] = new JsonArray(
                new JsonObject
                {
                    ["deck_id"] = 1,
                    ["positions"] = new JsonArray(
                        new JsonObject
                        {
                            ["pos"] = 1,
                            ["unit_id"] = 101,
                            ["equipments"] = new JsonArray(
                                new JsonObject
                                {
                                    ["slot"] = 1,
                                    ["auth_id"] = equipmentAuthId
                                })
                        }),
                    ["auto_settings"] = null,
                    ["ruin_id"] = 0
                })
        };

    private static void AssertEquipment(
        JsonObject projection,
        int authId,
        int level,
        int exp,
        int extendedCount)
    {
        var equipment = Assert.Single(
            projection["user_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal(level.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "level"));
        Assert.Equal(exp.ToString(CultureInfo.InvariantCulture), RequiredString(equipment, "exp"));
        Assert.Equal(
            extendedCount.ToString(CultureInfo.InvariantCulture),
            RequiredString(equipment, "extended_count"));
    }

    private static void AssertGrowthEquipment(
        JsonObject projection,
        int equipmentId,
        string expectedNum)
    {
        var growthEquipment = Assert.Single(
            projection["user_growth_equipments"]!.AsArray(),
            candidate => candidate is not null &&
                RequiredString(candidate.AsObject(), "equipment_id") ==
                equipmentId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal(expectedNum, RequiredString(growthEquipment, "num"));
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

    private sealed class ExtensionEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private ExtensionEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<ExtensionEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_equipment_extension_{Guid.NewGuid():N}";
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
                return new ExtensionEndpointScope(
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

        public ExtensionEndpointFactory CreateFactory(TimeProvider? timeProvider = null) =>
            new(ConnectionString, timeProvider);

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

        public async Task SetExtendedCountAsync(long userId, int authId, int extendedCount)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                UPDATE player_equipments
                SET extended_count = @extended_count,
                    updated_at = @updated_at
                WHERE user_id = @user_id
                  AND auth_id = @auth_id;
                """,
                connection);
            command.Parameters.AddWithValue("extended_count", extendedCount);
            command.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("auth_id", authId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SetGrowthEquipmentAsync(long userId, int equipmentId, int num)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                INSERT INTO player_asset_balances
                    (user_id, assortment_type, asset_id, amount, updated_at)
                VALUES (@user_id, 2501, @equipment_id, @num, @updated_at)
                ON CONFLICT (user_id, assortment_type, asset_id) DO UPDATE
                SET amount = EXCLUDED.amount,
                    updated_at = EXCLUDED.updated_at;
                """,
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("equipment_id", equipmentId);
            command.Parameters.AddWithValue("num", num);
            command.Parameters.AddWithValue("updated_at", DateTimeOffset.UtcNow);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SetEquipmentLockStateAsync(long userId, int authId, bool locked)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_equipments SET status = @status " +
                "WHERE user_id = @user_id AND auth_id = @auth_id;",
                connection);
            command.Parameters.AddWithValue("status", locked ? 1 : 0);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("auth_id", authId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task SetEquipmentWarehouseAsync(long userId, int authId, int warehouseId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_equipments SET warehouse_id = @warehouse_id " +
                "WHERE user_id = @user_id AND auth_id = @auth_id;",
                connection);
            command.Parameters.AddWithValue("warehouse_id", warehouseId);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("auth_id", authId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<string> ReadPlayerEquipmentAndGrowthSnapshotAsync(long userId)
        {
            const string sql =
                """
                SELECT jsonb_build_object(
                    'equipments',
                    COALESCE((
                        SELECT jsonb_agg(to_jsonb(equipment) ORDER BY equipment.auth_id)
                        FROM player_equipments AS equipment
                        WHERE equipment.user_id = @user_id),
                        '[]'::jsonb),
                    'growth_equipments',
                    COALESCE((
                        SELECT jsonb_agg(to_jsonb(growth) ORDER BY growth.equipment_id)
                        FROM (
                            SELECT asset_id AS equipment_id, amount AS num, updated_at
                            FROM player_asset_balances
                            WHERE user_id = @user_id AND assortment_type = 2501
                        ) AS growth),
                        '[]'::jsonb))::text;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return (string)(await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("Expected an equipment snapshot."));
        }

        public async Task<long> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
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

    private sealed class ExtensionEndpointFactory(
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
