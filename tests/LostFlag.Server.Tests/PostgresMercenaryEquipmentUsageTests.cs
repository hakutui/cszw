using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenaryEquipmentUsageTests
{
    [Theory]
    [InlineData("/api", "equipment/sale", "equipment_sale_equipped")]
    [InlineData("/api0000", "equipment/sale", "equipment_sale_equipped")]
    [InlineData("/api", "equipment/enhance", "equipment_enhance_material_equipped")]
    [InlineData("/api0000", "equipment/enhance", "equipment_enhance_material_equipped")]
    [InlineData("/api", "equipment/extend", "equipment_extend_material_equipped")]
    [InlineData("/api0000", "equipment/extend", "equipment_extend_material_equipped")]
    [InlineData("/api", "warehouse/stock", "warehouse_equipment_equipped")]
    [InlineData("/api0000", "warehouse/stock", "warehouse_equipment_equipped")]
    public async Task SupportEquipmentIsProtectedUntilCleared(
        string prefix, string route, string expectedError)
    {
        await using var scope = await SupportEquipmentScope.CreateAsync();
        using var factory = new SupportEquipmentFactory(scope.ConnectionString);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var ids = await scope.SeedSupportAsync(userId);
        var request = BuildRequest(route, userId, ids);
        var ledgerBefore = await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;", userId);

        Task<ProtocolHttpResponse> PostAsync(string operationId) => protocol.PostEncryptedAsync(
            $"{prefix}/{route}", session.CryptoKey, request.DeepClone().AsObject(),
            session.UserId, session.AccessToken, session.SessionId, operationId: operationId);

        var rejected = await PostAsync("support-protected");
        MirrorErrorAssertions.Rejected(rejected);
        Assert.Equal(expectedError, MirrorErrorAssertions.Reason(rejected));
        Assert.Equal(3, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id " +
            "AND sold_at IS NULL AND consumed_at IS NULL AND warehouse_id IS NULL " +
            "AND level = 1 AND exp = 0 AND extended_count = 0;", userId));
        Assert.Equal(ledgerBefore, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id;", userId));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT (SELECT COUNT(*) FROM equipment_sale_orders WHERE user_id = @user_id) + " +
            "(SELECT COUNT(*) FROM equipment_enhancement_v2_orders WHERE user_id = @user_id) + " +
            "(SELECT COUNT(*) FROM equipment_extension_orders WHERE user_id = @user_id);", userId));

        // A fixture removes the persisted support reference; this is NOT save/list or device acceptance.
        await scope.ExecuteAsync("DELETE FROM player_mercenary_supports WHERE user_id = @user_id;", userId);
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_mercenary_support_equipments WHERE user_id = @user_id;", userId));
        var oldFailure = await PostAsync("support-protected");
        MirrorErrorAssertions.Rejected(oldFailure);
        Assert.Equal(expectedError, MirrorErrorAssertions.Reason(oldFailure));

        var completed = await PostAsync("support-cleared");
        Assert.Equal(HttpStatusCode.OK, completed.StatusCode);
        var completedBody = protocol.DecryptResponseBody(completed, session.CryptoKey);
        var replay = await PostAsync("support-cleared");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(completedBody, protocol.DecryptResponseBody(replay, session.CryptoKey)));
        var stateCheck = route switch
        {
            "equipment/sale" => "auth_id = @auth_id AND sold_at IS NOT NULL",
            "warehouse/stock" => "auth_id = @auth_id AND warehouse_id = 1",
            _ => "auth_id = @auth_id AND consumed_at IS NOT NULL"
        };
        Assert.Equal(1, await scope.ScalarAsync(
            $"SELECT COUNT(*) FROM player_equipments WHERE user_id = @user_id AND {stateCheck};",
            userId, ids[1]));
    }

    private static JsonObject BuildRequest(string route, long userId, int[] ids)
    {
        if (route == "warehouse/stock")
            return new JsonObject { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(ids[1]) };
        if (route == "equipment/sale")
            return new JsonObject
            {
                ["user_id"] = userId, ["auth_ids"] = new JsonArray(ids[1]),
                ["growth_equipment_info"] = new JsonArray()
            };
        var body = new JsonObject
        {
            ["user_id"] = userId, ["base_auth_id"] = ids[0],
            ["material_auth_ids"] = new JsonArray(ids[1], ids[2]),
            ["growth_equipment_info"] = new JsonArray()
        };
        if (route == "equipment/extend") body["extended_count"] = 1;
        return body;
    }

    private sealed record Session(string UserId, string CryptoKey, string AccessToken, string SessionId);

    private static async Task<Session> EstablishSessionAsync(ProtocolTestClient protocol, string prefix)
    {
        var uuid = $"support-equipment-test-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = body["user_id"]!.GetValue<string>();
        var key = body["crypto_key"]!.GetValue<string>();
        var access = auth.Envelope["header"]!["access_token"]!.GetValue<string>();
        var create = await protocol.PostEncryptedAsync($"{prefix}/user/create", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid }, userId, access);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", key,
            new JsonObject { ["uuid"] = uuid }, userId, access);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return new Session(userId, key, login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            protocol.DecryptResponseBody(login, key)["user_login"]!["session_id"]!.GetValue<string>());
    }

    private sealed class SupportEquipmentFactory(string connectionString) : WebApplicationFactory<Program>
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

    private sealed class SupportEquipmentScope(string setupConnection, string schema, string connectionString)
        : IAsyncDisposable
    {
        public string ConnectionString { get; } = connectionString;

        public static async Task<SupportEquipmentScope> CreateAsync()
        {
            var setupDb = PostgresTestEnvironment.RequireConnectionString();
            var schema = $"lostflag_support_equipment_{Guid.NewGuid():N}";
            var connectionString = new NpgsqlConnectionStringBuilder(setupDb)
                { SearchPath = schema, ApplicationName = schema }.ConnectionString;
            var scope = new SupportEquipmentScope(setupDb, schema, connectionString);
            try
            {
                await using var connection = new NpgsqlConnection(setupDb);
                await connection.OpenAsync();
                await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection);
                await create.ExecuteNonQueryAsync();
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                return scope;
            }
            catch { await scope.DisposeAsync(); throw; }
        }

        public async Task<int[]> SeedSupportAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync();
            var ids = new int[3];
            for (var index = 0; index < ids.Length; index++)
            {
                await using var insert = new NpgsqlCommand(
                    "INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) " +
                    "VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;", connection, transaction);
                insert.Parameters.AddWithValue("user_id", userId);
                ids[index] = Convert.ToInt32(await insert.ExecuteScalarAsync());
            }
            // Explicit persistence fixture: native support /start remains a separate unfinished task.
            await using var support = new NpgsqlCommand(
                "INSERT INTO player_mercenary_supports(user_id,mercenary_id,unit_id,revision,updated_at) " +
                "SELECT @user_id,1,unit_id,@revision,NOW() FROM player_units " +
                "WHERE user_id = @user_id ORDER BY unit_id LIMIT 1; " +
                "INSERT INTO player_mercenary_support_equipments(user_id,mercenary_id,slot,equipment_auth_id) " +
                "VALUES(@user_id,1,1,@auth_id);", connection, transaction);
            support.Parameters.AddWithValue("user_id", userId);
            support.Parameters.AddWithValue("revision", MercenarySupportPolicy.Revision);
            support.Parameters.AddWithValue("auth_id", ids[1]);
            Assert.Equal(2, await support.ExecuteNonQueryAsync());
            await transaction.CommitAsync();
            return ids;
        }

        public async Task<long> ScalarAsync(string sql, long userId, int authId = 0)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("auth_id", authId);
            return Convert.ToInt64(await command.ExecuteScalarAsync());
        }

        public async Task ExecuteAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            await command.ExecuteNonQueryAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await using var connection = new NpgsqlConnection(setupConnection);
            await connection.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;", connection);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
