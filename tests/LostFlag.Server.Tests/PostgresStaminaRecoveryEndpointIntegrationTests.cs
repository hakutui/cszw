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
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresStaminaRecoveryEndpointIntegrationTests
{
    private const int RecoveryItemId = 1000002;

    private const int LargeRecoveryItemId = 1000004;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativePreciousCoinCostAndRecoveryStayConsistentAcrossReplayAndReauthentication(string prefix)
    {
        await using var scope = await PostgresStaminaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SetStaminaAsync(user, 13, 0);
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var query = new NpgsqlCommand(
                "INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@u,1002,0,500) " +
                "ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=500", connection);
            query.Parameters.AddWithValue("u", user);
            await query.ExecuteNonQueryAsync();
        }
        await AssertWindowAsync("/user/preload");
        var operation = Guid.NewGuid().ToString("N");
        var request = new JsonObject { ["user_id"] = user, ["uuid"] = session.DeviceUuid };
        var first = await PostAsync("/user/stamina_recover_precious_coin", request, operation);
        Assert.Equal("13", RequiredString(first, "before_stamina"));
        Assert.Equal("113", RequiredString(first, "stamina"));
        var balances = await factory.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None);
        Assert.Equal(400, balances.FreeCoin);
        Assert.Equal(first.ToJsonString(), (await PostAsync("/user/stamina_recover_precious_coin", request, operation)).ToJsonString());
        Assert.Equal(400, (await factory.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None)).FreeCoin);
        session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        await AssertWindowAsync("/user/preload");
        await AssertWindowAsync("/user/home");
        Assert.Equal(113, await scope.ReadStaminaAsync(user));
        Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM player_stamina_recovery_operations WHERE user_id=@user_id;", user));

        async Task<JsonObject> PostAsync(string route, JsonObject body, string? op = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + route, session.CryptoKey, body,
                session.UserId, session.AccessToken, session.SessionId, operationId: op);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }
        async Task AssertWindowAsync(string route)
        {
            var body = await PostAsync(route, new JsonObject());
            Assert.Equal("100", RequiredString(body, "stamina_recovery_use_precious_coin_num"));
            Assert.Equal("100", RequiredString(body, "stamina_recovery_precious_coin_num"));
        }
    }

    [Theory]
    [InlineData("/api", LargeRecoveryItemId, 100)]
    [InlineData("/api", 1000005, 214)]
    [InlineData("/api", 1000006, 129)]
    [InlineData("/api0000", LargeRecoveryItemId, 100)]
    [InlineData("/api0000", 1000005, 214)]
    [InlineData("/api0000", 1000006, 129)]
    public async Task NativeMixedRecoveryOverfillsRankCapAndPersistsAcrossReplayAndApplicationRebuild(
        string prefix, int itemId, int recoveryAmount)
    {
        await using var scope = await PostgresStaminaEndpointScope.CreateAsync();
        string deviceUuid;
        string operationId;
        string firstBodyJson;
        long userId;

        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol, prefix);
            deviceUuid = session.DeviceUuid;
            operationId = $"postgres-stamina-endpoint-{Guid.NewGuid():N}";
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            await scope.SeedItemAsync(userId, itemId, 1);
            await scope.SetStaminaAsync(userId, 11, 0);

            var first = await protocol.PostEncryptedAsync(
                $"{prefix}/user/stamina_recover",
                session.CryptoKey,
                NativeMixedRecoveryRequest(session, itemId),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            firstBodyJson = protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString();
            var firstBody = JsonNode.Parse(firstBodyJson)!.AsObject();
            Assert.False(firstBody["updated_user_data"]!.AsObject().ContainsKey("user_units"));
            Assert.Equal("11", RequiredString(firstBody, "before_stamina"));
            Assert.Equal((11 + recoveryAmount).ToString(CultureInfo.InvariantCulture), RequiredString(firstBody, "stamina"));
            Assert.Equal(
                (11 + recoveryAmount).ToString(CultureInfo.InvariantCulture),
                RequiredString(firstBody["updated_user_data"]!["user_status"]!.AsObject(), "stamina"));
            var exhausted = Assert.Single(
                firstBody["updated_user_data"]!["user_items"]!.AsArray(),
                item => RequiredString(item!.AsObject(), "item_id") ==
                    itemId.ToString(CultureInfo.InvariantCulture));
            Assert.Equal("0", exhausted!["item_num"]!.GetValue<string>());

            // A pre-fix receipt carried the whole roster with empty skill lists.
            // Replaying it must preserve the client's learned skills and not spend again.
            var legacy = firstBody.DeepClone().AsObject();
            legacy["updated_user_data"]!["user_units"] = new JsonArray(new JsonObject
                { ["unit_id"] = "101", ["skills"] = new JsonArray() });
            await using (var connection = new NpgsqlConnection(scope.ConnectionString))
            {
                await connection.OpenAsync();
                await using var query = new NpgsqlCommand("UPDATE player_stamina_recovery_operations SET response_json=@response " +
                    "WHERE user_id=@user_id AND operation_id=@operation", connection);
                query.Parameters.AddWithValue("response", legacy.ToJsonString());
                query.Parameters.AddWithValue("user_id", userId);
                query.Parameters.AddWithValue("operation", operationId);
                Assert.Equal(1, await query.ExecuteNonQueryAsync());
            }

            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/user/stamina_recover",
                session.CryptoKey,
                NativeMixedRecoveryRequest(session, itemId),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                firstBodyJson,
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var conflict = await protocol.PostEncryptedAsync(
                $"{prefix}/user/stamina_recover_item",
                session.CryptoKey,
                new JsonObject
                {
                    ["itemId"] = RecoveryItemId,
                    ["itemNum"] = 2
                },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
            Assert.Equal(
                "operation_conflict",
                RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(rebuiltProtocol, prefix, deviceUuid);
        var replayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/user/stamina_recover",
            reauthenticated.CryptoKey,
            NativeMixedRecoveryRequest(reauthenticated, itemId),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replayAfterRebuild.StatusCode);
        Assert.Equal(
            firstBodyJson,
            rebuiltProtocol.DecryptResponseBody(
                replayAfterRebuild,
                reauthenticated.CryptoKey).ToJsonString());

        var preload = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var preloadBody = rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey);
        Assert.Equal((11 + recoveryAmount).ToString(CultureInfo.InvariantCulture), RequiredString(preloadBody["user_status"]!.AsObject(), "stamina"));
        Assert.DoesNotContain(
            preloadBody["user_items"]!.AsArray(),
            item => RequiredString(item!.AsObject(), "item_id") ==
                itemId.ToString(CultureInfo.InvariantCulture));

        Assert.Equal(11 + recoveryAmount, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = @source_kind;",
            userId,
            StaminaRecoveryPolicy.Operation));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stamina_recovery_operations WHERE user_id = @user_id;",
            userId));
    }

    [Fact]
    public async Task EncryptedRecoveryPersistsTerminalFailuresAndRejectsInvalidRequests()
    {
        await using var scope = await PostgresStaminaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedItemAsync(userId, RecoveryItemId, 1);
        await scope.SetStaminaAsync(
            userId,
            StaminaRecoveryPolicy.ManualRecoveryStaminaLimit,
            0);

        const string fullOperation = "postgres-stamina-full-operation";
        var full = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            RecoveryRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: fullOperation);
        AssertFailure(full, StaminaRecoveryPolicy.StaminaFullErrorCode, "体力已满");

        await scope.SetStaminaAsync(userId, 90, 0);
        var fullReplay = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            RecoveryRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: fullOperation);
        AssertFailure(fullReplay, StaminaRecoveryPolicy.StaminaFullErrorCode, "体力已满");

        var unsupported = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = 9999999,
                ["itemNum"] = 1
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "postgres-stamina-unsupported-operation");
        AssertFailure(
            unsupported,
            StaminaRecoveryPolicy.UnsupportedErrorCode,
            "尚不支持");

        var insufficient = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = RecoveryItemId,
                ["itemNum"] = 2
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "postgres-stamina-insufficient-operation");
        AssertFailure(
            insufficient,
            StaminaRecoveryPolicy.ItemNotOwnedErrorCode,
            "没有足够");

        var forged = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            RecoveryRequest(),
            session.UserId,
            session.AccessToken,
            $"forged-{Guid.NewGuid():N}",
            operationId: "postgres-stamina-forged-operation");
        AssertFailure(forged, "unauthorized", "登录会话已失效");

        // An unknown key is not malformed — the route reads the properties it
        // knows and ignores the rest. Omitting one it needs is.
        var malformed = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            new JsonObject
            {
                ["itemId"] = RecoveryItemId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "postgres-stamina-malformed-operation");
        AssertFailure(malformed, "invalid_stamina_recovery_item_body", "必须包含");

        Assert.Equal(90, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.ReadItemAmountAsync(userId, RecoveryItemId));
        Assert.Equal(3, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stamina_recovery_operations WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = @source_kind;",
            userId,
            StaminaRecoveryPolicy.Operation));
    }

    [Fact]
    public async Task EncryptedRecoveryClampsAt9999AndRejectsAnotherUseWithoutSpending()
    {
        await using var scope = await PostgresStaminaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedItemAsync(userId, RecoveryItemId, 2);
        await scope.SetStaminaAsync(userId, 9995, 0);

        var nearLimit = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover_item",
            session.CryptoKey,
            RecoveryRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "postgres-stamina-near-manual-limit");
        Assert.Equal(HttpStatusCode.OK, nearLimit.StatusCode);
        var nearLimitBody = protocol.DecryptResponseBody(nearLimit, session.CryptoKey);
        Assert.Equal("9995", RequiredString(nearLimitBody, "before_stamina"));
        Assert.Equal("9999", RequiredString(nearLimitBody, "stamina"));
        Assert.Equal(9999, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.ReadItemAmountAsync(userId, RecoveryItemId));

        var full = await protocol.PostEncryptedAsync(
            "/api0000/user/stamina_recover_item",
            session.CryptoKey,
            RecoveryRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "postgres-stamina-at-manual-limit");
        AssertFailure(full, StaminaRecoveryPolicy.StaminaFullErrorCode, "体力已满");
        Assert.Equal(9999, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.ReadItemAmountAsync(userId, RecoveryItemId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = @source_kind;",
            userId,
            StaminaRecoveryPolicy.Operation));
    }

    [Fact]
    public async Task EncryptedRecoveryRollsBackAllStateWhenStaminaWriteFails()
    {
        await using var scope = await PostgresStaminaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await scope.SeedItemAsync(userId, RecoveryItemId, 1);
        await scope.SetStaminaAsync(userId, 94, 0);

        const string operationId = "postgres-stamina-rollback-operation";
        var trigger = await scope.InstallStaminaUpdateFailureAsync();
        ProtocolHttpResponse? failedResponse = null;
        Exception? failure = null;
        try
        {
            try
            {
                failedResponse = await protocol.PostEncryptedAsync(
                    "/api/user/stamina_recover_item",
                    session.CryptoKey,
                    RecoveryRequest(),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: operationId);
            }
            catch (Exception exception)
            {
                failure = exception;
            }
        }
        finally
        {
            await scope.RemoveStaminaUpdateFailureAsync(trigger);
        }

        Assert.True(
            failure is not null || failedResponse?.StatusCode == HttpStatusCode.InternalServerError,
            "The injected database failure must be observable as a failed HTTP request.");
        Assert.Equal(94, await scope.ReadStaminaAsync(userId));
        Assert.Equal(1, await scope.ReadItemAmountAsync(userId, RecoveryItemId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stamina_recovery_operations WHERE user_id = @user_id;",
            userId));
        Assert.Equal(0, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = @source_kind;",
            userId,
            StaminaRecoveryPolicy.Operation));

        var retry = await protocol.PostEncryptedAsync(
            "/api/user/stamina_recover_item",
            session.CryptoKey,
            RecoveryRequest(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        Assert.Equal("104", RequiredString(
            protocol.DecryptResponseBody(retry, session.CryptoKey),
            "stamina"));
        Assert.Equal(0, await scope.ReadItemAmountAsync(userId, RecoveryItemId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_stamina_recovery_operations WHERE user_id = @user_id;",
            userId));
    }

    private static JsonObject RecoveryRequest() =>
        new()
        {
            ["itemId"] = RecoveryItemId,
            ["itemNum"] = 1
        };

    private static JsonObject NativeMixedRecoveryRequest(
        SessionCredentials session,
        int itemId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["items"] = new JsonArray
            {
                new JsonObject
                {
                    ["item_id"] = itemId,
                    ["item_num"] = 1
                }
            },
            ["recover_count_by_precious_coin"] = 0
        };

    private static void AssertFailure(
        ProtocolHttpResponse response,
        string expectedCode,
        string expectedMessagePart)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal(expectedCode, RequiredString(error, "code"));
        Assert.Contains(expectedMessagePart, RequiredString(error, "mes"));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-stamina-endpoint-{Guid.NewGuid():N}";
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
        string uuid)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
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

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresStaminaEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresStaminaEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresStaminaEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_stamina_endpoint_{Guid.NewGuid():N}";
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
                return new PostgresStaminaEndpointScope(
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

        public WebApplicationFactory<Program> CreateFactory() =>
            new PostgresStaminaEndpointFactory(ConnectionString);

        public async Task SeedItemAsync(long userId, int itemId, long amount)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:LostFlag"] = ConnectionString
                })
                .Build();
            var assets = new PostgresPlayerAssetStore(configuration);
            await assets.InitializeAsync(CancellationToken.None);
            var operationId = $"postgres-stamina-endpoint-seed-{Guid.NewGuid():N}";
            var result = await assets.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    operationId,
                    operationId,
                    "stamina_endpoint_test_seed",
                    itemId,
                    [new PlayerAssetMutation(
                        StaminaRecoveryPolicy.ItemAssortmentType,
                        itemId,
                        amount)],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
        }

        public async Task SetStaminaAsync(long userId, int currentStamina, int reservedStamina)
        {
            const string sql =
                """
                INSERT INTO player_battle_stamina
                    (user_id, max_stamina, current_stamina, reserved_stamina)
                VALUES
                    (@user_id, 100, @current_stamina, @reserved_stamina)
                ON CONFLICT (user_id) DO UPDATE SET
                    current_stamina = EXCLUDED.current_stamina,
                    reserved_stamina = EXCLUDED.reserved_stamina;
                """;
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("current_stamina", currentStamina);
            command.Parameters.AddWithValue("reserved_stamina", reservedStamina);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<int> ReadStaminaAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT current_stamina FROM player_battle_stamina WHERE user_id = @user_id;",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public async Task<long> ReadItemAmountAsync(long userId, int itemId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                """
                SELECT COALESCE(amount, 0)
                FROM player_asset_balances
                WHERE user_id = @user_id AND assortment_type = @assortment_type AND asset_id = @asset_id;
                """,
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("assortment_type", StaminaRecoveryPolicy.ItemAssortmentType);
            command.Parameters.AddWithValue("asset_id", itemId);
            return Convert.ToInt64(await command.ExecuteScalarAsync() ?? 0L, CultureInfo.InvariantCulture);
        }

        public async Task<int> CountAsync(string sql, long userId, string? sourceKind = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            if (sourceKind is not null)
            {
                command.Parameters.AddWithValue("source_kind", sourceKind);
            }

            return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        public async Task<StaminaUpdateFailureTrigger> InstallStaminaUpdateFailureAsync()
        {
            var suffix = Guid.NewGuid().ToString("N");
            var functionName = $"lf_fail_stamina_{suffix}";
            var triggerName = $"lf_fail_stamina_trigger_{suffix}";
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"""
                CREATE FUNCTION "{functionName}"() RETURNS trigger
                LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'intentional stamina endpoint rollback';
                END;
                $$;
                CREATE TRIGGER "{triggerName}"
                BEFORE UPDATE ON player_battle_stamina
                FOR EACH ROW EXECUTE FUNCTION "{functionName}"();
                """,
                connection);
            await command.ExecuteNonQueryAsync();
            return new StaminaUpdateFailureTrigger(functionName, triggerName);
        }

        public async Task RemoveStaminaUpdateFailureAsync(StaminaUpdateFailureTrigger trigger)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP TRIGGER IF EXISTS \"{trigger.TriggerName}\" ON player_battle_stamina; DROP FUNCTION IF EXISTS \"{trigger.FunctionName}\"();",
                connection);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync() =>
            await DropSchemaAsync(schemaConnectionString, schemaName);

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

    private sealed record StaminaUpdateFailureTrigger(
        string FunctionName,
        string TriggerName);

    private sealed class PostgresStaminaEndpointFactory(string connectionString) :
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

        }
    }
}
