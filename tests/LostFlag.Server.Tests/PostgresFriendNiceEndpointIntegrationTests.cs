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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

/// <summary>Disposable-PostgreSQL acceptance coverage for friend-nice-local/v1.</summary>
public sealed class PostgresFriendNiceEndpointIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NiceSendIsDirectionalIdempotentAndBoundedByTheTokyoBusinessDay(string prefix)
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 1, 1, 19, 59, 0, TimeSpan.Zero));
        await using var scope = await NiceScope.CreateAsync();
        using var factory = scope.CreateFactory(clock, new FriendNiceRules(1, 2));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "nice-send-a");
        var b = await EstablishSessionAsync(protocol, prefix, "nice-send-b");
        var c = await EstablishSessionAsync(protocol, prefix, "nice-send-c");
        var assetsBefore = await scope.AssetLedgerCountAsync();

        await MakeFriendsAsync(protocol, prefix, a, b);
        var first = await NiceAsync(protocol, prefix, a, b.UserId, "nice-first");
        var firstBody = RequireNiceSuccess(protocol, first, a);
        AssertNiceResponse(firstBody, b.UserId);
        Assert.Equal(1, await scope.NiceCountAsync(b.UserId));
        AssertHistory(RequireHistorySuccess(protocol, await HistoryAsync(protocol, prefix, a), a),
            total: 0, friendCount: 1, requestCount: 0, limit: 0);

        var headerlessRepeat = await NiceAsync(protocol, prefix, a, b.UserId);
        AssertNiceResponse(RequireNiceSuccess(protocol, headerlessRepeat, a), b.UserId);
        Assert.Equal(1, await scope.NiceCountAsync(b.UserId));

        var conflict = await NiceAsync(protocol, prefix, a, c.UserId, "nice-first");
        AssertProtocolFailure(conflict, "friend_operation_conflict");
        Assert.Equal(0, await scope.NiceCountAsync(c.UserId));

        clock.Set(new DateTimeOffset(2026, 1, 1, 20, 0, 0, TimeSpan.Zero));
        AssertNiceResponse(RequireNiceSuccess(
            protocol, await NiceAsync(protocol, prefix, a, b.UserId, "nice-second"), a), b.UserId);

        clock.Advance(TimeSpan.FromDays(1));
        var duplicates = await Task.WhenAll(
            NiceAsync(protocol, prefix, a, b.UserId, "nice-duplicate-a"),
            NiceAsync(protocol, prefix, a, b.UserId, "nice-duplicate-b"));
        Assert.All(duplicates, response => AssertNiceResponse(RequireNiceSuccess(protocol, response, a), b.UserId));
        Assert.Equal(3, await scope.NiceCountAsync(b.UserId));

        var history = RequireHistorySuccess(protocol, await HistoryAsync(protocol, prefix, b), b);
        AssertHistory(history, total: 3, friendCount: 1, requestCount: 0, limit: 2);
        Assert.All(history["user_nice_history_list"]!.AsArray(), entry =>
        {
            Assert.Equal(a.UserId.ToString(CultureInfo.InvariantCulture), entry!["sent_user_id"]!.GetValue<string>());
            Assert.Equal("5", entry["friend_status"]!.GetValue<string>());
            Assert.Equal("1", entry["friend_num"]!.GetValue<string>());
            Assert.Equal("0", entry["is_deleted"]!.GetValue<string>());
        });
        Assert.Equal(
            ["2026-01-02 20:00:00", "2026-01-01 20:00:00"],
            history["user_nice_history_list"]!.AsArray()
                .Select(entry => RequiredString(entry!.AsObject(), "received_date")).ToArray());

        RequireSuccess(await BlacklistAsync(protocol, prefix, a, b.UserId, "nice-block"));
        var hidden = RequireHistorySuccess(protocol, await HistoryAsync(protocol, prefix, b), b);
        AssertHistory(hidden, total: 0, friendCount: 0, requestCount: 0, limit: 0);

        clock.Advance(TimeSpan.FromDays(1));
        AssertProtocolFailure(await NiceAsync(protocol, prefix, a, b.UserId, "nice-blocked"), "friend_relationship_blocked");
        var replay = await NiceAsync(protocol, prefix, a, b.UserId, "nice-first");
        Assert.True(JsonNode.DeepEquals(firstBody, RequireNiceSuccess(protocol, replay, a)));
        Assert.Equal(3, await scope.NiceCountAsync(b.UserId));

        RequireSuccess(await BlacklistAsync(protocol, prefix, a, b.UserId, "nice-unblock"));
        var capContention = await Task.WhenAll(
            NiceAsync(protocol, prefix, a, b.UserId, "nice-day-four-b"),
            NiceAsync(protocol, prefix, a, c.UserId, "nice-day-four-c"));
        var capWinner = Assert.Single(capContention, response => response.Envelope["error"] is null);
        Assert.Single(StringValues(RequireNiceSuccess(protocol, capWinner, a), "sent_user_ids"));
        AssertProtocolFailure(Assert.Single(capContention, response => response.Envelope["error"] is not null));
        Assert.Equal(4, await scope.NiceCountAsync(b.UserId) + await scope.NiceCountAsync(c.UserId));
        Assert.Equal(assetsBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RebuildPreloadsCurrentSentIdsBeforeANewLoginRotatesTheSession(string prefix)
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero));
        await using var scope = await NiceScope.CreateAsync();
        SessionCredentials a;
        SessionCredentials b;
        long assetsBefore;
        using (var factory = scope.CreateFactory(clock, new FriendNiceRules(2, 2)))
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            a = await EstablishSessionAsync(protocol, prefix, "nice-rebuild-a");
            b = await EstablishSessionAsync(protocol, prefix, "nice-rebuild-b");
            assetsBefore = await scope.AssetLedgerCountAsync();
            AssertNiceResponse(RequireNiceSuccess(
                protocol, await NiceAsync(protocol, prefix, a, b.UserId, "nice-rebuild"), a), b.UserId);
        }

        using var rebuiltFactory = scope.CreateFactory(clock, new FriendNiceRules(2, 2));
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var preload = await PostAsync(rebuiltProtocol, prefix, "/user/preload", a, new JsonObject());
        var preloadBody = RequireNiceSuccess(rebuiltProtocol, preload, a);
        Assert.Equal([b.UserId.ToString(CultureInfo.InvariantCulture)], StringValues(preloadBody, "sent_user_ids"));

        var relogin = await ReauthenticateAsync(rebuiltProtocol, prefix, a.DeviceUuid, a.CryptoKey);
        Assert.NotEqual(a.SessionId, relogin.SessionId);
        AssertProtocolFailure(await NiceAsync(rebuiltProtocol, prefix, a, b.UserId, "stale-session"), "unauthorized");
        AssertNiceResponse(RequireNiceSuccess(
            rebuiltProtocol, await NiceAsync(rebuiltProtocol, prefix, relogin, b.UserId, "nice-relogin"), relogin),
            b.UserId);
        Assert.Equal(assetsBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ThrowingNiceResponseFactoryRollsBackItsEventAndOperation(string prefix)
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero));
        await using var scope = await NiceScope.CreateAsync();
        using var factory = scope.CreateFactory(clock, new FriendNiceRules(2, 2));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "nice-rollback-a");
        var b = await EstablishSessionAsync(protocol, prefix, "nice-rollback-b");
        var assetsBefore = await scope.AssetLedgerCountAsync();
        var store = factory.Services.GetRequiredService<IFriendNiceStore>();
        var command = new FriendNiceCommand(
            new FriendSession(a.UserId, a.AccessToken, a.SessionId, a.DeviceUuid), b.UserId,
            "nice-response-factory", "nice-response-factory", clock.GetUtcNow());

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SendNiceAsync(
            command, _ => throw new InvalidOperationException("intentional response-factory failure"), CancellationToken.None));
        Assert.Equal(0, await scope.NiceCountAsync(b.UserId));
        Assert.Equal(0, await scope.OperationCountAsync(a.UserId, "friend/nice"));

        AssertNiceResponse(RequireNiceSuccess(
            protocol, await NiceAsync(protocol, prefix, a, b.UserId, "nice-response-factory"), a), b.UserId);
        Assert.Equal(1, await scope.NiceCountAsync(b.UserId));
        Assert.Equal(1, await scope.OperationCountAsync(a.UserId, "friend/nice"));
        Assert.Equal(assetsBefore, await scope.AssetLedgerCountAsync());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeIdentityValidationAndCrossPrefixReplayPreserveEvents(string prefix)
    {
        var clock = new MutableClock(new DateTimeOffset(2026, 4, 1, 0, 0, 0, TimeSpan.Zero));
        await using var scope = await NiceScope.CreateAsync();
        using var factory = scope.CreateFactory(clock, new FriendNiceRules(3, 3));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var a = await EstablishSessionAsync(protocol, prefix, "nice-identity-a");
        var b = await EstablishSessionAsync(protocol, prefix, "nice-identity-b");
        var assetsBefore = await scope.AssetLedgerCountAsync();
        foreach (var invalid in new JsonObject[]
        {
            new(),
            new() { ["nice_user_id"] = true },
            new() { ["nice_user_id"] = 1.5 },
            new() { ["nice_user_id"] = "2147483648" },
            new() { ["nice_user_id"] = a.UserId },
            new() { ["nice_user_id"] = b.UserId, ["uuid"] = "forged" },
            new() { ["nice_user_id"] = b.UserId, ["uuid"] = a.DeviceUuid, ["user_id"] = b.UserId },
            new() { ["nice_user_id"] = b.UserId, ["unexpected"] = "value" }
        })
        {
            AssertProtocolFailure(await PostAsync(protocol, prefix, "/friend/nice", a, invalid),
                "invalid_friend_nice_body");
        }

        AssertProtocolFailure(await NiceAsync(protocol, prefix, a, int.MaxValue), "friend_target_unavailable");
        AssertProtocolFailure(await HistoryAsync(protocol, prefix, a with { SessionId = "forged" }), "unauthorized");
        AssertProtocolFailure(await PostAsync(protocol, prefix, "/friend/nice_history_list", a,
            new JsonObject { ["nice_user_id"] = b.UserId }), "invalid_friend_nice_history_body");
        Assert.Equal(0, await scope.NiceCountAsync(b.UserId));
        Assert.Equal(0, await scope.OperationCountAsync(a.UserId, "friend/nice"));

        var body = new JsonObject
        {
            ["uuid"] = a.DeviceUuid,
            ["user_id"] = a.UserId,
            ["nice_user_id"] = checked((int)b.UserId)
        };
        var first = RequireNiceSuccess(protocol, await PostAsync(protocol, prefix, "/friend/nice", a,
            body, "cross-prefix"), a);
        var alternatePrefix = prefix == "/api" ? "/api0000" : "/api";
        var replay = RequireNiceSuccess(protocol, await PostAsync(protocol, alternatePrefix, "/friend/nice", a,
            new JsonObject { ["nice_user_id"] = b.UserId.ToString(CultureInfo.InvariantCulture) }, "cross-prefix"), a);
        Assert.True(JsonNode.DeepEquals(first, replay));
        Assert.Equal(1, await scope.NiceCountAsync(b.UserId));
        Assert.Equal(1, await scope.OperationCountAsync(a.UserId, "friend/nice"));
        var before = RequireHistorySuccess(protocol, await HistoryAsync(protocol, prefix, b), b);
        clock.Advance(TimeSpan.FromHours(1));
        var after = RequireHistorySuccess(protocol, await HistoryAsync(protocol, prefix, b), b);
        Assert.True(JsonNode.DeepEquals(before, after));
        Assert.Equal(assetsBefore, await scope.AssetLedgerCountAsync());
    }

    private static async Task MakeFriendsAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials a, SessionCredentials b)
    {
        RequireSuccess(await ApplyAsync(protocol, prefix, a, b.UserId, "nice-friend-apply"));
        RequireSuccess(await ApprovalAsync(protocol, prefix, b, a.UserId, "nice-friend-approval"));
    }

    private static Task<ProtocolHttpResponse> NiceAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, string? operationId = null) =>
        PostAsync(protocol, prefix, "/friend/nice", session, new JsonObject { ["nice_user_id"] = target }, operationId);

    private static Task<ProtocolHttpResponse> HistoryAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session) =>
        PostAsync(protocol, prefix, "/friend/nice_history_list", session, new JsonObject());

    private static Task<ProtocolHttpResponse> ApplyAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, string operationId) =>
        PostAsync(protocol, prefix, "/friend/friend_apply", session,
            new JsonObject { ["friend_user_id"] = target, ["request_type"] = 4 }, operationId);

    private static Task<ProtocolHttpResponse> ApprovalAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, string operationId) =>
        PostAsync(protocol, prefix, "/friend/friend_approval", session,
            new JsonObject { ["friend_user_id"] = target, ["is_approval"] = 1 }, operationId);

    private static Task<ProtocolHttpResponse> BlacklistAsync(
        ProtocolTestClient protocol, string prefix, SessionCredentials session, long target, string operationId) =>
        PostAsync(protocol, prefix, "/friend/friend_blacklist", session,
            new JsonObject { ["friend_user_id"] = target }, operationId);

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol, string prefix, string route, SessionCredentials session, JsonObject body,
        string? operationId = null) =>
        protocol.PostEncryptedAsync($"{prefix}{route}", session.CryptoKey, body,
            session.UserId.ToString(CultureInfo.InvariantCulture), session.AccessToken, session.SessionId,
            operationId: operationId);

    private static JsonObject RequireNiceSuccess(
        ProtocolTestClient protocol, ProtocolHttpResponse response, SessionCredentials session)
    {
        RequireSuccess(response);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static JsonObject RequireHistorySuccess(
        ProtocolTestClient protocol, ProtocolHttpResponse response, SessionCredentials session) =>
        RequireNiceSuccess(protocol, response, session);

    private static void RequireSuccess(ProtocolHttpResponse response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(response.Envelope["header"]);
        Assert.Null(response.Envelope["error"]);
    }

    private static void AssertProtocolFailure(ProtocolHttpResponse response, string? expectedCode = null)
    {
        // Native protocol failures can be returned with HTTP 200; the encrypted envelope is authoritative.
        var error = response.Envelope["error"]?.AsObject();
        Assert.NotNull(error);
        if (expectedCode is not null)
        {
            Assert.Equal(expectedCode, RequiredString(error!, "code"));
        }
    }

    private static void AssertNiceResponse(JsonObject body, params long[] sentUserIds)
    {
        AssertExactKeys(body, "sent_user_ids", "is_deleted_friend");
        Assert.Equal(sentUserIds.Select(id => id.ToString(CultureInfo.InvariantCulture)).Order().ToArray(),
            StringValues(body, "sent_user_ids"));
        Assert.Equal("0", RequiredString(body, "is_deleted_friend"));
    }

    private static void AssertHistory(JsonObject body, long total, long friendCount, long requestCount, int limit)
    {
        AssertExactKeys(body, "nice_num", "user_nice_history_list", "user_friend_info");
        Assert.Equal(total.ToString(CultureInfo.InvariantCulture), RequiredString(body, "nice_num"));
        var entries = body["user_nice_history_list"]!.AsArray();
        Assert.Equal(limit, entries.Count);
        foreach (var entry in entries)
        {
            var entryBody = entry!.AsObject();
            var fields = new[] { "sent_user_id", "received_date", "user_name", "user_rank",
                "favorite_unit_id", "is_view_promotion", "friend_status", "friend_num", "friend_requested_num",
                "profile_settings", "friend_request_settings", "is_deleted" };
            AssertExactKeys(entryBody, fields);
            Assert.All(fields, field => _ = RequiredString(entryBody, field));
        }

        var info = body["user_friend_info"]!.AsObject();
        AssertExactKeys(info, "friend_num", "friend_request_num");
        Assert.Equal(friendCount.ToString(CultureInfo.InvariantCulture), RequiredString(info, "friend_num"));
        Assert.Equal(requestCount.ToString(CultureInfo.InvariantCulture), RequiredString(info, "friend_request_num"));
    }

    private static void AssertExactKeys(JsonObject body, params string[] expected) =>
        Assert.Equal(expected.Order(), body.Select(property => property.Key).Order());

    private static string[] StringValues(JsonObject body, string property) =>
        body[property]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();

    private static string RequiredString(JsonObject body, string property) =>
        body[property]?.GetValue<string>() ?? throw new InvalidOperationException($"Expected '{property}' to be a string.");

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol, string prefix, string label)
    {
        var uuid = $"postgres-nice-{label}-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        RequireSuccess(auth);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = long.Parse(RequiredString(authBody, "user_id"), CultureInfo.InvariantCulture);
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid },
            userId.ToString(CultureInfo.InvariantCulture), accessToken);
        RequireSuccess(create);
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid },
            userId.ToString(CultureInfo.InvariantCulture), accessToken);
        RequireSuccess(login);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        var session = new SessionCredentials(userId, cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"), uuid);
        RequireSuccess(await PostAsync(protocol, prefix, "/user/preload", session, new JsonObject()));
        return session;
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol, string prefix, string uuid, string cryptoKey)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        RequireSuccess(auth);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = long.Parse(RequiredString(authBody, "user_id"), CultureInfo.InvariantCulture);
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid },
            userId.ToString(CultureInfo.InvariantCulture), accessToken);
        RequireSuccess(login);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        var session = new SessionCredentials(userId, cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"), uuid);
        RequireSuccess(await PostAsync(protocol, prefix, "/user/preload", session, new JsonObject()));
        return session;
    }

    private sealed record SessionCredentials(
        long UserId, string CryptoKey, string AccessToken, string SessionId, string DeviceUuid);

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset current = now;

        public override DateTimeOffset GetUtcNow() => current;

        public void Set(DateTimeOffset value) => current = value;

        public void Advance(TimeSpan value) => current = current.Add(value);
    }

    private sealed class NiceScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private NiceScope(string schemaConnectionString, string schemaName, string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<NiceScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_friend_nice_endpoint_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{schemaName}\";", connection);
                await command.ExecuteNonQueryAsync();
                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
                return new NiceScope(schemaConnectionString, schemaName, connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public NiceEndpointFactory CreateFactory(TimeProvider clock, FriendNiceRules rules) =>
            new(ConnectionString, clock, rules);

        public Task<long> NiceCountAsync(long receiverUserId) =>
            ScalarAsync("SELECT COUNT(*) FROM friend_nice_history WHERE receiver_user_id = @user_id;", receiverUserId);

        public Task<long> OperationCountAsync(long userId, string route) =>
            ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = @route AND state = 'completed';", userId, route);

        public Task<long> AssetLedgerCountAsync() => ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger;");

        public async ValueTask DisposeAsync() => await DropSchemaAsync(schemaConnectionString, schemaName);

        private async Task<long> ScalarAsync(string sql, long? userId = null, string? route = null)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            if (userId is not null)
            {
                command.Parameters.AddWithValue("user_id", userId.Value);
            }

            if (route is not null)
            {
                command.Parameters.AddWithValue("route", route);
            }

            return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
        }

        private static async Task DropSchemaAsync(string schemaConnectionString, string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class NiceEndpointFactory(
        string connectionString, TimeProvider clock, FriendNiceRules rules) : WebApplicationFactory<Program>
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

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.RemoveAll<FriendNiceRules>();
                services.AddSingleton(clock);
                services.AddSingleton(rules);
            });
        }
    }
}
