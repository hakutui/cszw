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
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMissionRewardEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionCompletionAndClaimPersistAcrossReplayAndApplicationRebuild(
        string prefix)
    {
        await using var scope = await PostgresMissionEndpointScope.CreateAsync();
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
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            await CompleteFirstStageAsync(protocol, prefix, session);
            var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
            var assetsBeforeClaim = await settlement.GetAssetsAsync(
                userId,
                CancellationToken.None);
            var ledgerBeforeClaim = await settlement.ListAssetLedgerAsync(
                userId,
                CancellationToken.None);

            var listed = await protocol.PostEncryptedAsync(
                $"{prefix}/mission/list",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
            var listedBody = protocol.DecryptResponseBody(listed, session.CryptoKey);
            Assert.Equal(
                new[] { "2", "1", "1" },
                listedBody["missions"]!["normal_missions"]!.AsArray()
                    .Select(row => row!["status"]!.GetValue<string>()));

            operationId = $"postgres-mission-endpoint-{Guid.NewGuid():N}";
            var first = await protocol.PostEncryptedAsync(
                $"{prefix}/mission/reward_gain",
                session.CryptoKey,
                VictoryMissionRequest(),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            firstBodyJson = protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString();
            var firstBody = JsonNode.Parse(firstBodyJson)!.AsObject();
            Assert.Equal(
                new[] { "20011" },
                firstBody["user_missions"]!.AsArray()
                    .Select(row => row!["mission_id"]!.GetValue<string>()));
            Assert.Equal("3", firstBody["user_missions"]![0]!["status"]!.GetValue<string>());
            Assert.All(
                firstBody["rewards"]!.AsArray(),
                reward => Assert.Equal("0", reward!["added_num"]!.GetValue<string>()));

            Assert.True(
                JsonNode.DeepEquals(
                    JsonSerializerNode(assetsBeforeClaim),
                    JsonSerializerNode(await settlement.GetAssetsAsync(
                        userId,
                        CancellationToken.None))));
            Assert.Equal(
                ledgerBeforeClaim,
                await settlement.ListAssetLedgerAsync(userId, CancellationToken.None));

            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/mission/reward_gain",
                session.CryptoKey,
                new JsonObject
                {
                    ["mission_ids"] = new JsonArray(20011)
                },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                firstBodyJson,
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            var duplicate = await protocol.PostEncryptedAsync(
                $"{prefix}/mission/reward_gain",
                session.CryptoKey,
                new JsonObject { ["mission_ids"] = new JsonArray(20011) },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: $"postgres-mission-duplicate-{Guid.NewGuid():N}");
            Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
            Assert.Equal(
                MissionRewardClaimPolicy.AlreadyClaimedErrorCode,
                RequiredString(duplicate.Envelope["error"]!.AsObject(), "code"));
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(rebuiltProtocol, prefix, deviceUuid);

        var replayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            reauthenticated.CryptoKey,
            VictoryMissionRequest(),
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

        var listedAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, listedAfterRebuild.StatusCode);
        var listedAfterRebuildBody = rebuiltProtocol.DecryptResponseBody(
            listedAfterRebuild,
            reauthenticated.CryptoKey);
        Assert.Equal(
            new[] { "3", "1", "1" },
            listedAfterRebuildBody["missions"]!["normal_missions"]!.AsArray()
                .Select(row => row!["status"]!.GetValue<string>()));

        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM mission_reward_claims WHERE user_id = @user_id;",
            userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = @route;",
            userId,
            route: MissionRewardClaimPolicy.OperationRoute));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = @route AND state = 'completed';",
            userId,
            route: MissionRewardClaimPolicy.OperationRoute));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = @route AND state = 'failed';",
            userId,
            route: MissionRewardClaimPolicy.OperationRoute));
    }

    private static JsonObject VictoryMissionRequest() =>
        new()
        {
            ["mission_ids"] = new JsonArray(20011)
        };

    private static JsonNode JsonSerializerNode(object value) =>
        JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(value))!;

    private static async Task CompleteFirstStageAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var start = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_start",
            session.CryptoKey,
            BattleStartRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var finish = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/battle_finish",
            session.CryptoKey,
            BattleFinishRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBody = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal("1", finishBody["is_first_clear"]!.GetValue<string>());
        Assert.Equal(
            new[] { "50", "0", "0" },
            finishBody["stage_mission_statuses"]!.AsArray()
                .Select(status => status!.GetValue<string>()));
    }

    private static JsonObject BattleStartRequest(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = FirstNormalStageSettlementPolicy.StageId,
            ["deck"] = new JsonArray
            {
                BattleDeckPosition(1, 101),
                BattleDeckPosition(3, 201)
            },
            ["prologue_unit_id"] = 101
        };

    private static JsonObject BattleDeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray
            {
                new JsonObject { ["slot"] = 1, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 2, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 3, ["auth_id"] = 0 },
                new JsonObject { ["slot"] = 4, ["auth_id"] = 0 }
            },
            ["mercenary"] = null
        };

    private static JsonObject BattleFinishRequest(SessionCredentials session) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray
            {
                new JsonObject
                {
                    ["unit_id"] = 101,
                    ["pos"] = 1,
                    ["hp"] = 288,
                    ["life"] = 0
                },
                new JsonObject
                {
                    ["unit_id"] = 201,
                    ["pos"] = 3,
                    ["hp"] = 336,
                    ["life"] = 0
                }
            },
            ["enemies"] = new JsonArray
            {
                new JsonObject { ["pos"] = 1, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }
            },
            ["summoned_units"] = new JsonArray()
        };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-mission-endpoint-{Guid.NewGuid():N}";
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

    private sealed class PostgresMissionEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresMissionEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresMissionEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_mission_endpoint_{Guid.NewGuid():N}";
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
                return new PostgresMissionEndpointScope(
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
            new PostgresMissionEndpointFactory(ConnectionString);

        public async Task<int> CountAsync(
            string sql,
            long userId,
            string? route = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            if (route is not null)
            {
                command.Parameters.AddWithValue("route", route);
            }

            return Convert.ToInt32(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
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

    private sealed class PostgresMissionEndpointFactory(string connectionString) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.ReleaseCandidate.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting(
                "Quest:PublishedStageIds:0",
                FirstNormalStageSettlementPolicy.StageId.ToString(CultureInfo.InvariantCulture));
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

        }
    }
}
