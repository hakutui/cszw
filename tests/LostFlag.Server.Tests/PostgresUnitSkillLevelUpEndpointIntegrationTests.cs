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

public sealed class PostgresUnitSkillLevelUpEndpointIntegrationTests
{
    [Fact]
    public async Task EncryptedSkillLevelUpPersistsAcrossReplayAndApplicationRebuild()
    {
        await using var scope = await PostgresSkillEndpointScope.CreateAsync();
        const string operationId = "postgres-skill-endpoint-operation-001";
        var request = BuildSkillRequest();
        string deviceUuid;
        string firstResponseJson;
        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            var session = await EstablishSessionAsync(protocol);
            deviceUuid = session.DeviceUuid;
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
            var seed = await assets.TransactAsync(
                new PlayerAssetTransactionCommand(
                    userId,
                    "postgres-skill-endpoint-seed-001",
                    "postgres-skill-endpoint-seed-fingerprint-001",
                    "postgres_skill_endpoint_test_seed",
                    1,
                    [
                        new PlayerAssetMutation(
                            FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                            0,
                            480)
                    ],
                    "{}",
                    DateTimeOffset.UtcNow),
                CancellationToken.None);
            Assert.Equal(PlayerAssetTransactionStatus.Completed, seed.Status);

            var first = await protocol.PostEncryptedAsync(
                "/api/unit/skill_level_up",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
            firstResponseJson = firstBody.ToJsonString();
            Assert.Equal("0", firstBody["user_status"]!["skill_point"]!.GetValue<string>());
            AssertSkillLevel(firstBody["user_units"]!.AsArray(), "1", "3");

            var replay = await protocol.PostEncryptedAsync(
                "/api/unit/skill_level_up",
                session.CryptoKey,
                request,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                firstBody.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            var afterReplay = await assets.GetAssetsAsync(userId, CancellationToken.None);
            Assert.Equal(0, afterReplay.SkillPoints);
            Assert.Equal(
                1,
                await scope.CountAsync(
                    "SELECT COUNT(*) FROM player_unit_skill_level_up_operations " +
                    "WHERE user_id = @user_id;",
                    userId));
            Assert.Equal(
                1,
                await scope.CountAsync(
                    "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'unit_skill_level_up';",
                    userId));
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(rebuiltProtocol, deviceUuid);
        var preload = await rebuiltProtocol.PostEncryptedAsync(
            "/api/user/preload",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var preloadBody = rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey);
        Assert.Equal("0", preloadBody["user_status"]!["skill_point"]!.GetValue<string>());
        AssertSkillLevel(preloadBody["user_units"]!.AsArray(), "1", "3");

        var rebuiltReplay = await rebuiltProtocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            reauthenticated.CryptoKey,
            JsonNode.Parse(request.ToJsonString())!.AsObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, rebuiltReplay.StatusCode);
        Assert.Equal(
            firstResponseJson,
            rebuiltProtocol.DecryptResponseBody(rebuiltReplay, reauthenticated.CryptoKey)
                .ToJsonString());
        var rebuiltUserId = long.Parse(reauthenticated.UserId, CultureInfo.InvariantCulture);
        Assert.Equal(
            1,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_unit_skill_level_up_operations " +
                "WHERE user_id = @user_id;",
                rebuiltUserId));
        Assert.Equal(
            1,
            await scope.CountAsync(
                "SELECT COUNT(*) FROM player_asset_ledger " +
                "WHERE user_id = @user_id AND source_kind = 'unit_skill_level_up';",
                rebuiltUserId));
    }

    private static JsonObject BuildSkillRequest() =>
        new()
        {
            ["unit_id"] = 101,
            ["unit_skills"] = new JsonArray
            {
                new JsonObject
                {
                    ["learning_type"] = 0,
                    ["skill_slot"] = 1,
                    ["use_skill_pt"] = 480,
                    ["before_level"] = 1,
                    ["after_level"] = 3
                }
            }
        };

    private static void AssertSkillLevel(JsonArray units, string slot, string level)
    {
        var unit = Assert.Single(
            units,
            node => node!["unit_id"]!.GetValue<string>() == "101");
        var skill = Assert.Single(
            unit!["skills"]!.AsArray(),
            node => node!["slot"]!.GetValue<string>() == slot);
        Assert.Equal("400010101", skill!["skill_id"]!.GetValue<string>());
        Assert.Equal(level, skill["skill_level"]!.GetValue<string>());
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol)
    {
        var uuid = $"postgres-skill-endpoint-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var create = await protocol.PostEncryptedAsync(
            "/api/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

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

    private static async Task<SessionCredentials> ReauthenticateAsync(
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

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresSkillEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresSkillEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresSkillEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_skill_endpoint_{Guid.NewGuid():N}";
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
                return new PostgresSkillEndpointScope(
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
            new PostgresSkillEndpointFactory(ConnectionString);

        public async Task<int> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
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

    private sealed class PostgresSkillEndpointFactory(string connectionString) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Unit:EnableSkillLevelUp", "true");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");

        }
    }
}
