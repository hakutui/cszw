using System.Globalization;
using System.Net;
using System.Net.Http.Json;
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

public sealed class PostgresPresentboxEndpointIntegrationTests
{

    private const int FreeCoinAssortmentType = 1002;
    private const long DeliveryAmount = 50;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OverflowOriginalCanBeListedAndClaimedAfterFullBagRetry(string prefix)
    {
        await using var scope=await PostgresPresentboxEndpointScope.CreateAsync();
        using var factory=scope.CreateFactory();
        using var client=factory.CreateClient();
        var protocol=new ProtocolTestClient(client);
        var session=await EstablishSessionAsync(protocol,prefix);
        var user=long.Parse(session.UserId,CultureInfo.InvariantCulture);
        await using var c=new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using(var seed=new NpgsqlCommand("""
            INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at)
            SELECT @u,31006,0,1,0,0,'2026-01-01Z'::timestamptz,'2026-01-01Z'::timestamptz
            FROM generate_series(1,3000);
            """,c))
        {seed.Parameters.AddWithValue("u",user);await seed.ExecuteNonQueryAsync();}
        PlayerEquipmentRecord original;
        await using(var t=await c.BeginTransactionAsync())
        {
            original=await PostgresPlayerEquipmentStore.InsertAsync(c,t,user,31006,DateTimeOffset.UtcNow.AddMinutes(-1),default);
            await t.CommitAsync();
        }
        var listed=await protocol.PostEncryptedAsync($"{prefix}/presentbox/get_inbox_list",session.CryptoKey,
            new JsonObject{["offset"]=0,["is_asc"]=0},session.UserId,session.AccessToken,session.SessionId);
        Assert.Equal(HttpStatusCode.OK,listed.StatusCode);
        var list=protocol.DecryptResponseBody(listed,session.CryptoKey);
        var gift=Assert.Single(list["user_presents"]!.AsArray())!;
        var slot=int.Parse(gift["slot_id"]!.GetValue<string>(),CultureInfo.InvariantCulture);
        var body=new JsonObject{["slots"]=new JsonArray(slot),["posted_time_latest"]=gift["posted_time"]!.GetValue<string>()};
        var operation="cap-endpoint-"+Guid.NewGuid().ToString("N");
        var full=await protocol.PostEncryptedAsync($"{prefix}/presentbox/receive",session.CryptoKey,body,
            session.UserId,session.AccessToken,session.SessionId,operationId:operation);
        Assert.Equal(HttpStatusCode.OK,full.StatusCode);
        var fullBody=protocol.DecryptResponseBody(full,session.CryptoKey);
        Assert.Empty(fullBody["received_slots"]!.AsArray());
        Assert.Equal(slot.ToString(),Assert.Single(fullBody["ignored_slots"]!.AsArray())!.GetValue<string>());
        Assert.Equal(1,await scope.CountForUserAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='pending'",user));
        // Fixture removes a separate unreferenced mirror; the retained original remains intact.
        await using(var free=new NpgsqlCommand("DELETE FROM player_equipments WHERE auth_id=(SELECT MIN(auth_id) FROM player_equipments WHERE user_id=@u AND warehouse_id IS NULL)",c))
        {free.Parameters.AddWithValue("u",user);Assert.Equal(1,await free.ExecuteNonQueryAsync());}
        var received=await protocol.PostEncryptedAsync($"{prefix}/presentbox/receive",session.CryptoKey,
            JsonNode.Parse(body.ToJsonString())!.AsObject(),session.UserId,session.AccessToken,session.SessionId,operationId:operation);
        Assert.Equal(HttpStatusCode.OK,received.StatusCode);
        var response=protocol.DecryptResponseBody(received,session.CryptoKey);
        Assert.Equal(original.AuthId.ToString(),Assert.Single(response["user_equipments"]!.AsArray())!["auth_id"]!.GetValue<string>());
        Assert.Equal(3000,await scope.CountForUserAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND warehouse_id IS NULL",user));
        Assert.Equal(1,await scope.CountForUserAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND state='received'",user));
    }

    private static object DeliveryPayload(long userId, string deliveryKey, long amount) =>
        new
        {
            gameUserId = userId,
            deliveryKey,
            assortmentType = FreeCoinAssortmentType,
            assetId = 0,
            amount,
            message = "Maintenance compensation",
            reason = "postgres endpoint integration"
        };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-presentbox-endpoint-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(
            auth.Envelope["header"]!.AsObject(),
            "access_token");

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
        var accessToken = RequiredString(
            auth.Envelope["header"]!.AsObject(),
            "access_token");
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

    private sealed class PostgresPresentboxEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresPresentboxEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresPresentboxEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_presentbox_endpoint_{Guid.NewGuid():N}";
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
                return new PostgresPresentboxEndpointScope(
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
            new PostgresPresentboxEndpointFactory(ConnectionString);

        public async Task<long> ReadFreeCoinAsync(long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COALESCE((SELECT amount FROM player_asset_balances WHERE user_id = @user_id AND assortment_type = 1002 AND asset_id = 0), 0);",
                connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt64(
                await command.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture);
        }

        public async Task<int> CountForUserAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture);
        }

        public async Task<int> CountAuditAsync(int slotId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "SELECT COUNT(*) FROM audit_events WHERE action = 'reward.delivered' AND object_type = 'presentbox_delivery' AND object_id = @object_id;",
                connection);
            command.Parameters.AddWithValue(
                "object_id",
                slotId.ToString(CultureInfo.InvariantCulture));
            return Convert.ToInt32(
                await command.ExecuteScalarAsync(),
                CultureInfo.InvariantCulture);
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

    private sealed class PostgresPresentboxEndpointFactory(string connectionString) :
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
