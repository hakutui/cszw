using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitSkillBatchIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly LostFlagFactory factory;

    public UnitSkillBatchIntegrationTests(LostFlagFactory factory) => this.factory = factory;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedTwoSkillBatchDebitsOncePersistsEveryEntryAndReplays(string prefix)
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var catalog = enabledFactory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
        var entries = new[]
        {
            ResolveEntries(catalog, unitId: 201, unitRank: 1, slots: [1], afterLevel: 3)[0],
            ResolveEntries(catalog, unitId: 201, unitRank: 1, slots: [2])[0]
        };
        var request = BuildRequest(201, entries);
        var total = entries.Sum(entry => entry.SkillPointCost);
        await GrantSkillPointsAsync(
            enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId, total);

        const string operationId = "unit-skill-batch-two-entries-001";
        var first = await PostAsync(protocol, prefix, session, request, operationId);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var firstBody = protocol.DecryptResponseBody(first, session.CryptoKey);
        Assert.Equal("0", firstBody["user_status"]!["skill_point"]!.GetValue<string>());
        AssertResponseSkills(firstBody, 201, entries);

        var replayRequest = JsonNode.Parse(request.ToJsonString())!.AsObject();
        StringifyEntryNumbers(replayRequest);
        var replay = await PostAsync(protocol, prefix, session, replayRequest, operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(firstBody.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

        var persisted = await enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>()
            .GetUnitSkillsAsync(userId, CancellationToken.None);
        foreach (var entry in entries)
        {
            Assert.Contains(persisted, skill =>
                skill.UnitId == 201 && skill.SkillSlot == entry.SkillSlot &&
                skill.SkillId == entry.SkillId && skill.SkillLevel == entry.AfterLevel);
        }

        var ledger = await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None);
        var debit = Assert.Single(ledger, entry => entry.SourceKind == "unit_skill_level_up");
        Assert.Equal(-total, debit.Delta);
    }

    [Fact]
    public async Task BatchRejectsSumShortageDuplicateTamperedCostAndMalformedArrayWithoutMutation()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var catalog = enabledFactory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
        var entries = ResolveEntries(catalog, 201, 1, [1, 2]);
        await GrantSkillPointsAsync(
            enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId,
            entries[0].SkillPointCost);

        var shortage = await PostAsync(protocol, "/api", session, BuildRequest(201, entries), "batch-shortage-001");
        Assert.Equal(HttpStatusCode.BadRequest, shortage.StatusCode);
        Assert.Equal("insufficient_skill_points", ErrorCode(shortage));

        var duplicate = BuildRequest(201, [entries[0], entries[0]]);
        var duplicateResponse = await PostAsync(protocol, "/api", session, duplicate, "batch-duplicate-001");
        Assert.Equal(HttpStatusCode.BadRequest, duplicateResponse.StatusCode);

        var tampered = BuildRequest(201, entries);
        tampered["unit_skills"]![0]!["use_skill_pt"] = entries[0].SkillPointCost + 1;
        var tamperedResponse = await PostAsync(protocol, "/api", session, tampered, "batch-tampered-001");
        Assert.Equal(HttpStatusCode.BadRequest, tamperedResponse.StatusCode);

        var malformed = new JsonObject { ["unit_id"] = 201, ["unit_skills"] = new JsonObject() };
        var malformedResponse = await PostAsync(protocol, "/api", session, malformed, "batch-malformed-001");
        Assert.Equal(HttpStatusCode.BadRequest, malformedResponse.StatusCode);

        var overflow = BuildRequest(201, entries);
        overflow["unit_skills"]![0]!["use_skill_pt"] = "2147483648";
        var overflowResponse = await PostAsync(protocol, "/api", session, overflow, "batch-overflow-001");
        Assert.Equal(HttpStatusCode.BadRequest, overflowResponse.StatusCode);

        Assert.Empty(await enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>()
            .GetUnitSkillsAsync(userId, CancellationToken.None));
        Assert.Equal(entries[0].SkillPointCost, (await enabledFactory.Services
            .GetRequiredService<IPlayerAssetTransactionStore>()
            .GetAssetsAsync(userId, CancellationToken.None)).SkillPoints);
        Assert.DoesNotContain(await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None), entry => entry.SourceKind == "unit_skill_level_up");
    }

    [Fact]
    public async Task BatchRejectsStaleLaterEntryAndSharedOperationIdAcrossSingleAndBatch()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var catalog = enabledFactory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
        var entries = ResolveEntries(catalog, 201, 1, [1, 2]);
        await GrantSkillPointsAsync(enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId,
            entries.Sum(entry => entry.SkillPointCost) * 2);

        var stale = entries.ToArray();
        Assert.True(catalog.TryResolve(201, 0, 2, 2, 3, 1, 0, out var staleRule));
        stale[1] = Assert.IsType<UnitSkillLevelUpRule>(staleRule);
        var staleResponse = await PostAsync(protocol, "/api", session, BuildRequest(201, stale), "batch-stale-later-001");
        Assert.Equal(HttpStatusCode.BadRequest, staleResponse.StatusCode);
        Assert.Equal("unit_skill_level_conflict", ErrorCode(staleResponse));

        const string operationId = "batch-cross-shape-001";
        var single = await PostAsync(protocol, "/api", session, BuildRequest(201, [entries[0]]), operationId);
        Assert.Equal(HttpStatusCode.OK, single.StatusCode);
        var batchConflict = await PostAsync(protocol, "/api", session, BuildRequest(201, entries), operationId);
        Assert.Equal(HttpStatusCode.BadRequest, batchConflict.StatusCode);
        Assert.Equal("unit_skill_level_up_operation_conflict", ErrorCode(batchConflict));

        var secondSession = await EstablishSessionAsync(protocol, "/api");
        var secondUserId = long.Parse(secondSession.UserId, CultureInfo.InvariantCulture);
        await GrantSkillPointsAsync(enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            secondUserId, entries.Sum(entry => entry.SkillPointCost));
        const string reverseOperationId = "batch-cross-shape-reverse-001";
        var batchFirst = await PostAsync(protocol, "/api", secondSession, BuildRequest(201, entries), reverseOperationId);
        Assert.Equal(HttpStatusCode.OK, batchFirst.StatusCode);
        var singleConflict = await PostAsync(protocol, "/api", secondSession,
            BuildRequest(201, [entries[0]]), reverseOperationId);
        Assert.Equal(HttpStatusCode.BadRequest, singleConflict.StatusCode);
        Assert.Equal("unit_skill_level_up_operation_conflict", ErrorCode(singleConflict));

        Assert.Single((await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None))
            , entry => entry.SourceKind == "unit_skill_level_up");
    }

    [Fact]
    public async Task BatchResponseFactoryFailureAndSameIdConcurrencyLeaveOneAtomicOutcome()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var catalog = enabledFactory.Services.GetRequiredService<UnitSkillLevelUpCatalog>();
        var entries = ResolveEntries(catalog, 201, 1, [1, 2]);
        var total = entries.Sum(entry => entry.SkillPointCost);
        await GrantSkillPointsAsync(enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(), userId, total);

        var command = CreateCommand(session, 201, entries, "batch-response-exception-001");
        await Assert.ThrowsAsync<InvalidOperationException>(() => enabledFactory.Services
            .GetRequiredService<IUnitSkillLevelUpStore>()
            .LevelUpBatchAsync(command, (_, _) => throw new InvalidOperationException("response failed"), CancellationToken.None));
        Assert.Empty(await enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>()
            .GetUnitSkillsAsync(userId, CancellationToken.None));

        var request = BuildRequest(201, entries);
        var concurrent = await Task.WhenAll(
            PostAsync(protocol, "/api", session, JsonNode.Parse(request.ToJsonString())!.AsObject(), "batch-concurrent-001"),
            PostAsync(protocol, "/api", session, JsonNode.Parse(request.ToJsonString())!.AsObject(), "batch-concurrent-001"));
        Assert.All(concurrent, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.Single((await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None))
            , entry => entry.SourceKind == "unit_skill_level_up");
    }

    [Fact]
    public async Task HeaderlessBatchReplaysWithinTheCompatibilityWindow()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var entries = ResolveEntries(enabledFactory.Services.GetRequiredService<UnitSkillLevelUpCatalog>(), 201, 1, [1, 2]);
        await GrantSkillPointsAsync(enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            userId, entries.Sum(entry => entry.SkillPointCost));
        var request = BuildRequest(201, entries);

        var first = await PostAsync(protocol, "/api0000", session, request, operationId: null);
        var replay = await PostAsync(protocol, "/api0000", session,
            JsonNode.Parse(request.ToJsonString())!.AsObject(), operationId: null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Single((await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
            .ListAssetLedgerAsync(userId, CancellationToken.None))
            , entry => entry.SourceKind == "unit_skill_level_up");
    }

    private WebApplicationFactory<Program> CreateEnabledFactory() => factory.WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment("ReleaseCandidate");
        builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
        builder.UseSetting("Unit:EnableSkillLevelUp", "true");
        builder.UseSetting("LostFlag:RequireSessionId", "true");
    });

    private static IReadOnlyList<UnitSkillLevelUpRule> ResolveEntries(
        UnitSkillLevelUpCatalog catalog, int unitId, int unitRank, IReadOnlyList<int> slots, int afterLevel = 2) =>
        slots.Select(slot =>
        {
            Assert.True(catalog.TryResolve(unitId, UnitSkillLevelUpCatalog.LearningType, slot, 1, afterLevel,
                unitRank, promotionLevel: 0, out var rule));
            return Assert.IsType<UnitSkillLevelUpRule>(rule);
        }).ToArray();

    private static UnitSkillLevelUpBatchCommand CreateCommand(
        SessionCredentials session, int unitId, IReadOnlyList<UnitSkillLevelUpRule> rules, string operationId)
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

    private static async Task GrantSkillPointsAsync(IPlayerAssetTransactionStore store, long userId, int amount)
    {
        var key = $"unit-skill-batch-seed-{Guid.NewGuid():N}";
        var result = await store.TransactAsync(new PlayerAssetTransactionCommand(userId, key, key,
            "unit_skill_batch_test_seed", 0,
            [new PlayerAssetMutation(FirstNormalStageSettlementPolicy.SkillPointAssortmentType, 0, amount)],
            "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static Task<ProtocolHttpResponse> PostAsync(ProtocolTestClient protocol, string prefix,
        SessionCredentials session, JsonObject body, string? operationId) => protocol.PostEncryptedAsync(
        $"{prefix}/unit/skill_level_up", session.CryptoKey, body, session.UserId, session.AccessToken,
        session.SessionId, operationId: operationId);

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>();

    private static void StringifyEntryNumbers(JsonObject request)
    {
        foreach (var entry in request["unit_skills"]!.AsArray().Select(node => node!.AsObject()))
        {
            foreach (var property in new[] { "learning_type", "skill_slot", "use_skill_pt", "before_level", "after_level" })
            {
                entry[property] = entry[property]!.GetValue<int>().ToString(CultureInfo.InvariantCulture);
            }
        }
    }

    private static void AssertResponseSkills(JsonObject body, int unitId, IReadOnlyList<UnitSkillLevelUpRule> rules)
    {
        var unit = Assert.Single(body["user_units"]!.AsArray(), candidate =>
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
        var uuid = $"unit-skill-batch-{Guid.NewGuid():N}";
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
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(userId, cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"), uuid);
    }

    private static string RequiredString(JsonObject node, string name) =>
        node[name]?.GetValue<string>() ?? throw new InvalidOperationException($"Missing {name}.");

    private sealed record SessionCredentials(string UserId, string CryptoKey, string AccessToken,
        string SessionId, string DeviceUuid);
}
