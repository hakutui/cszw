using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TrainingEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api", 3000000000L)]
    [InlineData("/api0000", 10000000000L)]
    public async Task NumericTrainingFinishAcceptsWideDamageAndReplays(string prefix, long damage)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var start = await PostAsync(protocol, prefix, "training_start", session, StartBody());
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var body = FinishBody();
        body["total_bring_damage"] = damage;
        var first = await PostAsync(protocol, prefix, "training_finish", session, body, "wide-training-finish");
        var replay = await PostAsync(protocol, prefix, "training_finish", session, body.DeepClone().AsObject(), "wide-training-finish");
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(protocol.DecryptResponseBody(first, session.CryptoKey).ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PatchedDummyEntersFinishesAndKeepsAllThreeDailyEntries(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, clientVersion: 218,
            nativeAppVersion: Client195PatchCompatibility.Marker);
        var session = await EstablishSessionAsync(protocol, prefix);
        var body = StartBody(); body["stage_id"] = 404;
        var start = await PostAsync(protocol, prefix, "training_start", session, body);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Equal("3", protocol.DecryptResponseBody(start, session.CryptoKey)["user_training_status"]!["limit_num"]!.ToString());
        var finishBody = FinishBody(); finishBody["battle_result_type"] = 2;
        finishBody["elapsed_time"] = 600;
        finishBody["enemies"] = new JsonArray(new JsonObject { ["pos"] = 2, ["hp"] = 100_000_000_000L });
        finishBody["units"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["hp"] = 1000, ["life"] = 0 });
        var finish = await PostAsync(protocol, prefix, "training_finish", session, finishBody, "dummy404-finish");
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var result = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal("3", result["user_training_status"]!["limit_num"]!.ToString());
        Assert.Empty(result["rewards"]!.AsArray());
        var home = await protocol.PostEncryptedAsync(prefix + "/user/home", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Contains(protocol.DecryptResponseBody(home, session.CryptoKey)["user_trainings"]!.AsArray(),
            x => x!["stage_id"]!.ToString() == "404");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task StartFinishAndHomeProjectionCloseOneEncryptedTrainingRun(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var startBody = StartBody();

        var start = await PostAsync(
            protocol,
            prefix,
            "training_start",
            session,
            startBody);
        var startReplay = await PostAsync(
            protocol,
            prefix,
            "training_start",
            session,
            startBody.DeepClone().AsObject());

        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.Equal(HttpStatusCode.OK, startReplay.StatusCode);
        var startResponse = protocol.DecryptResponseBody(start, session.CryptoKey);
        Assert.Equal(
            startResponse.ToJsonString(),
            protocol.DecryptResponseBody(startReplay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            "2",
            RequiredString(startResponse["user_training_status"]!.AsObject(), "limit_num"));

        var finishBody = FinishBody();
        var finish = await PostAsync(
            protocol,
            prefix,
            "training_finish",
            session,
            finishBody,
            "training-finish-http-401");
        var finishReplay = await PostAsync(
            protocol,
            prefix,
            "training_finish",
            session,
            finishBody.DeepClone().AsObject(),
            "training-finish-http-401");

        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        Assert.Equal(HttpStatusCode.OK, finishReplay.StatusCode);
        var finishResponse = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal(
            finishResponse.ToJsonString(),
            protocol.DecryptResponseBody(finishReplay, session.CryptoKey).ToJsonString());
        Assert.Equal("1", RequiredString(finishResponse, "is_first_clear"));
        Assert.Equal(
            new[] { "402" },
            finishResponse["released_training_ids"]!
                .AsArray()
                .Select(item => item!.GetValue<string>()));
        Assert.Equal(
            new[] { "50", "50", "50" },
            finishResponse["stage_mission_statuses"]!
                .AsArray()
                .Select(item => item!.GetValue<string>()));
        var reward = finishResponse["reward"]!.AsObject();
        // 5200 from the stage drop box plus 5000 from mission 1012 (>=3 survivors).
        Assert.Equal("10200", RequiredString(reward, "ordinary_coin"));
        Assert.Equal("70", RequiredString(reward, "skill_point"));
        Assert.Equal("660", RequiredString(reward, "user_exp"));
        Assert.Equal("30", RequiredString(reward, "unit_exp"));
        var players = factory.Services.GetRequiredService<IPlayerStore>();
        var persisted = await players.GetAuthorizedAsync(long.Parse(session.UserId), session.AccessToken,
            session.SessionId, true, CancellationToken.None);
        Assert.Equal(660, persisted!.UserExp);
        // Unit EXP is capped by the newly reached player rank.
        Assert.Equal(23, persisted.Units.Single(u => u.UnitId == 101).Exp);

        var home = await protocol.PostEncryptedAsync(
            $"{prefix}/user/home",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, home.StatusCode);
        var homeBody = protocol.DecryptResponseBody(home, session.CryptoKey);
        Assert.Equal(
            new[] { "401", "402" },
            homeBody["released_training_ids"]!
                .AsArray()
                .Select(item => item!.GetValue<string>()));
        Assert.Equal(
            "2",
            RequiredString(
                Assert.Single(homeBody["user_training_statuses"]!.AsArray())!.AsObject(),
                "limit_num"));
        var stages = homeBody["user_trainings"]!.AsArray();
        Assert.Equal("1", RequiredString(Stage(stages, "401"), "is_cleared"));
        Assert.Equal("1", RequiredString(Stage(stages, "402"), "is_opened"));
        Assert.Equal("0", RequiredString(Stage(stages, "403"), "is_opened"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LegacySkipAndRecoveryReplayWithoutDuplicateRewardsOrItemDebit(string prefix)
    {
        using var recoveryFactory = factory.WithWebHostBuilder(
            builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<InMemoryBattleSettlementStore>();
                services.AddSingleton(new InMemoryBattleSettlementStore(
                    initialAssetsFactory: _ => new PlayerAssetBalances(
                        0,
                        0,
                        0,
                        [new PlayerAssetItemBalance(TrainingContentCatalog.RecoveryItemId, 2)])));
            }));
        using var client = recoveryFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        Assert.Equal(
            HttpStatusCode.OK,
            (await PostAsync(
                protocol,
                prefix,
                "training_start",
                session,
                StartBody())).StatusCode);
        Assert.Equal(
            HttpStatusCode.OK,
            (await PostAsync(
                protocol,
                prefix,
                "training_finish",
                session,
                FinishBody(),
                "training-finish-before-skip")).StatusCode);

        var skipBody = new JsonObject
        {
            ["stage_id"] = 401,
            ["deck_id"] = 1,
            ["skip_num"] = 1
        };
        var skip = await PostAsync(
            protocol,
            prefix,
            "battle_skip",
            session,
            skipBody);
        var skipReplay = await PostAsync(
            protocol,
            prefix,
            "battle_skip",
            session,
            skipBody.DeepClone().AsObject());
        Assert.Equal(HttpStatusCode.OK, skip.StatusCode);
        Assert.Equal(HttpStatusCode.OK, skipReplay.StatusCode);
        var skipResponse = protocol.DecryptResponseBody(skip, session.CryptoKey);
        Assert.Equal(
            skipResponse.ToJsonString(),
            protocol.DecryptResponseBody(skipReplay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            "1",
            RequiredString(skipResponse["user_training_status"]!.AsObject(), "limit_num"));
        Assert.Equal("5200", RequiredString(skipResponse["reward"]!.AsObject(), "ordinary_coin"));
        Assert.Equal("660", RequiredString(skipResponse["reward"]!.AsObject(), "user_exp"));
        Assert.Equal("30", RequiredString(skipResponse["reward"]!.AsObject(), "unit_exp"));
        var players = recoveryFactory.Services.GetRequiredService<IPlayerStore>();
        var persisted = await players.GetAuthorizedAsync(long.Parse(session.UserId), session.AccessToken,
            session.SessionId, true, CancellationToken.None);
        Assert.Equal(1320, persisted!.UserExp);
        Assert.Equal(47, persisted.Units.Single(u => u.UnitId == 101).Exp);

        var recoveryBody = new JsonObject
        {
            ["category_id"] = TrainingContentCatalog.CategoryId,
            ["use_num"] = 1
        };
        var recovery = await PostAsync(
            protocol,
            prefix,
            "limit_recovery",
            session,
            recoveryBody);
        var recoveryReplay = await PostAsync(
            protocol,
            prefix,
            "limit_recovery",
            session,
            recoveryBody.DeepClone().AsObject());
        Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
        Assert.Equal(HttpStatusCode.OK, recoveryReplay.StatusCode);
        var recoveryResponse = protocol.DecryptResponseBody(recovery, session.CryptoKey);
        Assert.Equal(
            recoveryResponse.ToJsonString(),
            protocol.DecryptResponseBody(recoveryReplay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            "2",
            RequiredString(recoveryResponse["user_training_status"]!.AsObject(), "limit_num"));

        var assets = await recoveryFactory.Services
            .GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(long.Parse(session.UserId), CancellationToken.None);
        // Clear + skip each pay the drop box (5200 zen / 70 SP); the clear additionally banks
        // the three official missions once -- 1011 (20 free stone), 1012 (5000 zen),
        // 1013 (5 skip tickets) -- plus the 30 free stone all-missions bonus.
        Assert.Equal(140, assets.SkillPoints);
        Assert.Equal(10_400 + 5_000, assets.OrdinaryCoin);
        Assert.Equal(20 + 30, assets.FreeCoin);
        Assert.Equal(
            5,
            assets.Items.Single(item =>
                item.ItemId == TrainingContentCatalog.FourSurvivorsMissionRewardItemId).Amount);
        Assert.Equal(
            1,
            assets.Items.Single(item =>
                item.ItemId == TrainingContentCatalog.RecoveryItemId).Amount);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EveryTrainingMutationRequiresTheCurrentGameSession(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var requests = new[]
        {
            ("training_start", StartBody()),
            ("training_finish", FinishBody()),
            ("battle_skip", new JsonObject
            {
                ["stage_id"] = 401,
                ["deck_id"] = 1,
                ["skip_num"] = 1
            }),
            ("limit_recovery", new JsonObject
            {
                ["category_id"] = TrainingContentCatalog.CategoryId,
                ["use_num"] = 1
            })
        };

        foreach (var (route, body) in requests)
        {
            var missingSession = await protocol.PostEncryptedAsync(
                $"{prefix}/training/{route}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken);
            Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
            Assert.Equal(
                "unauthorized",
                RequiredString(missingSession.Envelope["error"]!.AsObject(), "code"));

            var forgedSession = await protocol.PostEncryptedAsync(
                $"{prefix}/training/{route}",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                $"{session.SessionId}-forged");
            Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
            Assert.Equal(
                "unauthorized",
                RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));
        }
    }

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol,
        string prefix,
        string route,
        SessionCredentials session,
        JsonObject body,
        string? operationId = null) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/training/{route}",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

    private static JsonObject StartBody() =>
        new()
        {
            ["stage_id"] = 401,
            ["category_id"] = TrainingContentCatalog.CategoryId,
            ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray
            {
                new JsonObject
                {
                    ["pos"] = 1,
                    ["unit_id"] = 101
                }
            }
        };

    // The client always reports the whole party in "units", downed members included, and the
    // official missions 1011/1012/1013 are scored from how many of them finished with hp > 0.
    private static JsonObject FinishBody(int survivors = 4) =>
        new()
        {
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 30,
            ["units"] = new JsonArray(Enumerable
                .Range(0, 4)
                .Select(index => (JsonNode?)new JsonObject
                {
                    ["pos"] = index + 1,
                    ["unit_id"] = 101 + index,
                    ["hp"] = index < survivors ? 1_000 : 0,
                    ["life"] = 0
                })
                .ToArray()),
            ["enemies"] = new JsonArray
            {
                new JsonObject { ["pos"] = 1, ["hp"] = 0 },
                new JsonObject { ["pos"] = 2, ["hp"] = 0 },
                new JsonObject { ["pos"] = 3, ["hp"] = 0 }
            }
        };

    private static JsonObject Stage(JsonArray stages, string stageId) =>
        stages.Single(stage =>
            RequiredString(stage!.AsObject(), "stage_id") == stageId)!.AsObject();

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"training-endpoints-{Guid.NewGuid():N}";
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
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}
