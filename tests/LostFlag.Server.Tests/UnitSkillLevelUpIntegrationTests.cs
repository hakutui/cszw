using System.Net;
using System.Net.Http.Json;
using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitSkillLevelUpIntegrationTests : IClassFixture<LostFlagFactory>
{
    private readonly LostFlagFactory factory;

    public UnitSkillLevelUpIntegrationTests(LostFlagFactory factory)
    {
        this.factory = factory;
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EnabledExactMinagiSkillLevelUpDebitsOnceAndProjectsAfterReplay(string prefix)
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        await GrantSkillPointsAsync(
            enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            long.Parse(session.UserId));

        var before = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal("240", before["user_status"]!["skill_point"]!.GetValue<string>());
        Assert.Empty(GetMinagiSkills(before["user_units"]!.AsArray()));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/skill_level_up",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(new[] { "user_status", "user_units", "opened_event_ids" }, body.Select(entry => entry.Key));
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        Assert.Equal("0", body["user_status"]!["skill_point"]!.GetValue<string>());
        AssertUnitSkillLevel(body["user_units"]!.AsArray(), "2");

        var preload = await ReadPreloadAsync(protocol, prefix, session);
        var home = await ReadHomeAsync(protocol, prefix, session);
        Assert.Equal("0", preload["user_status"]!["skill_point"]!.GetValue<string>());
        Assert.Equal(
            preload["user_units"]!.ToJsonString(),
            home["user_units"]!.ToJsonString());
        AssertUnitSkillLevel(preload["user_units"]!.AsArray(), "2");

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/skill_level_up",
            session.CryptoKey,
            BuildExactRequest(
                session,
                reversePropertyOrder: true,
                includeBodyIdentity: true,
                stringifyNumbers: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
        Assert.Equal(body.ToJsonString(), replayBody.ToJsonString());
        Assert.Equal(
            1,
            (await store.ListAssetLedgerAsync(long.Parse(session.UserId), CancellationToken.None))
                .Count(entry => entry.SourceKind == "unit_skill_level_up"));

        var conflicting = BuildExactRequest(session);
        var conflictSkill = conflicting["unit_skills"]!.AsArray()[0]!.AsObject();
        conflictSkill["before_level"] = 2;
        conflictSkill["after_level"] = 3;
        var conflict = await protocol.PostEncryptedAsync(
            $"{prefix}/unit/skill_level_up",
            session.CryptoKey,
            conflicting,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "insufficient_skill_points",
            conflict.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Equal(
            1,
            (await store.ListAssetLedgerAsync(long.Parse(session.UserId), CancellationToken.None))
                .Count(entry => entry.SourceKind == "unit_skill_level_up"));
    }

    [Fact]
    public async Task EnabledExactMinagiTraitLevelUpDebitsOnceAndProjectsSlotTwo()
    {
        using var enabledFactory = CreateEnabledFactory(enableStarterSkillProjection: true);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        await GrantSkillPointsAsync(
            enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            long.Parse(session.UserId));

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildTraitRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("0", body["user_status"]!["skill_point"]!.GetValue<string>());
        var skills = GetMinagiSkills(body["user_units"]!.AsArray());
        var active = Assert.Single(skills, node => node!["slot"]!.GetValue<string>() == "1");
        Assert.Equal("400020101", active!["skill_id"]!.GetValue<string>());
        Assert.Equal("1", active["skill_level"]!.GetValue<string>());
        var trait = Assert.Single(skills, node => node!["slot"]!.GetValue<string>() == "2");
        Assert.Equal("100020101", trait!["skill_id"]!.GetValue<string>());
        Assert.Equal("2", trait["skill_level"]!.GetValue<string>());

        var replay = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildTraitRequest(
                session,
                reversePropertyOrder: true,
                includeBodyIdentity: true,
                stringifyNumbers: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
        Assert.Equal(body.ToJsonString(), replayBody.ToJsonString());
        Assert.Equal(
            1,
            (await store.ListAssetLedgerAsync(long.Parse(session.UserId), CancellationToken.None))
                .Count(entry => entry.SourceKind == "unit_skill_level_up"));
        var persisted = await enabledFactory.Services
            .GetRequiredService<IPlayerUnitSkillReader>()
            .GetUnitSkillsAsync(long.Parse(session.UserId), CancellationToken.None);
        var persistedTrait = Assert.Single(
            persisted,
            skill => skill.UnitId == 201 && skill.SkillSlot == 2);
        Assert.Equal(100020101, persistedTrait.SkillId);
        Assert.Equal(2, persistedTrait.SkillLevel);
    }

    [Fact]
    public async Task EnabledCatalogSupportsAnotherUnitMultiLevelUpgradeAndOperationReplay()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        await GrantSkillPointsAsync(assets, userId, 480);

        var request = BuildSkillRequest(
            unitId: 101,
            skillSlot: 1,
            beforeLevel: 1,
            afterLevel: 3,
            useSkillPoints: 480);
        const string operationId = "unit-skill-101-multilevel-001";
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
        Assert.Equal("0", firstBody["user_status"]!["skill_point"]!.GetValue<string>());
        AssertSkillLevel(firstBody["user_units"]!.AsArray(), 101, 1, 400010101, 3);

        var replay = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            JsonNode.Parse(request.ToJsonString())!.AsObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            firstBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

        var conflict = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(
            "unit_skill_level_up_operation_conflict",
            conflict.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Equal(
            1,
            (await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(userId, CancellationToken.None))
                .Count(entry => entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation));
    }

    [Fact]
    public async Task EnabledCatalogRejectsIncorrectCumulativeCostWithoutMutation()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var assets = enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        await GrantSkillPointsAsync(assets, userId, 720);

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildSkillRequest(
                unitId: 101,
                skillSlot: 1,
                beforeLevel: 1,
                afterLevel: 3,
                useSkillPoints: 720),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: "unit-skill-101-wrong-cost-001");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unsupported_unit_skill_level_up",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        Assert.Equal(720, (await assets.GetAssetsAsync(userId, CancellationToken.None)).SkillPoints);
        Assert.Empty(await enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>()
            .GetUnitSkillsAsync(userId, CancellationToken.None));
        Assert.DoesNotContain(
            await enabledFactory.Services.GetRequiredService<IBattleSettlementStore>()
                .ListAssetLedgerAsync(userId, CancellationToken.None),
            entry => entry.SourceKind == UnitSkillLevelUpProgressionPolicy.Operation);
    }

    [Fact]
    public async Task EnabledLevelUpRejectsInsufficientBalanceWithoutCreatingSkillState()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "insufficient_skill_points",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var reader = enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>();
        Assert.Empty(await reader.GetUnitSkillsAsync(long.Parse(session.UserId), CancellationToken.None));
        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.Empty(await store.ListAssetLedgerAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.Equal(
            0,
            (await store.GetAssetsAsync(long.Parse(session.UserId), CancellationToken.None)).SkillPoints);
    }

    [Fact]
    public async Task EnabledLevelUpRejectsMismatchedOptionalBodyIdentityWithoutMutation()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var request = BuildExactRequest(session, includeBodyIdentity: true);
        request["uuid"] = "different-device";

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_unit_skill_level_up_identity",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        var reader = enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>();
        Assert.Empty(await reader.GetUnitSkillsAsync(long.Parse(session.UserId), CancellationToken.None));
    }

    [Fact]
    public async Task EnabledLevelUpRejectsMalformedOptionalBodyIdentityWithoutServerError()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var request = BuildExactRequest(session, includeBodyIdentity: true);
        request["uuid"] = new JsonObject { ["unexpected"] = "object" };

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            request,
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_unit_skill_level_up_body",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
        var reader = enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>();
        Assert.Empty(await reader.GetUnitSkillsAsync(long.Parse(session.UserId), CancellationToken.None));
    }

    [Fact]
    public async Task EnabledLevelUpKeepsDiagnosticStarterFallbackForUnpersistedSlots()
    {
        using var enabledFactory = CreateEnabledFactory(enableStarterSkillProjection: true);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        await GrantSkillPointsAsync(
            enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            long.Parse(session.UserId));

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var skills = GetMinagiSkills(body["user_units"]!.AsArray());
        AssertUnitSkillLevel(body["user_units"]!.AsArray(), "2");
        var passive = Assert.Single(
            skills,
            node => node!["slot"]!.GetValue<string>() == "2");
        Assert.Equal("100020101", passive!["skill_id"]!.GetValue<string>());
        Assert.Equal("1", passive["skill_level"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("status_only")]
    [InlineData("unit_only")]
    [InlineData("unit_empty_array")]
    [InlineData("common_plural_units")]
    public async Task IsolatedResponseProbeStoresTheSelectedMinimalShape(string responseProbe)
    {
        using var enabledFactory = CreateEnabledFactory(responseProbe: responseProbe);
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var store = enabledFactory.Services.GetRequiredService<IBattleSettlementStore>();
        await GrantSkillPointsAsync(
            enabledFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>(),
            long.Parse(session.UserId));

        var response = await protocol.PostEncryptedAsync(
            "/api/unit/skill_level_up",
            session.CryptoKey,
            BuildExactRequest(session),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var expectedKeys = responseProbe switch
        {
            "empty" => Array.Empty<string>(),
            "status_only" => ["user_status"],
            "unit_only" => ["user_unit"],
            "unit_empty_array" => ["user_status", "user_unit"],
            "common_plural_units" => ["user_status", "user_units"],
            _ => throw new InvalidOperationException($"Unknown probe {responseProbe}.")
        };
        // The executor appends this common native field after the selected probe.
        Assert.Equal(expectedKeys.Append("opened_event_ids"), body.Select(entry => entry.Key));
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        if (responseProbe == "unit_empty_array")
        {
            Assert.Empty(body["user_unit"]!.AsArray());
        }
        if (responseProbe == "common_plural_units")
        {
            var units = body["user_units"]!.AsArray();
            Assert.Equal("201", units[0]!["unit_id"]!.GetValue<string>());
            Assert.Equal("2", units[0]!["skills"]![0]!["skill_level"]!.GetValue<string>());
        }
        Assert.Equal(
            1,
            (await store.ListAssetLedgerAsync(long.Parse(session.UserId), CancellationToken.None))
                .Count(entry => entry.SourceKind == "unit_skill_level_up"));
    }

    [Fact]
    public async Task EnabledLevelUpRejectsPlaintextBeforeAnyMutation()
    {
        using var enabledFactory = CreateEnabledFactory();
        using var client = enabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var payload = new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "7.4.0-local",
                ["user_id"] = session.UserId,
                ["access_token"] = session.AccessToken,
                ["device_type"] = "1",
                ["session_id"] = session.SessionId,
                ["crypto_key"] = session.CryptoKey
            },
            ["body"] = BuildExactRequest(session)
        };

        using var response = await client.PostAsJsonAsync(
            "/api0000/unit/skill_level_up",
            payload);
        var envelope = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "plaintext_disabled",
            envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var reader = enabledFactory.Services.GetRequiredService<IPlayerUnitSkillReader>();
        Assert.Empty(await reader.GetUnitSkillsAsync(long.Parse(session.UserId), CancellationToken.None));
    }

    private WebApplicationFactory<Program> CreateEnabledFactory(
        bool enableStarterSkillProjection = false,
        string? responseProbe = null) =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseEnvironment("ReleaseCandidate");
                builder.UseSetting("Runtime:Tier", "ReleaseCandidate");
                builder.UseSetting("Unit:EnableSkillLevelUp", "true");
                if (responseProbe is not null)
                {
                    builder.UseSetting("Unit:SkillLevelUpResponseProbe", responseProbe);
                }
                if (enableStarterSkillProjection)
                {
                    builder.UseSetting("Quest:EnablePublishedStages", "true");
                    builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                    builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                    builder.UseSetting("Quest:EnableStarterSkillCompatibilityProjection", "true");
                }
            });

    private static async Task GrantSkillPointsAsync(
        IPlayerAssetTransactionStore store,
        long userId,
        int amount = FirstUnitSkillLevelUpPolicy.SkillPointCost)
    {
        var operationKey = $"unit-skill-funding-{Guid.NewGuid():N}";
        var result = await store.TransactAsync(
            new PlayerAssetTransactionCommand(
                userId,
                operationKey,
                operationKey,
                "unit_skill_test_seed",
                0,
                [new PlayerAssetMutation(
                    FirstNormalStageSettlementPolicy.SkillPointAssortmentType,
                    0,
                    amount)],
                "{}",
                DateTimeOffset.UtcNow),
            CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, result.Status);
    }

    private static JsonObject BuildSkillRequest(
        int unitId,
        int skillSlot,
        int beforeLevel,
        int afterLevel,
        int useSkillPoints) =>
        new()
        {
            ["unit_id"] = unitId,
            ["unit_skills"] = new JsonArray
            {
                new JsonObject
                {
                    ["learning_type"] = 0,
                    ["skill_slot"] = skillSlot,
                    ["use_skill_pt"] = useSkillPoints,
                    ["before_level"] = beforeLevel,
                    ["after_level"] = afterLevel
                }
            }
        };

    private static JsonObject BuildExactRequest(
        SessionCredentials session,
        bool reversePropertyOrder = false,
        bool includeBodyIdentity = false,
        bool stringifyNumbers = false)
    {
        JsonNode Number(int value) => stringifyNumbers
            ? JsonValue.Create(value.ToString(CultureInfo.InvariantCulture))!
            : JsonValue.Create(value)!;
        var skill = reversePropertyOrder
            ? new JsonObject
            {
                ["after_level"] = Number(2),
                ["before_level"] = Number(1),
                ["use_skill_pt"] = Number(240),
                ["skill_slot"] = Number(1),
                ["learning_type"] = Number(0)
            }
            : new JsonObject
            {
                ["learning_type"] = Number(0),
                ["skill_slot"] = Number(1),
                ["use_skill_pt"] = Number(240),
                ["before_level"] = Number(1),
                ["after_level"] = Number(2)
            };
        var request = reversePropertyOrder
            ? new JsonObject
            {
                ["unit_skills"] = new JsonArray(skill),
                ["unit_id"] = Number(201)
            }
            : new JsonObject
            {
                ["unit_id"] = Number(201),
                ["unit_skills"] = new JsonArray(skill)
            };
        if (includeBodyIdentity)
        {
            request["user_id"] = session.UserId;
            request["uuid"] = session.DeviceUuid;
        }

        return request;
    }

    private static JsonObject BuildTraitRequest(
        SessionCredentials session,
        bool reversePropertyOrder = false,
        bool includeBodyIdentity = false,
        bool stringifyNumbers = false)
    {
        JsonNode Number(int value) => stringifyNumbers
            ? JsonValue.Create(value.ToString(CultureInfo.InvariantCulture))!
            : JsonValue.Create(value)!;
        var skill = reversePropertyOrder
            ? new JsonObject
            {
                ["after_level"] = Number(2),
                ["before_level"] = Number(1),
                ["use_skill_pt"] = Number(240),
                ["skill_slot"] = Number(2),
                ["learning_type"] = Number(0)
            }
            : new JsonObject
            {
                ["learning_type"] = Number(0),
                ["skill_slot"] = Number(2),
                ["use_skill_pt"] = Number(240),
                ["before_level"] = Number(1),
                ["after_level"] = Number(2)
            };
        var request = reversePropertyOrder
            ? new JsonObject
            {
                ["unit_skills"] = new JsonArray(skill),
                ["unit_id"] = Number(201)
            }
            : new JsonObject
            {
                ["unit_id"] = Number(201),
                ["unit_skills"] = new JsonArray(skill)
            };
        if (includeBodyIdentity)
        {
            request["user_id"] = session.UserId;
            request["uuid"] = session.DeviceUuid;
        }

        return request;
    }

    private static void AssertUnitSkillLevel(JsonArray units, string expectedLevel)
    {
        var active = Assert.Single(
            GetMinagiSkills(units),
            node => node!["slot"]!.GetValue<string>() == "1");
        Assert.Equal("400020101", active!["skill_id"]!.GetValue<string>());
        Assert.Equal(expectedLevel, active["skill_level"]!.GetValue<string>());
    }

    private static void AssertSkillLevel(
        JsonArray units,
        int unitId,
        int slot,
        int skillId,
        int level)
    {
        var unit = Assert.Single(
            units,
            node => node!["unit_id"]!.GetValue<string>() ==
                    unitId.ToString(CultureInfo.InvariantCulture));
        var skill = Assert.Single(
            unit!["skills"]!.AsArray(),
            node => node!["slot"]!.GetValue<string>() ==
                    slot.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(skillId.ToString(CultureInfo.InvariantCulture), skill!["skill_id"]!.GetValue<string>());
        Assert.Equal(level.ToString(CultureInfo.InvariantCulture), skill["skill_level"]!.GetValue<string>());
    }

    private static JsonArray GetMinagiSkills(JsonArray units)
    {
        var minagi = Assert.Single(
            units,
            node => node!["unit_id"]!.GetValue<string>() == "201");
        return minagi!["skills"]!.AsArray();
    }

    private static async Task<JsonObject> ReadPreloadAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<JsonObject> ReadHomeAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"unit-skill-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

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
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            uuid);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
