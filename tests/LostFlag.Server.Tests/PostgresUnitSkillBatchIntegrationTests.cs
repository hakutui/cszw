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

public sealed class PostgresUnitSkillBatchIntegrationTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedRankThreeBatchUsesOneDebitPersistsAllSkillsReplaysAndSurvivesRebuild(string prefix)
    {
        await using var scope = await BatchEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject request;
        string responseJson;
        long userId;

        using (var factory = scope.CreateFactory())
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var rankCatalog = factory.Services.GetRequiredService<UnitRankUpCatalog>();
            Assert.True(rankCatalog.TryResolve(101, 2, out var rankThreeRule));
            await scope.SetUnitRankAsync(userId, 101, 2);

            var skillCatalog = factory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
            var entries = ResolveEntries(skillCatalog, 101, 3, [1, 2, 3]);
            await SeedAsync(factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId,
                "postgres-batch-rank-three-seed",
                [
                    new PlayerAssetMutation(UnitRankUpProgressionPolicy.ItemAssortmentType,
                        rankThreeRule!.SegmentItemId, rankThreeRule.TotalMaterialCost),
                    new PlayerAssetMutation(UnitRankUpProgressionPolicy.ItemAssortmentType,
                        rankThreeRule.CommonMaterialItemId, rankThreeRule.TotalMaterialCost),
                    new PlayerAssetMutation(FirstNormalStageSettlementPolicy.SkillPointAssortmentType, 0,
                        entries.Sum(entry => entry.SkillPointCost))
                ]);

            var rankThree = await PostAsync(protocol, prefix, "/unit/rank_up", session,
                new JsonObject { ["unit_id"] = 101, ["rank"] = 3 }, "postgres-batch-rank-three");
            Assert.Equal(HttpStatusCode.OK, rankThree.StatusCode);
            Assert.Contains(protocol.DecryptResponseBody(rankThree, session.CryptoKey)["user_unit"]!["skills"]!.AsArray(),
                skill => skill!["slot"]!.GetValue<string>() == "3");

            request = BuildRequest(101, entries);
            const string operationId = "postgres-batch-triple-001";
            var simultaneous = await Task.WhenAll(
                PostAsync(protocol, prefix, "/unit/skill_level_up", session, request.DeepClone().AsObject(), operationId),
                PostAsync(protocol, prefix, "/unit/skill_level_up", session, request.DeepClone().AsObject(), operationId));
            Assert.All(simultaneous, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
            var first = simultaneous[0];
            Assert.Equal(HttpStatusCode.OK, first.StatusCode);
            var body = protocol.DecryptResponseBody(first, session.CryptoKey);
            responseJson = body.ToJsonString();
            Assert.Equal(responseJson, protocol.DecryptResponseBody(simultaneous[1], session.CryptoKey).ToJsonString());
            Assert.Equal("0", body["user_status"]!["skill_point"]!.GetValue<string>());
            AssertResponseSkills(body, 101, entries);

            var replay = await PostAsync(protocol, prefix, "/unit/skill_level_up", session,
                JsonNode.Parse(request.ToJsonString())!.AsObject(), operationId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(responseJson, protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
            Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger " +
                "WHERE user_id = @user_id AND source_kind = 'unit_skill_level_up';", userId));
            Assert.Equal(3, await scope.CountAsync("SELECT entry_count FROM player_unit_skill_level_up_operations " +
                "WHERE user_id = @user_id AND operation_id = 'postgres-batch-triple-001';", userId));
            Assert.Equal(3, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills " +
                "WHERE user_id = @user_id AND unit_id = 101 AND skill_slot IN (1, 2, 3) AND skill_level = 2;", userId));
        }

        using var rebuiltFactory = scope.CreateFactory();
        using var rebuiltClient = rebuiltFactory.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var reauthenticated = await ReauthenticateAsync(rebuiltProtocol, prefix, session.DeviceUuid);
        var preload = await PostAsync(rebuiltProtocol, prefix, "/user/preload", reauthenticated, new JsonObject(), null);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        AssertResponseSkills(protocolBody: rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey),
            unitId: 101, rules: ResolveEntries(rebuiltFactory.Services.GetRequiredService<UnitSkillLevelUpCatalog>(), 101, 3, [1, 2, 3]));
        var rebuiltReplay = await PostAsync(rebuiltProtocol, prefix, "/unit/skill_level_up", reauthenticated,
            JsonNode.Parse(request.ToJsonString())!.AsObject(), "postgres-batch-triple-001");
        Assert.Equal(HttpStatusCode.OK, rebuiltReplay.StatusCode);
        Assert.Equal(responseJson, rebuiltProtocol.DecryptResponseBody(rebuiltReplay, reauthenticated.CryptoKey).ToJsonString());
    }

    [Fact]
    public async Task PostgresBatchShortageStaleResponseFailureAndCompetingOperationsNeverPartiallyWrite()
    {
        await using var scope = await BatchEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var rules = ResolveEntries(factory.Services.GetRequiredService<UnitSkillLevelUpCatalog>(), 201, 1, [1, 2]);
        var total = rules.Sum(rule => rule.SkillPointCost);
        await SeedAsync(factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId,
            "postgres-batch-shortage-seed",
            [new PlayerAssetMutation(FirstNormalStageSettlementPolicy.SkillPointAssortmentType, 0, rules[0].SkillPointCost)]);

        var shortage = await PostAsync(protocol, "/api", "/unit/skill_level_up", session,
            BuildRequest(201, rules), "postgres-batch-shortage");
        Assert.Equal(HttpStatusCode.BadRequest, shortage.StatusCode);
        Assert.Equal("insufficient_skill_points", ErrorCode(shortage));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id = @user_id;", userId));

        var lockedRank = new JsonObject
        {
            ["unit_id"] = 201,
            ["unit_skills"] = new JsonArray(new JsonObject
            {
                ["learning_type"] = 0,
                ["skill_slot"] = 3,
                ["use_skill_pt"] = 240,
                ["before_level"] = 1,
                ["after_level"] = 2
            })
        };
        var locked = await PostAsync(protocol, "/api", "/unit/skill_level_up", session,
            lockedRank, "postgres-batch-locked-rank");
        Assert.Equal(HttpStatusCode.BadRequest, locked.StatusCode);
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id = @user_id;", userId));

        await SeedAsync(factory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId,
            "postgres-batch-complete-seed",
            [new PlayerAssetMutation(FirstNormalStageSettlementPolicy.SkillPointAssortmentType, 0, total - rules[0].SkillPointCost)]);
        var staleRules = rules.ToArray();
        Assert.True(factory.Services.GetRequiredService<UnitSkillLevelUpCatalog>()
            .TryResolve(201, 0, 2, 2, 3, 1, 0, out var staleRule));
        staleRules[1] = Assert.IsType<UnitSkillLevelUpRule>(staleRule);
        var stale = await PostAsync(protocol, "/api", "/unit/skill_level_up", session,
            BuildRequest(201, staleRules), "postgres-batch-stale-later");
        Assert.Equal(HttpStatusCode.BadRequest, stale.StatusCode);
        Assert.Equal("unit_skill_level_conflict", ErrorCode(stale));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id = @user_id;", userId));

        var failed = CreateCommand(session, 201, rules, "postgres-batch-response-failure");
        await Assert.ThrowsAsync<InvalidOperationException>(() => factory.Services.GetRequiredService<IUnitSkillLevelUpStore>()
            .LevelUpBatchAsync(failed, (_, _) => throw new InvalidOperationException("response failed"), CancellationToken.None));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id = @user_id;", userId));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skill_level_up_operations WHERE user_id = @user_id;", userId));
        Assert.Equal(total, (await factory.Services.GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None)).SkillPoints);
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'unit_skill_level_up';", userId));

        var request = BuildRequest(201, rules);
        var competing = await Task.WhenAll(
            PostAsync(protocol, "/api", "/unit/skill_level_up", session,
                JsonNode.Parse(request.ToJsonString())!.AsObject(), "postgres-batch-competing-a"),
            PostAsync(protocol, "/api", "/unit/skill_level_up", session,
                JsonNode.Parse(request.ToJsonString())!.AsObject(), "postgres-batch-competing-b"));
        Assert.Single(competing, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(competing, response => response.StatusCode == HttpStatusCode.BadRequest);
        Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id = @user_id AND source_kind = 'unit_skill_level_up';", userId));
        Assert.Equal(2, await scope.CountAsync("SELECT COUNT(*) FROM player_unit_skills WHERE user_id = @user_id AND unit_id = 201;", userId));
    }

    private static IReadOnlyList<UnitSkillLevelUpRule> ResolveEntries(UnitSkillLevelUpCatalog catalog,
        int unitId, int unitRank, IReadOnlyList<int> slots) => slots.Select(slot =>
    {
        Assert.True(catalog.TryResolve(unitId, UnitSkillLevelUpCatalog.LearningType, slot, 1, 2,
            unitRank, promotionLevel: 0, out var rule));
        return Assert.IsType<UnitSkillLevelUpRule>(rule);
    }).ToArray();

    private static UnitSkillLevelUpBatchCommand CreateCommand(SessionCredentials session, int unitId,
        IReadOnlyList<UnitSkillLevelUpRule> rules, string operationId)
    {
        var entries = rules.Select(rule => new UnitSkillLevelUpEntry(rule.LearningType, rule.SkillSlot,
            rule.SkillId, rule.BeforeLevel, rule.AfterLevel, rule.SkillPointCost, rule)).ToArray();
        return new UnitSkillLevelUpBatchCommand(long.Parse(session.UserId, CultureInfo.InvariantCulture),
            session.AccessToken, session.SessionId, session.DeviceUuid, unitId, entries, operationId,
            UnitSkillLevelUpBatchPolicy.BuildRequestFingerprint(unitId, entries), DateTimeOffset.UtcNow, false);
    }

    private static JsonObject BuildRequest(int unitId, IReadOnlyList<UnitSkillLevelUpRule> rules) => new()
    {
        ["unit_id"] = unitId,
        ["unit_skills"] = new JsonArray(rules.Select(rule => (JsonNode)new JsonObject
        {
            ["learning_type"] = rule.LearningType,
            ["skill_slot"] = rule.SkillSlot,
            ["use_skill_pt"] = rule.SkillPointCost,
            ["before_level"] = rule.BeforeLevel,
            ["after_level"] = rule.AfterLevel
        }).ToArray())
    };

    private static async Task SeedAsync(IPlayerAssetTransactionStore assets, long userId, string key,
        IReadOnlyList<PlayerAssetMutation> mutations)
    {
        var result = await assets.TransactAsync(new PlayerAssetTransactionCommand(userId, key, $"{key}-fingerprint",
            "postgres_unit_skill_batch_test_seed", 0, mutations, "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static Task<ProtocolHttpResponse> PostAsync(ProtocolTestClient protocol, string prefix, string route,
        SessionCredentials session, JsonObject body, string? operationId) => protocol.PostEncryptedAsync(
        $"{prefix}{route}", session.CryptoKey, body, session.UserId, session.AccessToken, session.SessionId,
        operationId: operationId);

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static void AssertResponseSkills(JsonObject protocolBody, int unitId,
        IReadOnlyList<UnitSkillLevelUpRule> rules)
    {
        var unit = Assert.Single(protocolBody["user_units"]!.AsArray(), candidate =>
            candidate!["unit_id"]!.GetValue<string>() == unitId.ToString(CultureInfo.InvariantCulture));
        foreach (var rule in rules)
        {
            var skill = Assert.Single(unit!["skills"]!.AsArray(), candidate =>
                candidate!["slot"]!.GetValue<string>() == rule.SkillSlot.ToString(CultureInfo.InvariantCulture));
            Assert.Equal(rule.SkillId.ToString(CultureInfo.InvariantCulture), skill!["skill_id"]!.GetValue<string>());
            Assert.Equal(rule.AfterLevel.ToString(CultureInfo.InvariantCulture), skill["skill_level"]!.GetValue<string>());
        }
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol, string prefix)
    {
        var uuid = $"postgres-unit-skill-batch-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var token = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var create = await protocol.PostEncryptedAsync($"{prefix}/user/create", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid }, userId, token);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", cryptoKey,
            new JsonObject { ["uuid"] = uuid }, userId, token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(userId, cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(body["user_login"]!.AsObject(), "session_id"), uuid);
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(ProtocolTestClient protocol, string prefix, string uuid)
    {
        var auth = await protocol.PostEncryptedAsync($"{prefix}/user/auth", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var token = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var login = await protocol.PostEncryptedAsync($"{prefix}/user/login", cryptoKey,
            new JsonObject { ["uuid"] = uuid }, userId, token);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var body = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(userId, cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(body["user_login"]!.AsObject(), "session_id"), uuid);
    }

    private static string RequiredString(JsonObject node, string name) =>
        node[name]?.GetValue<string>() ?? throw new InvalidOperationException($"Missing {name}.");

    private sealed record SessionCredentials(string UserId, string CryptoKey, string AccessToken,
        string SessionId, string DeviceUuid);

    private sealed class BatchEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private BatchEndpointScope(string schemaConnectionString, string schemaName, string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<BatchEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_unit_skill_batch_{Guid.NewGuid():N}";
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
                return new BatchEndpointScope(schemaConnectionString, schemaName, connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public WebApplicationFactory<Program> CreateFactory() => new BatchEndpointFactory(ConnectionString);

        public async Task SetUnitRankAsync(long userId, int unitId, int rank)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                "UPDATE player_units SET unit_rank = @rank WHERE user_id = @user_id AND unit_id = @unit_id;", connection);
            command.Parameters.AddWithValue("rank", rank);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("unit_id", unitId);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        public async Task<int> CountAsync(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return Convert.ToInt32(await command.ExecuteScalarAsync());
        }

        public async ValueTask DisposeAsync() => await DropSchemaAsync(schemaConnectionString, schemaName);

        private static async Task DropSchemaAsync(string schemaConnectionString, string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class BatchEndpointFactory(string connectionString) : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseEnvironment("ReleaseCandidate");
            builder.UseSetting("Runtime:Tier", RuntimeTier.ReleaseCandidate.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
            builder.UseSetting("Unit:EnableRankUp", "true");
            builder.UseSetting("Unit:EnableSkillLevelUp", "true");
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");

        }
    }
}
