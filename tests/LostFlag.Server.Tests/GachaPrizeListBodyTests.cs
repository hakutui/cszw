using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class GachaPrizeListBodyTests(LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Fact]
    public async Task TwoKeyBodyReachesPoolResolutionWithoutInvalidBodyError()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await PrizeListAsync(protocol, session, new JsonObject
        {
            ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["gacha_id"] = 40001
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotEqual("invalid_gacha_prize_list_body", ErrorCode(response));
    }

    [Fact]
    public async Task ExtraBodyKeysAreAcceptedAndLoggedSortedWithoutValues()
    {
        var capture = new CapturingLoggerProvider();
        using var app = factory.WithWebHostBuilder(builder =>
            builder.ConfigureLogging(logging => logging.AddProvider(capture)));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await PrizeListAsync(protocol, session, new JsonObject
        {
            ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["gacha_id"] = 40001,
            ["page"] = "1",
            ["foo"] = "bar"
        });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var entry = Assert.Single(capture.Entries,
            entry => entry.Level == LogLevel.Information &&
                     entry.Message.StartsWith("Gacha prize_list extra body keys ", StringComparison.Ordinal));
        Assert.Equal(
            $"Gacha prize_list extra body keys user={session.UserId} gacha=40001 keys=foo,page",
            entry.Message);
        Assert.DoesNotContain("bar", entry.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingGachaIdReturnsInvalidBody()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await PrizeListAsync(protocol, session, new JsonObject
        {
            ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture)
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_gacha_prize_list_body", ErrorCode(response));
    }

    [Fact]
    public async Task MismatchedUserIdReturnsInvalidBody()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);

        var response = await PrizeListAsync(protocol, session, new JsonObject
        {
            ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture) + 1,
            ["gacha_id"] = 40001
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_gacha_prize_list_body", ErrorCode(response));
    }

    [Theory]
    [InlineData("not-a-number")]
    [InlineData(null)]
    public async Task NonNumericOrEmptyBodyReturnsInvalidBody(string? gachaId)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var body = gachaId is null
            ? new JsonObject()
            : new JsonObject
            {
                ["user_id"] = int.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["gacha_id"] = gachaId
            };

        var response = await PrizeListAsync(protocol, session, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_gacha_prize_list_body", ErrorCode(response));
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(ProtocolTestClient protocol)
    {
        var uuid = $"gacha-prize-list-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth", ProtocolCrypto.FixedKey, new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var create = await protocol.PostEncryptedAsync(
            "/api/user/create", ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);
        var login = await protocol.PostEncryptedAsync(
            "/api/user/login", cryptoKey, new JsonObject { ["uuid"] = uuid }, userId, accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static Task<ProtocolHttpResponse> PrizeListAsync(
        ProtocolTestClient protocol, SessionCredentials session, JsonObject body) =>
        protocol.PostEncryptedAsync(
            "/api/gacha/prize_list", session.CryptoKey, body, session.UserId,
            session.AccessToken, session.SessionId);

    private static string ErrorCode(ProtocolHttpResponse response) =>
        response.Envelope["error"]?.AsObject()["code"]?.GetValue<string>() ?? string.Empty;

    private static string RequiredString(JsonObject value, string name) =>
        value[name]?.GetValue<string>() ?? throw new InvalidOperationException($"Missing {name}.");

    private sealed record SessionCredentials(
        string UserId, string CryptoKey, string AccessToken, string SessionId);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public List<Entry> Entries { get; } = [];

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(Entries);
        public void Dispose() { }
    }

    private sealed class CapturingLogger(List<Entry> entries) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Add(new Entry(logLevel, formatter(state, exception)));
    }

    private sealed record Entry(LogLevel Level, string Message);

    private sealed class NullScope : IDisposable
    {
        public static NullScope Instance { get; } = new();
        public void Dispose() { }
    }
}
