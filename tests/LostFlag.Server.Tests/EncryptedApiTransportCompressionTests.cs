using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class EncryptedApiTransportTests
{
    [Theory]
    [InlineData("/api/general/resource_packages")]
    [InlineData("/api0000/general/resource_packages")]
    public async Task CompressedNativeRequestPreservesExactBytesAndReplayGuard(string path)
    {
        using var rsa = RSA.Create(3072);
        var native = Encoding.UTF8.GetBytes(new JsonObject {
            ["header"] = new JsonObject { ["app_version"] = "7.4.0" },
            ["body"] = new string('a', 128 * 1024) }.ToJsonString());
        var packet = CompressRequest(Seal(rsa, "POST", path, native, "Bearer test-session", 219,
            operation: "original-operation"));
        var context = TransportContext(packet);
        var calls = 0;
        var guard = new LostFlag.Server.Protocol.EncryptedApiReplayGuard(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), TimeProvider.System);
        var policy = Microsoft.Extensions.Options.Options.Create(new LostFlag.Server.Configuration.ServerProtectionOptions {
            RequireEncryptedApiTransport = true, MinimumClientVersionCode = 219,
            TransportPrivateKeyPkcs8Base64 = Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()) });
        var limiter = Microsoft.Extensions.Options.Options.Create(new Microsoft.AspNetCore.RateLimiting.RateLimiterOptions {
            GlobalLimiter = System.Threading.RateLimiting.PartitionedRateLimiter.Create<Microsoft.AspNetCore.Http.HttpContext, string>(
                _ => System.Threading.RateLimiting.RateLimitPartition.GetNoLimiter("test")) });
        var middleware = new LostFlag.Server.Protocol.EncryptedApiMiddleware(async ctx => {
            calls++;
            Assert.Equal(path, ctx.Request.Path.Value);
            Assert.Equal("Bearer test-session", ctx.Request.Headers.Authorization.ToString());
            Assert.Equal("original-operation", ctx.Request.Headers["X-LF-Operation-Id"].ToString());
            using var buffer = new MemoryStream();
            await ctx.Request.Body.CopyToAsync(buffer);
            Assert.Equal(native, buffer.ToArray());
            await ctx.Response.Body.WriteAsync("unchanged-response"u8.ToArray());
        });
        async Task Dispatch(Microsoft.AspNetCore.Http.HttpContext target) => await middleware.InvokeAsync(target,
            new LostFlag.Server.Protocol.EncryptedApiTransport(policy), guard, policy, limiter,
            TimeProvider.System, Microsoft.Extensions.Logging.Abstractions.NullLogger<LostFlag.Server.Protocol.EncryptedApiMiddleware>.Instance);
        await Dispatch(context);
        Assert.Equal(1, calls);
        var opened = Open(packet, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
        Assert.Equal("gzip", opened["request_payload_encoding"]!.GetValue<string>());
        Assert.Equal("unchanged-response", Encoding.UTF8.GetString(Convert.FromBase64String(opened["body"]!.GetValue<string>())));
        var repeated = TransportContext(packet);
        await Dispatch(repeated);
        Assert.Equal(1, calls);
        var replay = Open(packet, Encoding.UTF8.GetString(((MemoryStream)repeated.Response.Body).ToArray()));
        Assert.Equal(409, replay["status"]!.GetValue<int>());
    }

    [Theory]
    [InlineData("crc")]
    [InlineData("truncated")]
    [InlineData("marker-removed")]
    [InlineData("marker-invalid")]
    [InlineData("wrong-route")]
    public async Task InvalidCompressedRequestFailsBeforeHandler(string failure)
    {
        using var rsa = RSA.Create(3072);
        var packet = CompressRequest(Seal(rsa, "POST", failure == "wrong-route" ? "/api0000/shop/buy_item" :
            "/api0000/general/resource_packages", "{}"u8.ToArray(), "", 219), failure);
        var context = TransportContext(packet);
        var middleware = new LostFlag.Server.Protocol.EncryptedApiMiddleware(_ => throw new Exception("Handler must not run"));
        await Invoke(middleware, context, rsa);
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Contains("invalid_encrypted_transport", Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()));
    }

    [Fact]
    public async Task CompressedRequestStillEnforcesMinimumClientVersion()
    {
        using var rsa = RSA.Create(3072);
        var packet = CompressRequest(Seal(rsa, "POST", "/api/general/resource_packages", "{}"u8.ToArray(), "", 199));
        var context = TransportContext(packet);
        var middleware = new LostFlag.Server.Protocol.EncryptedApiMiddleware(_ => throw new Exception("Handler must not run"));
        await Invoke(middleware, context, rsa);
        Assert.Equal(426, Open(packet, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()))["status"]!.GetValue<int>());
    }

    private static Packet CompressRequest(Packet packet, string failure = "")
    {
        var e = (JsonObject)packet.Envelope.DeepClone();
        var data = Convert.FromBase64String(e["data"]!.GetValue<string>());
        var plain = new byte[data.Length - 16];
        var aad = LostFlag.Server.Protocol.EncryptedApiTransport.Aad("request", packet.Id, packet.Timestamp, packet.Version);
        using var aes = new AesGcm(packet.Key, 16);
        aes.Decrypt(Convert.FromBase64String(e["nonce"]!.GetValue<string>()), data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain, aad);
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest, true)) gzip.Write(plain);
        var compressed = output.ToArray();
        if (failure == "crc") compressed[^8] ^= 1;
        if (failure == "truncated") compressed = compressed[..^1];
        var nonce = RandomNumberGenerator.GetBytes(12);
        var encrypted = new byte[compressed.Length + 16];
        aes.Encrypt(nonce, compressed, encrypted.AsSpan(0, compressed.Length), encrypted.AsSpan(compressed.Length),
            Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(aad) + "\npayload_encoding=gzip"));
        e["nonce"] = Convert.ToBase64String(nonce); e["data"] = Convert.ToBase64String(encrypted); e["payload_encoding"] = "gzip";
        if (failure == "marker-removed") e.Remove("payload_encoding");
        if (failure == "marker-invalid") e["payload_encoding"] = "br";
        return packet with { Envelope = e };
    }
}
