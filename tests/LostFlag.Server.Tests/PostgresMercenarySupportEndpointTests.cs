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

public sealed class PostgresMercenarySupportEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SaveListCanonicalReplaySwapClearAndReloginPersist(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject saved;
        using (var factory = scope.Factory())
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var ids = await scope.SeedAsync(session.Id);
            Assert.Empty((await ListAsync(protocol, prefix, session))["user_mercenaries"]!.AsArray());
            var selections = Selection((1, 101, ids[0], ids[1]), (2, 201, ids[2], 0));
            var first = await PostAsync(protocol, prefix, session, "mercenary/start", selections, "save-a");
            saved = DecryptOk(protocol, session, first);
            Assert.Equal(3, saved.Count);
            Assert.Empty(saved["opened_event_ids"]!.AsArray());
            Assert.Empty(saved["mercenary_rewards"]!.AsArray());
            var rows = saved["user_mercenaries"]!.AsArray();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, row =>
            {
                Assert.Equal(8, row!.AsObject().Count);
                Assert.All(row.AsObject(), property => Assert.IsType<string>(property.Value!.GetValue<string>()));
            });
            // Native order and zero placeholders do not change explicit replay or persistent identity.
            var reordered = selections.DeepClone().AsObject();
            var array = reordered["user_mercenaries"]!.AsArray();
            var last = array[1]!.DeepClone();
            array.RemoveAt(1);
            array.Insert(0, last);
            array[1]!["equipments"]!.AsArray().Add(new JsonObject { ["slot"] = "4", ["auth_id"] = "0" });
            reordered["user_id"] = session.UserId;
            Assert.True(JsonNode.DeepEquals(saved, DecryptOk(protocol, session,
                await PostAsync(protocol, prefix, session, "mercenary/start", reordered, "save-a"))));
            Assert.True(JsonNode.DeepEquals(saved, DecryptOk(protocol, session,
                await PostAsync(protocol, prefix, session, "mercenary/start", selections))));
            var conflict = await PostAsync(protocol, prefix, session, "mercenary/start", Selection(), "save-a");
            AssertError(conflict, "mercenary_operation_conflict");
            var swapped = DecryptOk(protocol, session, await PostAsync(protocol, prefix, session, "mercenary/start",
                Selection((1, 201, ids[2], 0), (2, 101, ids[0], ids[1]))));
            Assert.Equal("201", swapped["user_mercenaries"]![0]!["unit_id"]!.GetValue<string>());
            Assert.NotEqual(rows[0]!["auth_id"]!.GetValue<string>(), swapped["user_mercenaries"]![0]!["auth_id"]!.GetValue<string>());
            // Headerless A -> B -> A is a new legitimate selection, not a permanent replay of A.
            var returned = DecryptOk(protocol, session,
                await PostAsync(protocol, prefix, session, "mercenary/start", selections));
            Assert.NotEqual(rows[0]!["auth_id"]!.GetValue<string>(), returned["user_mercenaries"]![0]!["auth_id"]!.GetValue<string>());
            saved = returned;
            Assert.True(JsonNode.DeepEquals(saved["user_mercenaries"], (await ListAsync(protocol, prefix, session))["user_mercenaries"]));
        }
        using var rebuilt = scope.Factory();
        using var rebuiltClient = rebuilt.CreateClient();
        var next = new ProtocolTestClient(rebuiltClient);
        // Application reconstruction and protocol reauthentication do not mutate the support selection.
        Assert.True(JsonNode.DeepEquals(saved["user_mercenaries"], (await ListAsync(next, prefix, session))["user_mercenaries"]));
        var renewed = await MercenarySupportTestScope.LoginAsync(next, prefix, session.Uuid);
        Assert.Equal(session.UserId, renewed.UserId);
        Assert.True(JsonNode.DeepEquals(saved["user_mercenaries"], (await ListAsync(next, prefix, renewed))["user_mercenaries"]));
        foreach (var route in new[] { "user/preload", "user/home" })
        {
            var startup = DecryptOk(next, renewed, await PostAsync(next, prefix, renewed, route, new()));
            Assert.True(JsonNode.DeepEquals(saved["user_mercenaries"], startup["user_mercenaries"]));
            Assert.StartsWith("v1|" + renewed.UserId + "|", startup["lostflag_equipment_usage"]!.GetValue<string>());
        }
        var stale = await PostAsync(next, prefix, session, "mercenary/start", Selection());
        Assert.NotEqual(HttpStatusCode.OK, stale.StatusCode);
        var clear = DecryptOk(next, renewed, await PostAsync(next, prefix, renewed, "mercenary/start", Selection()));
        Assert.Empty(clear["user_mercenaries"]!.AsArray());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_mercenary_support_equipments WHERE user_id=@user_id", session.Id));
        Assert.Empty((await ListAsync(next, prefix, renewed))["user_mercenaries"]!.AsArray());
        foreach (var route in new[] { "user/preload", "user/home" })
            Assert.Empty(DecryptOk(next, renewed, await PostAsync(next, prefix, renewed, route, new()))["user_mercenaries"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task OwnershipWarehouseRankFailuresAndConcurrentSavesAreAtomic(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var first = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var second = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(first.Id);
        var foreignIds = await scope.SeedAsync(second.Id);
        var baseline = Selection((1, 101, ids[0], ids[1]), (2, 201, ids[2], 0));
        var concurrent = await Task.WhenAll(
            PostAsync(protocol, prefix, first, "mercenary/start", baseline, "concurrent"),
            PostAsync(protocol, prefix, first, "mercenary/start", baseline, "concurrent"));
        var saved = DecryptOk(protocol, first, concurrent[0]);
        Assert.True(JsonNode.DeepEquals(saved, DecryptOk(protocol, first, concurrent[1])));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='mercenary/start'", first.Id));
        Assert.Empty((await ListAsync(protocol, prefix, second))["user_mercenaries"]!.AsArray());
        var ledgerBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", first.Id);
        await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id=201; " +
            "INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,201); " +
            "UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id;", second.Id, foreignIds[0]);
        await scope.ExecuteAsync("UPDATE player_units SET unit_rank=1 WHERE user_id=@user_id AND unit_id=201; " +
            "UPDATE player_equipments SET warehouse_id=1 WHERE user_id=@user_id AND auth_id=@auth_id;", first.Id, ids[3]);
        await scope.ExecuteAsync("DELETE FROM player_units WHERE user_id=@user_id AND unit_id=201;", second.Id);
        AssertError(await PostAsync(protocol, prefix, second, "mercenary/start", Selection((1, 201, 0, 0))), "mercenary_unit_not_owned");
        foreach (var (body, code) in new (JsonObject, string)[]
        {
            (Selection((1, 101, foreignIds[0], 0)), "mercenary_equipment_not_owned"),
            (Selection((1, 101, ids[3], 0)), "mercenary_equipment_in_warehouse"),
            (Selection((1, 201, ids[2], ids[0])), "mercenary_equipment_slot_locked")
        })
        {
            AssertError(await PostAsync(protocol, prefix, first, "mercenary/start", body, "invalid"), code);
            Assert.True(JsonNode.DeepEquals(saved["user_mercenaries"], (await ListAsync(protocol, prefix, first))["user_mercenaries"]));
        }
        // Locked equipment remains valid support equipment; this is not a destructive use.
        await scope.ExecuteAsync("UPDATE player_equipments SET status=1 WHERE user_id=@user_id AND auth_id=@auth_id;", first.Id, ids[0]);
        DecryptOk(protocol, first, await PostAsync(protocol, prefix, first, "mercenary/start", baseline));
        var alternative = Selection((1, 201, ids[2], 0), (2, 101, ids[0], ids[1]));
        var competing = await Task.WhenAll(
            PostAsync(protocol, prefix, first, "mercenary/start", baseline, "candidate-a"),
            PostAsync(protocol, prefix, first, "mercenary/start", alternative, "candidate-b"));
        Assert.All(competing, result => Assert.Equal(HttpStatusCode.OK, result.StatusCode));
        var final = (await ListAsync(protocol, prefix, first))["user_mercenaries"];
        Assert.Contains(competing, result => JsonNode.DeepEquals(final, protocol.DecryptResponseBody(result, first.Key)["user_mercenaries"]));
        Assert.Equal(ledgerBefore, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", first.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND state='pending'", first.Id));
    }

    [Theory]
    [InlineData("/api", "equipment/sale", "equipment_sale_equipped")]
    [InlineData("/api0000", "equipment/sale", "equipment_sale_equipped")]
    [InlineData("/api", "warehouse/stock", "warehouse_equipment_equipped")]
    [InlineData("/api0000", "warehouse/stock", "warehouse_equipment_equipped")]
    public async Task NativeSaveProtectsEquipmentAndNativeClearReleasesIt(string prefix, string route, string error)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        DecryptOk(protocol, session, await PostAsync(protocol, prefix, session, "mercenary/start", Selection((1, 101, ids[0], 0))));
        var request = AssetRequest(route, session, ids[0]);
        AssertError(await PostAsync(protocol, prefix, session, route, request, "occupied"), error);
        DecryptOk(protocol, session, await PostAsync(protocol, prefix, session, "mercenary/start", Selection()));
        AssertError(await PostAsync(protocol, prefix, session, route, request, "occupied"), error);
        var result = DecryptOk(protocol, session, await PostAsync(protocol, prefix, session, route, request, "released"));
        Assert.True(JsonNode.DeepEquals(result, DecryptOk(protocol, session,
            await PostAsync(protocol, prefix, session, route, request, "released"))));
        AssertError(await PostAsync(protocol, prefix, session, "mercenary/start", Selection((1, 101, ids[0], 0))),
            route == "equipment/sale" ? "mercenary_equipment_not_owned" : "mercenary_equipment_in_warehouse");
    }

    [Theory]
    [InlineData("equipment/sale")]
    [InlineData("warehouse/stock")]
    public async Task SelectionRacingDestructiveOperationCannotLeaveDanglingEquipment(string route)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var ids = await scope.SeedAsync(session.Id);
        var results = await Task.WhenAll(
            PostAsync(protocol, "/api", session, "mercenary/start", Selection((1, 101, ids[0], 0)), "race-save"),
            PostAsync(protocol, "/api", session, route, AssetRequest(route, session, ids[0]), "race-asset"));
        Assert.Single(results, result => result.StatusCode == HttpStatusCode.OK && result.Envelope["error"] is null);
        var rejected = Assert.Single(results, result => result.Envelope["error"] is not null);
        MirrorErrorAssertions.Rejected(rejected);
        Assert.Contains(MirrorErrorAssertions.Reason(rejected), route == "equipment/sale"
            ? new[] { "equipment_sale_equipped", "mercenary_equipment_not_owned" }
            : new[] { "warehouse_equipment_equipped", "mercenary_equipment_in_warehouse" });
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_mercenary_support_equipments s " +
            "JOIN player_equipments e ON e.user_id=s.user_id AND e.auth_id=s.equipment_auth_id " +
            "WHERE s.user_id=@user_id AND (e.sold_at IS NOT NULL OR e.consumed_at IS NOT NULL OR e.warehouse_id IS NOT NULL)", session.Id));
    }

    private static JsonObject AssetRequest(string route, SupportTestSession session, int authId) => route == "warehouse/stock"
        ? new JsonObject { ["warehouse_id"] = 1, ["equipment_auth_ids"] = new JsonArray(authId) }
        : new JsonObject { ["user_id"] = session.UserId, ["auth_ids"] = new JsonArray(authId), ["growth_equipment_info"] = new JsonArray() };

    internal static JsonObject Selection(params (int Slot, int Unit, int Gear1, int Gear2)[] rows) => new()
    {
        ["user_mercenaries"] = new JsonArray(rows.Select(row => new JsonObject
        {
            ["mercenary_id"] = row.Slot, ["unit_id"] = row.Unit,
            ["equipments"] = new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = row.Gear1 },
                new JsonObject { ["slot"] = 2, ["auth_id"] = row.Gear2 })
        }).ToArray())
    };

    private static Task<ProtocolHttpResponse> PostAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session,
        string route, JsonObject body, string? operation = null) => protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key,
        body.DeepClone().AsObject(), session.UserId, session.Token, session.SessionId, operationId: operation);

    private static async Task<JsonObject> ListAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session) =>
        DecryptOk(protocol, session, await PostAsync(protocol, prefix, session, "mercenary/list", new JsonObject()));

    private static JsonObject DecryptOk(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static void AssertError(ProtocolHttpResponse response, string code)
    {
        if (code is "mercenary_equipment_slot_locked" or "equipment_sale_equipped" or "warehouse_equipment_equipped")
        {
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("4200", response.Envelope["error"]!["code"]!.GetValue<string>());
            Assert.Equal(code, response.Envelope["error"]!["reason"]!.GetValue<string>());
            Assert.Equal("50", Assert.Single(response.Envelope["error"]!["btns"]!.AsArray())!["type"]!.GetValue<string>());
            return;
        }
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }
}

internal sealed record SupportTestSession(string UserId, string Key, string Token, string SessionId, string Uuid)
{
    public long Id => long.Parse(UserId, CultureInfo.InvariantCulture);
    public FriendSession StoreSession => new(Id, Token, SessionId, Uuid);
}

// Use a disposable schema for this integration fixture.
internal sealed class MercenarySupportTestScope(string setupDb, string schema, string connectionString) : IAsyncDisposable
{
    public string ConnectionString { get; } = connectionString;
    public WebApplicationFactory<Program> Factory(Action<IWebHostBuilder>? configure = null) => new SupportFactory(ConnectionString, configure);

    public static async Task<MercenarySupportTestScope> CreateAsync(int? migrationVersion = null)
    {
        var setupDb = PostgresTestEnvironment.RequireConnectionString();
        var schema = $"lostflag_support_{Guid.NewGuid():N}";
        var connectionString = new NpgsqlConnectionStringBuilder(setupDb) { SearchPath = schema, ApplicationName = schema }.ConnectionString;
        var scope = new MercenarySupportTestScope(setupDb, schema, connectionString);
        try
        {
            await using var connection = new NpgsqlConnection(setupDb);
            await connection.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE SCHEMA \"{schema}\";", connection);
            await create.ExecuteNonQueryAsync();
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = connectionString }).Build();
            if (migrationVersion is { } version)
                await PostgresTestEnvironment.ApplyMigrationsThroughAsync(configuration, version, CancellationToken.None);
            else
                await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
            return scope;
        }
        catch { await scope.DisposeAsync(); throw; }
    }

    public async Task<int[]> SeedAsync(long userId)
    {
        // Owned 101/201 with actual Rank4 so the native two equipment slots are legal.
        await ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,101,4),(@user_id,201,4) " +
            "ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4;", userId);
        var ids = new int[4];
        for (var i = 0; i < ids.Length; i++)
            ids[i] = (int)await ScalarAsync("INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at) " +
                "VALUES(@user_id,11001,NOW(),NOW()) RETURNING auth_id;", userId);
        return ids;
    }

    public async Task<long> ScalarAsync(string sql, long userId, int authId = 0)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_id", authId);
        return Convert.ToInt64(await query.ExecuteScalarAsync());
    }

    public async Task ExecuteAsync(string sql, long userId, int authId = 0)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("user_id", userId);
        query.Parameters.AddWithValue("auth_id", authId);
        await query.ExecuteNonQueryAsync();
    }

    public static async Task<SupportTestSession> LoginAsync(ProtocolTestClient protocol, string prefix, string? existingUuid = null)
    {
        var uuid = existingUuid ?? $"support-native-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var id = authBody["user_id"]!.GetValue<string>();
        var key = authBody["crypto_key"]!.GetValue<string>();
        var token = auth.Envelope["header"]!["access_token"]!.GetValue<string>();
        if (existingUuid is null)
        {
            var create = await protocol.PostEncryptedAsync($"{prefix}/user/create", ProtocolCrypto.FixedKey,
                new JsonObject { ["uuid"] = uuid }, id, token);
            Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        }
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", key, new JsonObject { ["uuid"] = uuid }, id, token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        return new SupportTestSession(id, key, login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            protocol.DecryptResponseBody(login, key)["user_login"]!["session_id"]!.GetValue<string>(), uuid);
    }

    public async ValueTask DisposeAsync()
    {
        await using var connection = new NpgsqlConnection(setupDb);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schema}\" CASCADE;", connection);
        await drop.ExecuteNonQueryAsync();
    }

    private sealed class SupportFactory(string connectionString, Action<IWebHostBuilder>? configure) : WebApplicationFactory<Program>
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

            configure?.Invoke(builder);
        }
    }
}
