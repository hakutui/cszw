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

public sealed partial class PostgresNormalGachaEndpointIntegrationTests
{
    [Fact]
    public async Task EncryptedNormalGachaFlowPersistsThroughPreloadHomeAndRelogin()
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var tutorial = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);
        Assert.Equal(
            10,
            protocol.DecryptResponseBody(tutorial, session.CryptoKey)["prizes"]!.AsArray().Count);

        var top = await protocol.PostEncryptedAsync(
            "/api/gacha/top",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        var topBody = protocol.DecryptResponseBody(top, session.CryptoKey);
        var pool = Assert.Single(topBody["gachas"]!.AsArray())!.AsObject();
        Assert.Equal("10001", RequiredString(pool, "gacha_id"));
        Assert.Equal(
            new[] { "1000101", "1000102" },
            pool["buttons"]!.AsArray().Select(button =>
                RequiredString(button!.AsObject(), "id")));
        Assert.Equal(
            "6000",
            RequiredString(
                Assert.Single(topBody["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject(),
                "any_num"));

        var prizeList = await protocol.PostEncryptedAsync(
            "/api/gacha/prize_list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["gacha_id"] = NormalGachaAlphaPolicy.PoolId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, prizeList.StatusCode);
        var prizeGroups = protocol.DecryptResponseBody(prizeList, session.CryptoKey)
            ["box_groups"]!.AsArray();
        Assert.Equal(2, prizeGroups.Count);
        Assert.All(
            prizeGroups,
            group => Assert.NotEmpty(group!["boxes"]!.AsArray()));

        const string operationId = "postgres-normal-gacha-endpoint-single-001";
        var play = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);
        var playBody = protocol.DecryptResponseBody(play, session.CryptoKey);
        var prize = Assert.Single(playBody["prizes"]!.AsArray())!.AsObject();
        Assert.Equal("5700", FreeCoin(playBody));
        AssertPrizeProjected(playBody, prize);
        Assert.Equal(
            "5700",
            RequiredString(
                Assert.Single(playBody["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject(),
                "any_num"));

        var firstPreload = await protocol.PostEncryptedAsync(
            "/api/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstPreload.StatusCode);
        var firstPreloadBody = protocol.DecryptResponseBody(firstPreload, session.CryptoKey);
        Assert.Equal("5700", FreeCoin(firstPreloadBody));
        AssertPrizeProjected(firstPreloadBody, prize);

        var firstHome = await protocol.PostEncryptedAsync(
            "/api/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstHome.StatusCode);
        var firstHomeBody = protocol.DecryptResponseBody(firstHome, session.CryptoKey);
        Assert.Equal("5700", FreeCoin(firstHomeBody));
        AssertPrizeProjected(firstHomeBody, prize);

        var reauth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = session.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        var relogin = await protocol.PostEncryptedAsync(
            "/api/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            RequiredString(reauth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
        var reloginBody = protocol.DecryptResponseBody(relogin, session.CryptoKey);
        var reauthenticated = session with
        {
            AccessToken = RequiredString(relogin.Envelope["header"]!.AsObject(), "access_token"),
            SessionId = RequiredString(reloginBody["user_login"]!.AsObject(), "session_id")
        };

        Assert.Equal(session.UserId, RequiredString(reauthBody, "user_id"));
        var reloadedPreload = await protocol.PostEncryptedAsync(
            "/api/user/preload",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, reloadedPreload.StatusCode);
        var reloadedPreloadBody = protocol.DecryptResponseBody(
            reloadedPreload,
            reauthenticated.CryptoKey);
        Assert.Equal("5700", FreeCoin(reloadedPreloadBody));
        AssertPrizeProjected(reloadedPreloadBody, prize);

        var reloadedHome = await protocol.PostEncryptedAsync(
            "/api/user/home",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, reloadedHome.StatusCode);
        var reloadedHomeBody = protocol.DecryptResponseBody(reloadedHome, reauthenticated.CryptoKey);
        Assert.Equal("5700", FreeCoin(reloadedHomeBody));
        AssertPrizeProjected(reloadedHomeBody, prize);

        var reloadedTop = await protocol.PostEncryptedAsync(
            "/api/gacha/top",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, reloadedTop.StatusCode);
        Assert.Equal(
            "5700",
            RequiredString(
                Assert.Single(
                    protocol.DecryptResponseBody(reloadedTop, reauthenticated.CryptoKey)
                        ["user_have_prices"]!.AsArray(), price => price!["any_type"]!.ToString() == "1000")!.AsObject(),
                "any_num"));
    }

    [Fact]
    public async Task EncryptedNormalGachaOperationReplayDoesNotRedrawAfterRandomSourceIsExhausted()
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory(randomValues: [0, 0]);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var tutorial = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

        const string operationId = "postgres-normal-gacha-deferred-replay-001";
        var first = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject
            {
                ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var replay = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject
            {
                ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
    }

    [Fact]
    public async Task EncryptedNormalGachaNewUnitProjectsInitialSkillsAfterRelogin()
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory(randomValues: [0, 0]);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var tutorial = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

        var play = await protocol.PostEncryptedAsync(
            "/api/gacha/play",
            session.CryptoKey,
            new JsonObject
            {
                ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "postgres-normal-gacha-new-unit-001");
        Assert.Equal(HttpStatusCode.OK, play.StatusCode);
        var playBody = protocol.DecryptResponseBody(play, session.CryptoKey);
        var prize = Assert.Single(playBody["prizes"]!.AsArray())!.AsObject();
        Assert.Equal("2102", RequiredString(prize, "any_type"));
        AssertUnitSkills(playBody, RequiredString(prize, "any_id"));

        var firstPreload = await protocol.PostEncryptedAsync(
            "/api/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstPreload.StatusCode);
        var firstPreloadBody = protocol.DecryptResponseBody(firstPreload, session.CryptoKey);
        AssertUnitSkills(firstPreloadBody, RequiredString(prize, "any_id"));

        var reauth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = session.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, reauth.StatusCode);
        var reauthBody = protocol.DecryptResponseBody(reauth, ProtocolCrypto.FixedKey);
        var relogin = await protocol.PostEncryptedAsync(
            "/api/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            RequiredString(reauth.Envelope["header"]!.AsObject(), "access_token"));
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
        var reloginBody = protocol.DecryptResponseBody(relogin, session.CryptoKey);
        var reauthenticated = session with
        {
            AccessToken = RequiredString(relogin.Envelope["header"]!.AsObject(), "access_token"),
            SessionId = RequiredString(reloginBody["user_login"]!.AsObject(), "session_id")
        };

        Assert.Equal(session.UserId, RequiredString(reauthBody, "user_id"));
        var reloadedPreload = await protocol.PostEncryptedAsync(
            "/api/user/preload",
            reauthenticated.CryptoKey,
            new JsonObject(),
            reauthenticated.UserId,
            reauthenticated.AccessToken,
            reauthenticated.SessionId);
        Assert.Equal(HttpStatusCode.OK, reloadedPreload.StatusCode);
        AssertUnitSkills(
            protocol.DecryptResponseBody(reloadedPreload, reauthenticated.CryptoKey),
            RequiredString(prize, "any_id"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ToukaMirrorAndDuplicateAreVisibleImmediatelyAndReplayIsFrozen(string prefix)
    {
        await using var scope = await PostgresGachaEndpointScope.CreateAsync();
        var rolls = new List<int>();
        using var factory = scope.CreateFactory(randomValues: rolls);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var tutorial = await protocol.PostEncryptedAsync(prefix + "/gacha/play", session.CryptoKey,
            new JsonObject { ["gacha_button_id"] = 4000101 },
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

        var catalog = factory.Services.GetRequiredService<NormalGachaPrizeCatalog>();
        var revision = factory.Services.GetRequiredService<NormalGachaPoolRevisionCatalog>()
            .Require(NormalGachaAlphaPolicy.PoolRevision);
        var touka = revision.Prizes.Single(value => value.AnyType == 2102 && value.AnyId == 5801);
        var mirror = revision.Prizes.First(value => value.AnyType == 2501);
        foreach (var target in new[] { touka, mirror, touka })
        {
            rolls.Add(catalog.GetNormalTierWeights().TakeWhile(value => value.Tier != target.Tier)
                .Sum(value => value.LotWeight));
            rolls.Add(revision.Prizes.Where(value => value.Tier == target.Tier)
                .TakeWhile(value => value.GachaPrizeId != target.GachaPrizeId).Sum(value => value.LotWeight));
        }
        async Task<JsonObject> Draw(string operationId)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/gacha/play", session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId },
                session.UserId, session.AccessToken, session.SessionId, operationId: operationId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.CryptoKey);
            Assert.False(body.ContainsKey("lf_gacha_presentation"));
            return body;
        }
        var first = await Draw("touka-first");
        var firstUnit = Assert.Single(first["user_units"]!.AsArray(),
            value => value!["unit_id"]!.GetValue<string>() == "5801")!;
        Assert.Equal("5801", firstUnit["unit_id"]!.GetValue<string>());
        var toukaInitialRank = factory.Services.GetRequiredService<AlphaPlayableUnitCatalog>()
            .Units.Single(unit => unit.UnitId == 5801).BasicRank;
        Assert.Equal(toukaInitialRank.ToString(CultureInfo.InvariantCulture),
            firstUnit["unit_rank"]!.GetValue<string>());
        AssertUnitSkills(first, "5801");
        Assert.Equal("5700", FreeCoin(first));
        Assert.Empty(first["user_equipments"]!.AsArray());

        var second = await Draw("mirror-second");
        var secondMirror = Assert.Single(second["user_equipments"]!.AsArray())!;
        Assert.Equal("1", secondMirror["status"]!.GetValue<string>());
        AssertPrizeProjected(second, Assert.Single(second["prizes"]!.AsArray())!.AsObject());
        Assert.True(JsonNode.DeepEquals(first["user_units"], second["user_units"]));
        Assert.Equal("5400", FreeCoin(second));

        var duplicate = await Draw("touka-duplicate");
        var duplicatePrizes = duplicate["prizes"]!.AsArray();
        Assert.Equal(2, duplicatePrizes.Count);
        var originalPrize = Assert.Single(GachaDuplicatePrizeProjectionTests.VisiblePrizes(duplicatePrizes));
        Assert.Equal("2102", RequiredString(originalPrize, "any_type"));
        Assert.Equal("5801", RequiredString(originalPrize, "any_id"));
        Assert.Equal("0", RequiredString(originalPrize, "added_num"));
        var duplicatePrize = Assert.Single(GachaDuplicatePrizeProjectionTests.Exchanges(duplicatePrizes));
        GachaDuplicatePrizeProjectionTests.AssertCommonExchange(originalPrize, duplicatePrize, 40);
        Assert.Equal("2201", RequiredString(duplicatePrize, "any_type"));
        Assert.Equal(UnitRankUpCatalog.CommonMaterialItemId.ToString(CultureInfo.InvariantCulture),
            RequiredString(duplicatePrize, "any_id"));
        Assert.Equal("40", RequiredString(duplicatePrize, "any_num"));
        AssertPrizeProjected(duplicate, duplicatePrize);
        Assert.True(JsonNode.DeepEquals(first["user_units"], duplicate["user_units"]));
        Assert.Equal("5100", FreeCoin(duplicate));

        // All random values are consumed. Replays must return the original
        // balance and inventory deltas without drawing or settling again.
        Assert.Equal(first.ToJsonString(), (await Draw("touka-first")).ToJsonString());
        Assert.Equal(second.ToJsonString(), (await Draw("mirror-second")).ToJsonString());
        Assert.Equal(duplicate.ToJsonString(), (await Draw("touka-duplicate")).ToJsonString());
        var preload = await protocol.PostEncryptedAsync(prefix + "/user/preload", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var persisted = protocol.DecryptResponseBody(preload, session.CryptoKey);
        Assert.Equal("5100", FreeCoin(persisted));
        Assert.True(JsonNode.DeepEquals(firstUnit, Assert.Single(persisted["user_units"]!.AsArray(),
            value => value!["unit_id"]!.GetValue<string>() == "5801")));
        Assert.True(JsonNode.DeepEquals(secondMirror, Assert.Single(persisted["user_equipments"]!.AsArray(),
            value => value!["auth_id"]!.GetValue<string>() == secondMirror["auth_id"]!.GetValue<string>())));
        AssertPrizeProjected(persisted, duplicatePrize);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol)
    {
        var uuid = $"postgres-normal-gacha-endpoint-{Guid.NewGuid():N}";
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

    private static void AssertPrizeProjected(JsonObject body, JsonObject prize)
    {
        var anyType = RequiredString(prize, "any_type");
        var anyId = RequiredString(prize, "any_id");
        switch (anyType)
        {
            case "2102":
                Assert.Contains(
                    body["user_units"]!.AsArray(),
                    unit => RequiredString(unit!.AsObject(), "unit_id") == anyId);
                break;
            case "2201":
            case "2501":
                if (anyType == "2201")
                {
                    Assert.Contains(
                        body["user_items"]!.AsArray(),
                        item => RequiredString(item!.AsObject(), "item_id") == anyId);
                }
                else
                {
                    Assert.Contains(
                        body["user_equipments"]!.AsArray(),
                        equipment =>
                            RequiredString(equipment!.AsObject(), "equipment_id") == anyId &&
                            RequiredString(equipment.AsObject(), "auth_id") ==
                            RequiredString(prize, "uq"));
                }

                break;
            default:
                throw new Xunit.Sdk.XunitException($"Unexpected gacha prize type: {anyType}");
        }
    }

    private static void AssertUnitSkills(JsonObject body, string unitId)
    {
        var unit = Assert.Single(
            body["user_units"]!.AsArray(),
            candidate =>
                candidate is not null &&
                RequiredString(candidate.AsObject(), "unit_id") == unitId)!.AsObject();
        var skills = unit["skills"]!.AsArray();
        var expectedSlots = int.Parse(RequiredString(unit, "unit_rank"), CultureInfo.InvariantCulture) >= 3
            ? new[] { "1", "2", "3" } : new[] { "1", "2" };
        Assert.Equal(expectedSlots.Length, skills.Count);
        Assert.Equal(
            expectedSlots,
            skills.Select(skill => RequiredString(skill!.AsObject(), "slot")));
        Assert.All(
            skills,
            skill => Assert.Equal("1", RequiredString(skill!.AsObject(), "skill_level")));
        Assert.All(
            skills,
            skill => Assert.True(
                int.Parse(
                    RequiredString(skill!.AsObject(), "skill_id"),
                    CultureInfo.InvariantCulture) > 0));
    }

    private static string FreeCoin(JsonObject body) =>
        RequiredString(body["user_deposit_amount"]!.AsObject(), "free_coin");

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresGachaEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresGachaEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresGachaEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_gacha_endpoint_{Guid.NewGuid():N}";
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
                return new PostgresGachaEndpointScope(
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

        public PostgresGachaEndpointFactory CreateFactory(
            IReadOnlyList<int>? randomValues = null) =>
            new(ConnectionString, randomValues);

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

    private sealed class PostgresGachaEndpointFactory(
        string connectionString,
        IReadOnlyList<int>? randomValues = null) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "true");
            builder.UseSetting(
                "Gacha:PublishedAlphaRevision",
                NormalGachaAlphaPolicy.PoolRevision);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            if (randomValues is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<INormalGachaRandomSource>();
                        services.AddSingleton<INormalGachaRandomSource>(
                            new SequenceRandomSource(randomValues));
                    });
            }
        }
    }

    private sealed class SequenceRandomSource(IReadOnlyList<int> values) :
        INormalGachaRandomSource
    {
        private int index;

        public int GetInt32(int exclusiveUpperBound)
        {
            if (index >= values.Count)
            {
                throw new InvalidOperationException(
                    "The deterministic normal-gacha test sequence was exhausted.");
            }

            var value = values[index++];
            if (value < 0 || value >= exclusiveUpperBound)
            {
                throw new InvalidOperationException(
                    $"The deterministic normal-gacha test value {value} is outside 0..{exclusiveUpperBound - 1}.");
            }

            return value;
        }
    }
}
