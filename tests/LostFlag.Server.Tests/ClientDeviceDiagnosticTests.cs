using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class EncryptedApiTransportTests
{
    private const string DeviceReport = "v1|sdk=30|os=11|manufacturer=Example|model=Demo01|abi=test|environment=physical_likely|evidence=demo";

    [Theory]
    [InlineData("physical_likely")]
    [InlineData("emulator_likely")]
    [InlineData("unknown")]
    public void DeviceReportIsDecryptedWithExactNativeBodyAndHeaders(string environment)
    {
        using var rsa = RSA.Create(3072);
        var expected = DeviceReport.Replace("physical_likely", environment);
        var packet = Seal(rsa, "POST", "/api0000/totalwar/battle_start", "native-body"u8.ToArray(),
            "Bearer test-only", 219, operation: "original-operation", device: JsonValue.Create(expected));
        var request = DiagnosticTransport(rsa).Decode(packet.Envelope, DateTimeOffset.UtcNow);
        Assert.Equal(environment, request.DeviceDiagnostic.Environment);
        Assert.Equal(30, request.DeviceDiagnostic.Sdk);
        Assert.Equal("Demo01", request.DeviceDiagnostic.Model);
        Assert.Equal("native-body"u8.ToArray(), request.Body);
        Assert.Equal("Bearer test-only", request.Authorization);
        Assert.Equal("original-operation", request.Operation);
        Assert.DoesNotContain("Demo01", packet.Envelope.ToJsonString());
        CryptographicOperations.ZeroMemory(request.Key);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v2|sdk=30|os=11|manufacturer=Example|model=Demo01|abi=test|environment=physical_likely|evidence=demo")]
    [InlineData("v1|sdk=30|os=11|manufacturer=Example|model=Demo01|abi=test|environment=physical_likely|evidence=demo|extra=bad")]
    [InlineData("v1|sdk=30|os=11|manufacturer=Example|model=Demo01|abi=test|environment=physical|evidence=demo")]
    [InlineData("v1|sdk=30|sdk=30|manufacturer=Example|model=Demo01|abi=test|environment=unknown|evidence=demo")]
    public void LegacyAndMalformedDeviceHintsRemainUnknownWithoutBlockingGameplay(string? report)
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api0000/totalwar/battle_start", "unchanged"u8.ToArray(), "", 219,
            device: report is null ? null : JsonValue.Create(report));
        var request = DiagnosticTransport(rsa).Decode(packet.Envelope, DateTimeOffset.UtcNow);
        Assert.Equal(ClientDeviceDiagnostic.Unknown, request.DeviceDiagnostic);
        Assert.Equal("unchanged"u8.ToArray(), request.Body);
        CryptographicOperations.ZeroMemory(request.Key);
    }

    [Fact]
    public void DeviceHintsRejectObjectsLongValuesControlsAndUnknownKeysWithoutChangingRequest()
    {
        using var rsa = RSA.Create(3072);
        foreach (var bad in new JsonNode[] { new JsonObject { ["imei"] = "NEVER-RETAIN" },
                     JsonValue.Create(new string('a', 513))!, JsonValue.Create(DeviceReport.Replace("Demo01", "Demo01\rX"))!,
                     JsonValue.Create(DeviceReport.Replace("sdk=30", "sdk=999"))!,
                     JsonValue.Create(DeviceReport.Replace("sdk=30", "serial=30"))! })
        {
            var packet = Seal(rsa, "POST", "/api/user/home", [], "", 219, device: bad);
            var request = DiagnosticTransport(rsa).Decode(packet.Envelope, DateTimeOffset.UtcNow);
            Assert.Equal(ClientDeviceDiagnostic.Unknown, request.DeviceDiagnostic);
            CryptographicOperations.ZeroMemory(request.Key);
        }
    }

    [Fact]
    public async Task DeviceHintUsesAuthenticatedInnerPayloadAndIsRemovedAfterRequest()
    {
        using var rsa = RSA.Create(3072);
        var packet = Seal(rsa, "POST", "/api0000/totalwar/battle_start", [], "", 219, device: JsonValue.Create(DeviceReport));
        var context = TransportContext(packet);
        context.Request.Headers["X-LF-Device"] = "OUTER-UNTRUSTED";
        ClientDeviceDiagnostic? seen = null;
        var middleware = new EncryptedApiMiddleware(async c =>
        {
            seen = ClientDeviceDiagnostic.Get(c);
            await c.Response.WriteAsync("original-response");
        });
        await Invoke(middleware, context, rsa);
        Assert.Equal("Demo01", seen!.Model);
        Assert.Equal(ClientDeviceDiagnostic.Unknown, ClientDeviceDiagnostic.Get(context));
        Assert.Equal("original-response"u8.ToArray(), Convert.FromBase64String(Open(packet, Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray()))["body"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProtocolProbeOmitsDeviceHintsAndUserIdentity(bool includeDevice)
    {
        using var rsa = RSA.Create(3072);
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var ciphertext = crypto.Encrypt("{\"battle_setting\":14}", ProtocolCrypto.FixedKey);
        var native = new JsonObject
        {
            ["header"] = new JsonObject { ["app_version"] = "7.4.0", ["res_version"] = "7.4.0-local",
                ["user_id"] = "1201", ["device_type"] = "2",
                ["crypto_key"] = ProtocolCrypto.FixedKey, ["hash"] = crypto.ComputeHash(ciphertext) },
            ["body"] = ciphertext
        };
        var packet = Seal(rsa, "POST", "/api0000/totalwar/battle_start",
            Encoding.UTF8.GetBytes(native.ToJsonString()), "", 219,
            device: includeDevice ? JsonValue.Create(DeviceReport) : null);
        var context = TransportContext(packet);
        var logs = new DeviceProbeLogger();
        var codec = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()), logs);
        var middleware = new EncryptedApiMiddleware(async c =>
        {
            var request = await codec.DecodeAsync(c.Request, ProtocolKeyMode.Fixed,
                new InMemoryPlayerStore(), CancellationToken.None);
            Assert.Equal(14, request.Body["battle_setting"]!.GetValue<int>());
            await c.Response.WriteAsync("{}");
        });
        await Invoke(middleware, context, rsa);
        var fields = Assert.Single(logs.Entries);
        Assert.Equal("/api0000/totalwar/battle_start", fields["Path"]);
        Assert.DoesNotContain("UserId", fields.Keys);
        Assert.DoesNotContain(fields.Keys, key => key.StartsWith("Device", StringComparison.Ordinal));
        Assert.Equal(ClientDeviceDiagnostic.Unknown, ClientDeviceDiagnostic.Get(context));
    }

    private sealed class DeviceProbeLogger : ILogger<ProtocolCodec>
    {
        public List<Dictionary<string, object?>> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (state is IEnumerable<KeyValuePair<string, object?>> fields)
                Entries.Add(fields.ToDictionary(x => x.Key, x => x.Value));
        }
    }

    private static EncryptedApiTransport DiagnosticTransport(RSA rsa) => new(Options.Create(new ServerProtectionOptions
    { RequireEncryptedApiTransport = true, TransportPrivateKeyPkcs8Base64 = Convert.ToBase64String(rsa.ExportPkcs8PrivateKey()) }));
}
