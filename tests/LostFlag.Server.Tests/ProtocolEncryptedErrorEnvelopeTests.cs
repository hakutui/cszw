using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Endpoints;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ProtocolEncryptedErrorEnvelopeTests
{
    [Theory]
    [InlineData("/api/raid/battle_start")]
    [InlineData("/api0000/raid/battle_skip")]
    [InlineData("/api/totalwar/battle_start")]
    [InlineData("/api0000/totalwar/commit_score_skip")]
    [InlineData("/api/totalwar/shop_buy_item")]
    [InlineData("/api0000/mission/reward_gain")]
    public async Task PieceCapacityRejectionKeepsPlayerOnPageWithoutSuccessCallback(string path)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var response = await ExecuteAsync(store,
            BuildEncryptedEnvelope(player, player.AccessToken, player.SessionId), ProtocolKeyMode.Session,
            (_, _) => throw new ProtocolException("specialized_piece_capacity_reached", "碎片上限3000，请先整理仓库。"), path);
        Assert.Equal(StatusCodes.Status200OK, response.Response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal("4200", error["code"]!.ToString());
        Assert.Equal("碎片仓库已达上限", error["cap"]!.ToString());
        Assert.Equal("50", Assert.Single(error["btns"]!.AsArray())!["type"]!.ToString());
        var body = JsonNode.Parse(new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(response.Envelope["body"]!.GetValue<string>(), player.CryptoKey))!.AsObject();
        Assert.Single(body);
        Assert.Equal("specialized_piece_capacity_reached", body["lostflag_error_reason"]!.ToString());
    }

    [Theory]
    [InlineData("expired-access-token", "use-current-session", "/api0000/test/error-envelope")]
    [InlineData("use-current-token", "", "/api0000/test/error-envelope")]
    [InlineData("expired-access-token", "use-current-session", "/api/quest/battle_skip")]
    [InlineData("use-current-token", "", "/api0000/quest/battle_skip")]
    [InlineData("expired-access-token", "use-current-session", "/api/deck/save_ruin_decks")]
    [InlineData("use-current-token", "", "/api0000/deck/save_ruin_decks")]
    [InlineData("expired-access-token", "use-current-session", "/api/deck/save_totalwar_decks")]
    [InlineData("use-current-token", "", "/api0000/deck/save_totalwar_decks")]
    [InlineData("expired-access-token", "use-current-session", "/api/deck/save_decks")]
    [InlineData("use-current-token", "", "/api0000/deck/save_decks")]
    [InlineData("expired-access-token", "use-current-session", "/api/deck/save_raid_decks")]
    [InlineData("use-current-token", "", "/api0000/deck/save_raid_decks")]
    [InlineData("expired-access-token", "use-current-session", "/api/deck/save_expedition_decks")]
    [InlineData("use-current-token", "", "/api0000/deck/save_expedition_decks")]
    public async Task DecodeUnauthorizedErrorsKeepEncryptedProtocolEnvelope(
        string accessToken,
        string sessionId,
        string requestPath)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var expectedAccessToken = accessToken == "use-current-token"
            ? player.AccessToken
            : accessToken;
        var expectedSessionId = sessionId == "use-current-session"
            ? player.SessionId
            : sessionId;
        var response = await ExecuteAsync(
            store,
            BuildEncryptedEnvelope(
                player,
                expectedAccessToken,
                expectedSessionId),
            ProtocolKeyMode.Session,
            (_, _) => throw new InvalidOperationException("The handler must not run."),
            requestPath);

        Assert.Equal(StatusCodes.Status400BadRequest, response.Response.StatusCode);
        AssertEncryptedError(
            response.Envelope,
            player.CryptoKey,
            "unauthorized",
            player.UserId.ToString(),
            expectedAccessToken);
    }

    [Theory]
    [InlineData("business_rule_rejected")]
    [InlineData("battle_insufficient_stamina")]
    [InlineData("battle_skip_ticket_insufficient")]
    public async Task HandlerProtocolErrorsKeepEncryptedProtocolEnvelope(string errorCode)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var response = await ExecuteAsync(
            store,
            BuildEncryptedEnvelope(player, player.AccessToken, player.SessionId),
            ProtocolKeyMode.Session,
            (_, _) => throw new ProtocolException(
                errorCode,
                "The requested operation is not available."));

        Assert.Equal(StatusCodes.Status400BadRequest, response.Response.StatusCode);
        AssertEncryptedError(
            response.Envelope,
            player.CryptoKey,
            errorCode,
            player.UserId.ToString(),
            player.AccessToken);
    }

    public static IEnumerable<object[]> DeckRejections()
    {
        foreach (var path in new[] { "/api/deck/save_decks", "/api0000/deck/save_decks",
            "/api/deck/save_raid_decks", "/api0000/deck/save_raid_decks",
            "/api/deck/save_expedition_decks", "/api0000/deck/save_expedition_decks",
            "/api/deck/save_ruin_decks", "/api0000/deck/save_ruin_decks",
            "/api/deck/save_totalwar_decks", "/api0000/deck/save_totalwar_decks",
            "/api/expedition/accept", "/api0000/expedition/accept",
            "/api/expedition/accept_auto", "/api0000/expedition/accept_auto" })
            foreach (var code in new[] { "invalid_deck_equipment_slot", "deck_equipment_without_unit" })
                foreach (var mode in new[] { "encrypted", "plaintext", "anonymous" })
                    yield return new object[] { path, code, mode };
    }

    [Theory]
    [MemberData(nameof(DeckRejections))]
    public async Task DeckRejectionsOnlyKeepAuthenticatedEncryptedRequestsOnPage(
        string path, string code, string mode)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var envelope = BuildEncryptedEnvelope(player, player.AccessToken, player.SessionId);
        var key = player.CryptoKey;
        if (mode == "plaintext") envelope["body"] = new JsonObject();
        if (mode == "anonymous")
        {
            key = ProtocolCrypto.FixedKey;
            var ciphertext = new ProtocolCrypto(TestMessageCipher.Instance).Encrypt("{}", key);
            envelope["header"]!["crypto_key"] = key;
            envelope["header"]!["hash"] = new ProtocolCrypto(TestMessageCipher.Instance).ComputeHash(ciphertext);
            envelope["body"] = ciphertext;
        }
        var response = await ExecuteAsync(store, envelope,
            mode == "anonymous" ? ProtocolKeyMode.Fixed : ProtocolKeyMode.Session,
            (_, _) => throw new ProtocolException(code, "Adjust the selected equipment."), path);
        var recoverable = mode == "encrypted";
        Assert.Equal(recoverable ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest,
            response.Response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal(recoverable ? "4200" : code, error["code"]!.GetValue<string>());
        var body = mode == "plaintext" ? response.Envelope["body"]!.AsObject() : JsonNode.Parse(
            new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(response.Envelope["body"]!.GetValue<string>(), key))!.AsObject();
        if (recoverable)
        {
            Assert.Equal("编队未保存", error["cap"]!.GetValue<string>());
            Assert.Contains("先卸下", error["mes"]!.GetValue<string>());
            Assert.Contains("再保存编队", error["mes"]!.GetValue<string>());
            if (code == "invalid_deck_equipment_slot")
                Assert.Contains("尚未解锁", error["mes"]!.GetValue<string>());
            Assert.Equal(code, error["reason"]!.GetValue<string>());
            Assert.Equal("50", Assert.Single(error["btns"]!.AsArray())!["type"]!.GetValue<string>());
            Assert.Equal(code, body["lostflag_error_reason"]!.GetValue<string>());
            Assert.Single(body); // No decks, success marker or common-response mutation.
        }
        else
        {
            Assert.Empty(error["btns"]!.AsArray());
            Assert.Empty(body);
        }
    }

    public static IEnumerable<object[]> TotalWarPieceRejections()
    {
        foreach (var path in new[] { "/api/totalwar/edit_kaleidoscope", "/api0000/totalwar/edit_kaleidoscope" })
            foreach (var mode in new[] { "encrypted", "plaintext", "anonymous" })
                yield return new object[] { path, mode };
    }

    [Theory]
    [MemberData(nameof(TotalWarPieceRejections))]
    public async Task TotalWarBattleRunningPieceRejectionKeepsAuthenticatedEditorOnPage(string path, string mode)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var envelope = BuildEncryptedEnvelope(player, player.AccessToken, player.SessionId);
        var key = player.CryptoKey;
        if (mode == "plaintext") envelope["body"] = new JsonObject();
        if (mode == "anonymous")
        {
            key = ProtocolCrypto.FixedKey;
            var ciphertext = new ProtocolCrypto(TestMessageCipher.Instance).Encrypt("{}", key);
            envelope["header"]!["crypto_key"] = key;
            envelope["header"]!["hash"] = new ProtocolCrypto(TestMessageCipher.Instance).ComputeHash(ciphertext);
            envelope["body"] = ciphertext;
        }
        var response = await ExecuteAsync(store, envelope,
            mode == "anonymous" ? ProtocolKeyMode.Fixed : ProtocolKeyMode.Session,
            (_, _) => throw new ProtocolException("specialized_battle_running",
                "请先完成当前封灭战再修改结晶。"), path);
        var recoverable = mode == "encrypted";
        Assert.Equal(recoverable ? StatusCodes.Status200OK : StatusCodes.Status400BadRequest,
            response.Response.StatusCode);
        var error = response.Envelope["error"]!.AsObject();
        Assert.Equal(recoverable ? "4200" : "specialized_battle_running", error["code"]!.GetValue<string>());
        var body = mode == "plaintext" ? response.Envelope["body"]!.AsObject() : JsonNode.Parse(
            new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(response.Envelope["body"]!.GetValue<string>(), key))!.AsObject();
        if (recoverable)
        {
            Assert.Equal("封灭操作未完成", error["cap"]!.GetValue<string>());
            Assert.Equal("specialized_battle_running", error["reason"]!.GetValue<string>());
            Assert.Equal("当前封灭战仍在进行，请完成或退出战斗后再修改神镜。", error["mes"]!.GetValue<string>());
            Assert.Equal("50", Assert.Single(error["btns"]!.AsArray())!["type"]!.GetValue<string>());
            Assert.Equal("specialized_battle_running", body["lostflag_error_reason"]!.GetValue<string>());
            Assert.Single(body);
        }
        else
        {
            Assert.Empty(error["btns"]!.AsArray());
            Assert.Empty(body);
        }
    }

    [Theory]
    [InlineData("/api/totalwar/dispose_totalwar_pieces", "specialized_battle_running")]
    [InlineData("/api0000/totalwar/dispose_totalwar_pieces", "specialized_battle_running")]
    [InlineData("/api/raid/edit_kaleidoscope", "specialized_battle_running")]
    [InlineData("/api0000/raid/edit_kaleidoscope", "specialized_battle_running")]
    [InlineData("/api/deck/save_ruin_decks", "invalid_ruin_deck")]
    [InlineData("/api0000/deck/save_ruin_decks", "deck_equipment_not_owned")]
    [InlineData("/api/deck/save_totalwar_decks", "invalid_specialized_deck")]
    [InlineData("/api0000/deck/save_totalwar_decks", "deck_equipment_not_owned")]
    [InlineData("/api/deck/save_raid_decks", "deck_equipment_not_owned")]
    [InlineData("/api0000/deck/save_expedition_decks", "invalid_expedition_deck")]
    public async Task UnlistedRoutesAndErrorsKeepTheirExistingFailureEnvelope(string path, string code)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var response = await ExecuteAsync(store, BuildEncryptedEnvelope(player, player.AccessToken, player.SessionId),
            ProtocolKeyMode.Session, (_, _) => throw new ProtocolException(code, "Rejected."), path);
        Assert.Equal(StatusCodes.Status400BadRequest, response.Response.StatusCode);
        AssertEncryptedError(response.Envelope, player.CryptoKey, code, player.UserId.ToString(), player.AccessToken);
    }

    [Theory]
    [InlineData("/api/deck/save_decks")]
    [InlineData("/api0000/deck/save_decks")]
    public async Task ReplacingTwoMirrorUnitWithLockedUnitRejectsWithoutChangingDeckAndAllowsUnloading(string path)
    {
        var store = new InMemoryPlayerStore();
        var player = await CreateSessionPlayerAsync(store);
        var original = new PlayerDeckRecord(1,
            [new PlayerDeckPositionRecord(1, 201, [new(1, 901), new(2, 902)])]);
        player = await ((IInMemoryPlayerMutationSessionGate)store).ExecuteAuthorizedPlayerMutationAsync(
            player.UserId, player.AccessToken, player.SessionId, player.DeviceUuid, current =>
            {
                var updated = current with { Units = current.Units
                    .Select(unit => unit.UnitId == 201 ? unit with { UnitRank = 4 } : unit).ToArray() };
                return new InMemoryAuthorizedPlayerMutation<PlayerRecord>(updated, updated);
            }, () => throw new InvalidOperationException("Fixture session must be valid."), CancellationToken.None);
        await store.ReplaceNormalDecksAsync(player.UserId, player.AccessToken, player.SessionId,
            [original], CancellationToken.None);
        var catalog = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot());
        var flow = new DeckFlowService(store, new TwoMirrorReader(), new EmptyPlayerEquipmentReader(store),
            catalog, NullLogger<DeckFlowService>.Instance);
        JsonObject Body(int secondMirror) => new()
        {
            ["user_decks"] = new JsonArray(new JsonObject
            {
                ["deck_id"] = 1, ["ruin_id"] = 0,
                ["positions"] = new JsonArray(new JsonObject
                {
                    ["pos"] = 1, ["unit_id"] = 101,
                    ["equipments"] = new JsonArray(
                        new JsonObject { ["slot"] = 1, ["auth_id"] = 901 },
                        new JsonObject { ["slot"] = 2, ["auth_id"] = secondMirror },
                        new JsonObject { ["slot"] = 3, ["auth_id"] = 0 },
                        new JsonObject { ["slot"] = 4, ["auth_id"] = 0 })
                })
            })
        };
        JsonObject Envelope(JsonObject body)
        {
            var envelope = BuildEncryptedEnvelope(player, player.AccessToken, player.SessionId);
            var ciphertext = new ProtocolCrypto(TestMessageCipher.Instance).Encrypt(body.ToJsonString(), player.CryptoKey);
            envelope["body"] = ciphertext;
            envelope["header"]!["hash"] = new ProtocolCrypto(TestMessageCipher.Instance).ComputeHash(ciphertext);
            return envelope;
        }
        // Persisted rank-four source really accepts both mirrors before replacing it.
        var sourceBody = Body(902);
        sourceBody["user_decks"]![0]!["positions"]![0]!["unit_id"] = 201;
        await flow.SaveDecksAsync(new ProtocolRequest(
            new ProtocolHeader { AccessToken = player.AccessToken, SessionId = player.SessionId },
            sourceBody, true, player.CryptoKey, player), CancellationToken.None);
        var before = DeckFlowService.BuildUserDecks((await store.GetByUserIdAsync(player.UserId, CancellationToken.None))!);
        var rejected = await ExecuteAsync(store, Envelope(Body(902)), ProtocolKeyMode.Session, flow.SaveDecksAsync, path);
        Assert.Equal(StatusCodes.Status200OK, rejected.Response.StatusCode);
        Assert.Equal("4200", rejected.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("invalid_deck_equipment_slot", rejected.Envelope["error"]!["reason"]!.ToString());
        Assert.Contains("先卸下", rejected.Envelope["error"]!["mes"]!.ToString());
        Assert.Equal("50", Assert.Single(rejected.Envelope["error"]!["btns"]!.AsArray())!["type"]!.ToString());
        Assert.True(JsonNode.DeepEquals(before, DeckFlowService.BuildUserDecks(
            (await store.GetByUserIdAsync(player.UserId, CancellationToken.None))!)));
        var corrected = await flow.SaveDecksAsync(new ProtocolRequest(
            new ProtocolHeader { AccessToken = player.AccessToken, SessionId = player.SessionId },
            Body(0), true, player.CryptoKey, player), CancellationToken.None);
        var position = Assert.Single(Assert.Single(corrected.Player!.Decks).Positions);
        Assert.Equal(101, position.UnitId);
        Assert.Equal(new PlayerDeckEquipmentRecord(1, 901), Assert.Single(position.Equipments));
    }

    private static string ServerContentRoot()
    {
        foreach (var start in new[] { Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH"), Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                    return Path.Combine(directory.FullName, "src", "LostFlag.Server");
        }
        throw new DirectoryNotFoundException("Cannot locate server content.");
    }

    private sealed class TwoMirrorReader : IPlayerEquipmentReader
    {
        public Task<IReadOnlyList<PlayerEquipmentRecord>> GetEquipmentsAsync(long userId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<PlayerEquipmentRecord>>([
                new(901, 1, 0, 1, 0, 0, DateTimeOffset.UnixEpoch),
                new(902, 1, 0, 1, 0, 0, DateTimeOffset.UnixEpoch)]);
    }

    private static async Task<PlayerRecord> CreateSessionPlayerAsync(InMemoryPlayerStore store)
    {
        var pending = await store.GetOrCreatePendingAsync("error-envelope-test", CancellationToken.None);
        var created = await store.MarkCreatedAsync(
            pending.UserId,
            pending.AccessToken,
            CancellationToken.None);
        return await store.LoginAsync(created!.UserId, CancellationToken.None);
    }

    private static JsonObject BuildEncryptedEnvelope(
        PlayerRecord player,
        string accessToken,
        string sessionId)
    {
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt("{}", player.CryptoKey);
        return new JsonObject
        {
            ["header"] = new JsonObject
            {
                ["app_version"] = "7.4.0",
                ["res_version"] = "request-resource-version",
                ["user_id"] = player.UserId.ToString(),
                ["access_token"] = accessToken,
                ["device_type"] = "1",
                ["session_id"] = sessionId,
                ["crypto_key"] = player.CryptoKey,
                ["hash"] = crypto.ComputeHash(ciphertext)
            },
            ["body"] = ciphertext
        };
    }

    private static async Task<ProtocolErrorResponse> ExecuteAsync(
        IPlayerStore store,
        JsonObject envelope,
        ProtocolKeyMode keyMode,
        Func<ProtocolRequest, CancellationToken, Task<FlowResponse>> handler,
        string requestPath = "/api0000/test/error-envelope")
    {
        var options = new LostFlagOptions { AllowPlaintext = true };
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var bytes = Encoding.UTF8.GetBytes(envelope.ToJsonString());
        var context = new DefaultHttpContext();
        context.Request.Path = requestPath;
        context.Request.ContentType = "application/json";
        context.Request.ContentLength = bytes.Length;
        context.Request.Body = new MemoryStream(bytes);
        context.Response.Body = new MemoryStream();
        context.RequestServices = CreateServices(options);
        var codec = new ProtocolCodec(
            crypto,
            Options.Create(options),
            NullLogger<ProtocolCodec>.Instance);

        var result = await ProtocolEndpointExecutor.ExecuteAsync(
            context,
            keyMode,
            codec,
            store,
            handler,
            NullLoggerFactory.Instance);
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        var responseJson = await new StreamReader(context.Response.Body).ReadToEndAsync();
        return new ProtocolErrorResponse(context.Response, JsonNode.Parse(responseJson)!.AsObject());
    }

    private static ServiceProvider CreateServices(LostFlagOptions options)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOptions<ServerProtectionOptions>>(
            Options.Create(new ServerProtectionOptions { Enabled = false }));
        services.AddSingleton<AuthenticatedAccountRateLimiter>();
        services.AddSingleton<EventCompatibilitySnapshotAccessor>();
        services.AddSingleton<IContentReleaseStore, InMemoryContentReleaseStore>();
        services.AddSingleton<ContentReleaseRequestSnapshotResolver>();
        services.AddSingleton<ContentReleaseRequestSnapshotAccessor>();
        services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        services.AddSingleton(
            new EventCompatibilityTimeResolver(
                null!,
                null!,
                Options.Create(new EventOptions()),
                Options.Create(options)));
        return services.BuildServiceProvider();
    }

    private static void AssertEncryptedError(
        JsonObject envelope,
        string encryptionKey,
        string expectedCode,
        string expectedUserId,
        string expectedAccessToken)
    {
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var header = envelope["header"]!.AsObject();
        var ciphertext = envelope["body"]!.GetValue<string>();

        Assert.Equal(expectedCode, envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal("request-resource-version", header["res_version"]!.GetValue<string>());
        Assert.Equal(expectedUserId, header["user_id"]!.GetValue<string>());
        Assert.Equal(expectedAccessToken, header["access_token"]!.GetValue<string>());
        Assert.Equal(crypto.ComputeHash(ciphertext), header["hash"]!.GetValue<string>());
        Assert.Empty(JsonNode.Parse(crypto.Decrypt(ciphertext, encryptionKey))!.AsObject());
    }

    private sealed record ProtocolErrorResponse(HttpResponse Response, JsonObject Envelope);
}
