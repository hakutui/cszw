using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RequestListReturnsTheEmptyNativeProjectionWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"user_rescue_request_records\":[],\"rescue_requests\":[],\"user_rescue_requests\":[]}",
            DecodeRescueBody(protocol, response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AcceptableRequestListReturnsTheEmptyNativeProjectionWithoutMutation(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/acceptable_request_list",
            session.CryptoKey,
            NativeAcceptableListBody(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"rescue_requests\":[],\"request_user_infos\":[]}",
            DecodeRescueBody(protocol, response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AcceptableRequestListRequiresNativeContextAndCurrentSession(string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/acceptable_request_list",
            session.CryptoKey,
            NativeAcceptableListBody(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));

        foreach (var body in MalformedAcceptableListBodies())
        {
            var malformedBody = await protocol.PostEncryptedAsync(
                $"{prefix}/rescue/acceptable_request_list",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, malformedBody.StatusCode);
            Assert.Equal(
                "invalid_rescue_acceptable_request_list_body",
                RequiredString(malformedBody.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SearchRequestReturnsTheEmptyNativeProjectionWithoutMutation(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/search_request",
            session.CryptoKey,
            new JsonObject { ["rescue_code"] = "LOCAL-EMPTY" },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"rescue_requests\":[],\"request_user_infos\":[]}",
            DecodeRescueBody(protocol, response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SearchRequestRequiresAValidSessionAndNonEmptyCode(string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/search_request",
            session.CryptoKey,
            new JsonObject { ["rescue_code"] = "LOCAL-EMPTY" },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));

        foreach (var body in new[]
                 {
                     new JsonObject(),
                     new JsonObject { ["rescue_code"] = "" },
                     new JsonObject { ["rescue_code"] = 123 },
                     new JsonObject
                     {
                         ["rescue_code"] = "LOCAL-EMPTY",
                         ["unexpected"] = true
                     }
                 })
        {
            var malformed = await protocol.PostEncryptedAsync(
                $"{prefix}/rescue/search_request",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Equal(
                "invalid_rescue_search_request_body",
                RequiredString(malformed.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AcceptedRequestDetailFailsClosedWithoutExposingOrMutatingRescueState(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/accepted_request_detail",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = 0 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "rescue_accepted_request_detail_not_captured",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AcceptedRequestDetailRequiresTheCurrentSessionBeforeFailingClosed(
        string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/accepted_request_detail",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = 0 },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(missingSession.Envelope["error"]!.AsObject(), "code"));

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/accepted_request_detail",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = 0 },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MercenaryListForAcceptReturnsAnEmptyReadOnlyProjection(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/mercenary_list_for_accept",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(2, body.Count);
        Assert.Empty(body["mercenaries"]!.AsArray());
        Assert.Empty(body["opened_event_ids"]!.AsArray());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MercenaryListForAcceptRequiresAnEmptyBodyAndCurrentSession(string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/mercenary_list_for_accept",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(missingSession.Envelope["error"]!.AsObject(), "code"));

        var malformedBody = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/mercenary_list_for_accept",
            session.CryptoKey,
            new JsonObject { ["unsupported"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformedBody.StatusCode);
        Assert.Equal(
            "invalid_rescue_mercenary_list_body",
            RequiredString(malformedBody.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CancelAcceptReturnsAnEmptyVoidProjectionWithoutMutation(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/cancel_accept",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("{}", DecodeRescueBody(protocol, response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CancelAcceptRequiresCurrentSessionAndAnEmptyBody(string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/cancel_accept",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(missingSession.Envelope["error"]!.AsObject(), "code"));

        var malformedBody = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/cancel_accept",
            session.CryptoKey,
            new JsonObject { ["unsupported"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformedBody.StatusCode);
        Assert.Equal(
            "invalid_rescue_cancel_accept_body",
            RequiredString(malformedBody.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RequestListRequiresTheCurrentSessionAndAnEmptyBody(string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(missingSession.Envelope["error"]!.AsObject(), "code"));

        var forgedSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forgedSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forgedSession.Envelope["error"]!.AsObject(), "code"));

        var nonEmptyBody = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_list",
            session.CryptoKey,
            new JsonObject { ["unsupported"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, nonEmptyBody.StatusCode);
        Assert.Equal(
            "invalid_rescue_request_list_body",
            RequiredString(nonEmptyBody.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RequestResultListReturnsTheEmptyNativeProjectionWithoutMutation(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_result_list",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = 0 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"is_deleted_result\":\"0\",\"rescue_results\":[],\"accept_user_infos\":[],\"user_friend_info\":{\"friend_num\":\"0\",\"friend_requested_num\":\"0\"},\"user_rescue_request_records\":[],\"rescue_requests\":[],\"user_rescue_requests\":[]}",
            DecodeRescueBody(protocol, response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RequestedRequestDetailReturnsTheEmptyNativeProjectionWithoutMutation(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/requested_request_detail",
            session.CryptoKey,
            new JsonObject { ["auth_ids"] = new JsonArray(0, 12) },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"rescue_requests\":[]}",
            DecodeRescueBody(protocol, response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RescueDetailProjectionsRejectMalformedBodiesAndStaleSessions(
        string prefix)
    {
        using var looseFactory = new RescueLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var staleResultSession = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_result_list",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = 0 },
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, staleResultSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(staleResultSession.Envelope["error"]!.AsObject(), "code"));

        var malformedResult = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/request_result_list",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = -1 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformedResult.StatusCode);
        Assert.Equal(
            "invalid_rescue_request_result_list_body",
            RequiredString(malformedResult.Envelope["error"]!.AsObject(), "code"));

        var malformedDetail = await protocol.PostEncryptedAsync(
            $"{prefix}/rescue/requested_request_detail",
            session.CryptoKey,
            new JsonObject { ["auth_ids"] = new JsonArray("not-an-id") },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformedDetail.StatusCode);
        Assert.Equal(
            "invalid_requested_request_detail_body",
            RequiredString(malformedDetail.Envelope["error"]!.AsObject(), "code"));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"rescue-request-list-{Guid.NewGuid():N}";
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

    private static string RequiredString(JsonObject objectNode, string propertyName) =>
        objectNode[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static JsonObject NativeAcceptableListBody() =>
        new()
        {
            ["target_event_id"] = 0,
            ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject
            {
                ["public_types"] = new JsonArray(1, 2),
                ["rescue_request_setting_ids"] = new JsonArray()
            }
        };

    private static IEnumerable<JsonObject> MalformedAcceptableListBodies()
    {
        yield return new JsonObject
        {
            ["event_id"] = 0,
            ["target_battle_category"] = 1,
            ["rescue_request_settings"] = new JsonObject()
        };
        yield return new JsonObject
        {
            ["target_event_id"] = 0,
            ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject()
        };
        yield return new JsonObject
        {
            ["target_event_id"] = "0",
            ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject
            {
                ["public_types"] = new JsonArray(),
                ["rescue_request_setting_ids"] = new JsonArray()
            }
        };
        yield return new JsonObject
        {
            ["target_event_id"] = 0,
            ["target_battle_category"] = 1,
            ["filter_condition"] = new JsonObject
            {
                ["public_types"] = new JsonArray("public"),
                ["rescue_request_setting_ids"] = new JsonArray()
            }
        };
    }

    private static JsonObject DecodeRescueBody(ProtocolTestClient protocol, ProtocolHttpResponse response, string key)
    {
        var body = protocol.DecryptResponseBody(response, key);
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        body.Remove("opened_event_ids");
        return body;
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}

public sealed class RescueLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
