using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using System.Threading.RateLimiting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class EncryptedApiTransportTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CachedPublicStartupSwitchesToEncryptedProxyDespiteLegacyServerSetting(string prefix)
    {
        using var rsa = RSA.Create(3072);
        using var factory = Factory(rsa).WithWebHostBuilder(b =>
            b.UseSetting("LostFlag:ApiServer", "https://api.example.invalid/api0000"));
        using var wire = factory.CreateClient();
        var native = new ProtocolTestClient(wire);
        var startup = await native.PostEncryptedAsync(prefix + "/general/startup", ProtocolCrypto.FixedKey, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, startup.StatusCode);
        var body = native.DecryptResponseBody(startup, ProtocolCrypto.FixedKey);
        Assert.Equal(new[] { "versioned_setting" }, body.Select(p => p.Key).OrderBy(k => k));
        Assert.Equal("http://127.0.0.1:8080/api0000", body["versioned_setting"]!["api_server"]!.GetValue<string>());
        Assert.DoesNotContain("crypto_key", body.ToJsonString());
        foreach (var path in new[] { prefix + "/user/auth", prefix + "/user/home", prefix + "/general/startup/" })
            Assert.Equal(HttpStatusCode.UpgradeRequired, (await wire.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.UpgradeRequired, (await wire.GetAsync(prefix + "/general/startup")).StatusCode);

        using var handler = new EnvelopeHandler(wire, rsa);
        using var tunnel = new HttpClient(handler) { BaseAddress = wire.BaseAddress };
        var encryptedNative = new ProtocolTestClient(tunnel);
        var encryptedStartup = await encryptedNative.PostEncryptedAsync(prefix + "/general/startup", ProtocolCrypto.FixedKey, new JsonObject());
        Assert.Equal(HttpStatusCode.OK, encryptedStartup.StatusCode);
        Assert.Equal(body["versioned_setting"]!.ToJsonString(),
            encryptedNative.DecryptResponseBody(encryptedStartup, ProtocolCrypto.FixedKey)["versioned_setting"]!.ToJsonString());
    }

    [Fact]
    public async Task ReplayTamperingStaleTimeAndNonApiPathsFailWithoutReissuingSessions()
    {
        using var rsa = RSA.Create(3072);
        using var factory = Factory(rsa);
        using var wire = factory.CreateClient();
        var packet = Seal(rsa, "POST", "/api/general/startup", [], "", 200);
        var first = await wire.PostAsJsonAsync("/transport/v1", packet.Envelope);
        Assert.Equal(200, Open(packet, await first.Content.ReadAsStringAsync())["status"]!.GetValue<int>());
        var replay = await wire.PostAsJsonAsync("/transport/v1", packet.Envelope);
        var replayBody = Open(packet, await replay.Content.ReadAsStringAsync());
        Assert.Equal(409, replayBody["status"]!.GetValue<int>());
        Assert.Contains("transport_replay_rejected", Encoding.UTF8.GetString(Convert.FromBase64String(replayBody["body"]!.GetValue<string>())));
        foreach (var property in new[] { "data", "nonce", "key", "id", "version", "timestamp" })
        {
            var tampered = (JsonObject)packet.Envelope.DeepClone();
            tampered[property] = property switch
            {
                "version" => JsonValue.Create(201), "timestamp" => JsonValue.Create(packet.Timestamp + 1),
                "id" => JsonValue.Create(Guid.NewGuid().ToString("N")),
                _ => JsonValue.Create(Convert.ToBase64String(RandomNumberGenerator.GetBytes(property == "nonce" ? 12 : 32)))
            };
            Assert.Equal(HttpStatusCode.BadRequest, (await wire.PostAsJsonAsync("/transport/v1", tampered)).StatusCode);
        }
        foreach (var path in new[] { "/private/users", "/resources/private", "/transport/v1", "/api0000/user/../auth", "/api/user/home?user_id=1" })
        {
            var forbidden = Seal(rsa, "GET", path, [], "", 200);
            Assert.Equal(HttpStatusCode.BadRequest, (await wire.PostAsJsonAsync("/transport/v1", forbidden.Envelope)).StatusCode);
        }
        var stale = Seal(rsa, "POST", "/api/general/startup", [], "", 200, DateTimeOffset.UtcNow.AddMinutes(-2));
        Assert.Equal(HttpStatusCode.BadRequest, (await wire.PostAsJsonAsync("/transport/v1", stale.Envelope)).StatusCode);
        var response = JsonNode.Parse(await first.Content.ReadAsStringAsync())!.AsObject();
        response["version"] = 201;
        Assert.ThrowsAny<CryptographicException>(() => Open(packet, response.ToJsonString()));
    }

    [Fact]
    public void MissingOrSmallPrivateKeyPreventsProtectedStartup()
    {
        using var small = RSA.Create(2048);
        Assert.ThrowsAny<Exception>(() => { using var factory = Factory(small); using var client = factory.CreateClient(); });
        using var valid = RSA.Create(3072);
        Assert.ThrowsAny<Exception>(() =>
        {
            using var factory = Factory(valid).WithWebHostBuilder(b => b.UseSetting("ServerProtection:TransportPrivateKeyPkcs8Base64", ""));
            using var client = factory.CreateClient();
        });
    }

    [Fact]
    public async Task PostgresReplayGuardSurvivesRebuildAndClaimsOnlyOnce()
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api/general/startup", [], "", 200);
        using (var first = Factory(rsa, scope.ConnectionString))
        using (var client = first.CreateClient())
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => client.PostAsJsonAsync("/transport/v1", packet.Envelope)));
            var statuses = new List<int>();
            foreach (var response in responses) statuses.Add(Open(packet, await response.Content.ReadAsStringAsync())["status"]!.GetValue<int>());
            Assert.Single(statuses, s => s == 200);
            Assert.Equal(3, statuses.Count(s => s == 409));
        }
        using var rebuilt = Factory(rsa, scope.ConnectionString);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = await rebuiltClient.PostAsJsonAsync("/transport/v1", packet.Envelope);
        Assert.Equal(409, Open(packet, await replay.Content.ReadAsStringAsync())["status"]!.GetValue<int>());
    }

    private static WebApplicationFactory<Program> Factory(RSA rsa, string? connection = null) =>
        new ServerProtectionTests.ProtectionFactory(connectionString: connection).WithWebHostBuilder(b =>
        {
            b.UseSetting("ServerProtection:RequireEncryptedApiTransport", "true");
            b.UseSetting("ServerProtection:TransportPrivateKeyPkcs8Base64", Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()));
        });

    [Fact]
    public async Task PostgresReplayCleanupIsBoundedAndSkipsLockedRows()
    {
        await using var scope = await PostgresNormalShopEndpointIntegrationTests.PostgresNormalShopEndpointScope.CreateAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Provider"] = "Postgres",
            ["ConnectionStrings:LostFlag"] = scope.ConnectionString
        }).Build();
        var guard = new EncryptedApiReplayGuard(configuration, TimeProvider.System);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using (var seed = new NpgsqlCommand("""
            INSERT INTO encrypted_api_requests(request_id,expires_at)
            SELECT 'expired-'||LPAD(n::text,3,'0'),NOW()-INTERVAL '1 hour' FROM generate_series(0,104) n
            """, connection))
            await seed.ExecuteNonQueryAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var locked = new NpgsqlCommand("SELECT request_id FROM encrypted_api_requests WHERE request_id='expired-000' FOR UPDATE", connection, transaction))
            Assert.Equal("expired-000", await locked.ExecuteScalarAsync());
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.True(await guard.ClaimAsync("unrelated-new-request", timeout.Token));
        await using (var remaining = new NpgsqlCommand("SELECT COUNT(*) FROM encrypted_api_requests WHERE request_id LIKE 'expired-%'", connection, transaction))
            Assert.Equal(5L, (long)(await remaining.ExecuteScalarAsync())!);
        // A locked expired row must remain reserved until its lock is released.
        await using (var remaining = new NpgsqlCommand("SELECT COUNT(*) FROM encrypted_api_requests WHERE request_id='expired-000'", connection, transaction))
            Assert.Equal(1L, (long)(await remaining.ExecuteScalarAsync())!);
        Assert.False(await guard.ClaimAsync("unrelated-new-request", timeout.Token));
        await transaction.RollbackAsync();
        Assert.True(await guard.ClaimAsync("expired-000", timeout.Token));
        Assert.False(await guard.ClaimAsync("expired-000", timeout.Token));
    }

    [Fact]
    public async Task OfflineJavaTransportInteroperability()
    {
        var root = Environment.GetEnvironmentVariable("LOSTFLAG_JAVA_TRANSPORT_VECTOR_ROOT")
            ?? throw new InvalidOperationException("Prepare offline Java interoperability vectors before this bounded check.");
        var options = new LostFlag.Server.Configuration.ServerProtectionOptions
        {
            RequireEncryptedApiTransport = true,
            TransportPrivateKeyPkcs8Base64 = File.ReadAllText(Path.Combine(root, "test-private-key.txt"))
        };
        var transport = new EncryptedApiTransport(Microsoft.Extensions.Options.Options.Create(options));
        foreach (var index in Enumerable.Range(0, 3))
        {
            var envelope = JsonNode.Parse(File.ReadAllText(Path.Combine(root, $"request-{index}.json")))!.AsObject();
            var time = DateTimeOffset.FromUnixTimeMilliseconds(envelope["timestamp"]!.GetValue<long>());
            var request = transport.Decode(envelope, time);
            Assert.Equal(File.ReadAllBytes(Path.Combine(root, $"body-{index}.bin")), request.Body);
            Assert.Equal("Bearer test-session", request.Authorization);
            Assert.Equal("interop-operation", request.Operation);
            var body = Encoding.UTF8.GetBytes("{\"message\":\"契约与花札\",\"value\":183}");
            File.WriteAllBytes(Path.Combine(root, "response-body.bin"), body);
            await using var output = File.Create(Path.Combine(root, $"response-{index}.json"));
            await EncryptedApiTransport.WriteResponseAsync(output, request, 451, "application/json", body, CancellationToken.None);
            CryptographicOperations.ZeroMemory(request.Key);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(49151)]
    [InlineData(49152)]
    [InlineData(49153)]
    [InlineData(2 * 1024 * 1024)]
    public async Task StreamedResponseDecryptsAcrossBase64ChunkBoundaries(int size)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var request = new TransportRequest(Guid.NewGuid().ToString("N"), 1791972000000, 200, key,
            "POST", "/api0000/user/preload", "", "", []);
        var body = RandomNumberGenerator.GetBytes(size);
        var contentType = "application/json; note=\"契约\\\"";
        using var output = new MemoryStream();
        await EncryptedApiTransport.WriteResponseAsync(output, request, 451, contentType, body, CancellationToken.None);
        var packet = new Packet(request.Id, request.Timestamp, request.Version, key, new JsonObject());
        var opened = Open(packet, Encoding.UTF8.GetString(output.ToArray()));
        Assert.Equal(451, opened["status"]!.GetValue<int>());
        Assert.Equal(contentType, opened["content_type"]!.GetValue<string>());
        Assert.Equal(body, Convert.FromBase64String(opened["body"]!.GetValue<string>()));
    }

    [Fact]
    public async Task OversizedHandlerResponseReturnsEncryptedErrorBeforeBufferGrowth()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api0000/user/preload", [], "", 200);
        var context = TransportContext(packet);
        var original = context.Response.Body;
        var completedWrites = 0;
        var middleware = new EncryptedApiMiddleware(async ctx =>
        {
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 33; i++)
            {
                await ctx.Response.Body.WriteAsync(chunk);
                completedWrites++;
            }
        });
        await Invoke(middleware, context, rsa);
        Assert.Equal(32, completedWrites);
        Assert.Same(original, context.Response.Body);
        Assert.Equal(200, context.Response.StatusCode);
        var opened = Open(packet, Encoding.UTF8.GetString(((MemoryStream)original).ToArray()));
        Assert.Equal(500, opened["status"]!.GetValue<int>());
        Assert.Equal("{\"error\":\"server_error\"}", Encoding.UTF8.GetString(Convert.FromBase64String(opened["body"]!.GetValue<string>())));
    }

    [Fact]
    public async Task CancellationRestoresResponseStreamAndDoesNotWriteAnEnvelope()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api/user/preload", [], "", 200);
        var context = TransportContext(packet);
        using var cancellation = new CancellationTokenSource();
        context.RequestAborted = cancellation.Token;
        var original = context.Response.Body;
        var middleware = new EncryptedApiMiddleware(ctx =>
        {
            cancellation.Cancel();
            ctx.RequestAborted.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Invoke(middleware, context, rsa));
        Assert.Same(original, context.Response.Body);
        Assert.Equal(0, original.Length);
    }

    [Fact]
    public async Task ResponseLimitCoversSyncAsyncAndLengthChanges()
    {
        using var response = new EncryptedApiMiddleware.BoundedResponseStream();
        response.Position = EncryptedApiMiddleware.BoundedResponseStream.MaximumBytes;
        Assert.Throws<InvalidOperationException>(() => response.WriteByte(1));
        Assert.Throws<InvalidOperationException>(() => response.Write(new byte[1], 0, 1));
        Assert.Throws<InvalidOperationException>(() => response.Write(new byte[1].AsSpan()));
        await Assert.ThrowsAsync<InvalidOperationException>(() => response.WriteAsync(new byte[1], 0, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await response.WriteAsync(new byte[1].AsMemory()));
        Assert.Throws<InvalidOperationException>(() => response.SetLength(EncryptedApiMiddleware.BoundedResponseStream.MaximumBytes + 1L));
        Assert.Equal(0, response.Capacity);
        response.SetLength(0);
        response.Position = 0;
        await response.WriteAsync("ok"u8.ToArray());
        Assert.Equal("ok"u8.ToArray(), response.ToArray());
    }

    private static DefaultHttpContext TransportContext(Packet packet)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/transport/v1";
        context.Request.Method = "POST";
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(packet.Envelope.ToJsonString()));
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static Task Invoke(EncryptedApiMiddleware middleware, HttpContext context, RSA rsa)
    {
        var policy = Options.Create(new LostFlag.Server.Configuration.ServerProtectionOptions
        {
            RequireEncryptedApiTransport = true, MinimumClientVersionCode = 200,
            TransportPrivateKeyPkcs8Base64 = Convert.ToBase64String(rsa.ExportPkcs8PrivateKey())
        });
        var limiter = Options.Create(new RateLimiterOptions
        {
            GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(_ => RateLimitPartition.GetNoLimiter("test"))
        });
        return middleware.InvokeAsync(context, new EncryptedApiTransport(policy),
            new EncryptedApiReplayGuard(new ConfigurationBuilder().Build(), TimeProvider.System),
            policy, limiter, TimeProvider.System, NullLogger<EncryptedApiMiddleware>.Instance);
    }

    // Independent client implementation, including AAD framing and GCM tag placement.
    private static Packet Seal(RSA rsa, string method, string path, byte[] body, string authorization,
        int version, DateTimeOffset? timestamp = null, string operation = "", JsonNode? device = null)
    {
        var id = Guid.NewGuid().ToString("N");
        var ts = (timestamp ?? DateTimeOffset.UtcNow).ToUnixTimeMilliseconds();
        var key = RandomNumberGenerator.GetBytes(32);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var inner = new JsonObject { ["method"] = method, ["path"] = path,
            ["body"] = Convert.ToBase64String(body), ["authorization"] = authorization, ["operation"] = operation };
        if (device is not null) inner["client_device"] = device.DeepClone();
        var payload = Encoding.UTF8.GetBytes(inner.ToJsonString());
        var cipher = new byte[payload.Length + 16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, payload, cipher.AsSpan(0, payload.Length), cipher.AsSpan(payload.Length),
            Encoding.UTF8.GetBytes($"LF1\nrequest\n{id}\n{ts}\n{version}"));
        return new(id, ts, version, key, new JsonObject { ["id"] = id, ["timestamp"] = ts, ["version"] = version,
            ["nonce"] = Convert.ToBase64String(nonce), ["key"] = Convert.ToBase64String(rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA256)),
            ["data"] = Convert.ToBase64String(cipher) });
    }
    private static JsonObject Open(Packet packet, string response)
    {
        var envelope = JsonNode.Parse(response)!.AsObject();
        var id = envelope["id"]!.GetValue<string>(); var ts = envelope["timestamp"]!.GetValue<long>(); var version = envelope["version"]!.GetValue<int>();
        var data = Convert.FromBase64String(envelope["data"]!.GetValue<string>());
        var plain = new byte[data.Length - 16];
        using var aes = new AesGcm(packet.Key, 16);
        aes.Decrypt(Convert.FromBase64String(envelope["nonce"]!.GetValue<string>()), data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain,
            Encoding.UTF8.GetBytes($"LF1\nresponse\n{id}\n{ts}\n{version}"));
        return JsonNode.Parse(plain)!.AsObject();
    }
    private sealed record Packet(string Id, long Timestamp, int Version, byte[] Key, JsonObject Envelope);
    internal sealed class EnvelopeHandler(HttpClient wire, RSA rsa) : HttpMessageHandler
    {
        public int Version { get; set; } = 200;
        public string? LastRequest { get; private set; }
        public string? LastResponse { get; private set; }
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken ct)
        {
            var body = message.Content is null ? [] : await message.Content.ReadAsByteArrayAsync(ct);
            var operation = message.Headers.TryGetValues("X-LF-Operation-Id", out var values) ? values.Single() : "";
            var packet = Seal(rsa, message.Method.Method, message.RequestUri!.AbsolutePath, body,
                message.Headers.Authorization?.ToString() ?? "", Version, operation: operation);
            LastRequest = packet.Envelope.ToJsonString();
            var response = await wire.PostAsJsonAsync("/transport/v1", packet.Envelope, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            LastResponse = await response.Content.ReadAsStringAsync(ct);
            var decoded = Open(packet, LastResponse);
            return new HttpResponseMessage((HttpStatusCode)decoded["status"]!.GetValue<int>())
            {
                Content = new ByteArrayContent(Convert.FromBase64String(decoded["body"]!.GetValue<string>()))
            };
        }
    }
}
