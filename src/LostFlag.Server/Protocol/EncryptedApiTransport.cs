using System.Globalization;
using System.IO.Compression;
using System.Buffers.Text;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Protocol;

public sealed class EncryptedApiTransport(IOptions<ServerProtectionOptions> options)
{
    public const int MaxBodyBytes = 8 * 1024 * 1024;
    public const int MaxEnvelopeBytes = 16 * 1024 * 1024;
    public const int MaxPayloadBytes = 12 * 1024 * 1024;
    private readonly byte[] privateKey = LoadKey(options.Value);

    private static byte[] LoadKey(ServerProtectionOptions options)
    {
        if (!options.RequireEncryptedApiTransport && options.TransportPrivateKeyPkcs8Base64.Length == 0 && options.TransportPrivateKeyFilePath.Length == 0) return [];
        try
        {
            var key = options.TransportPrivateKeyFilePath.Length > 0
                ? File.ReadAllBytes(options.TransportPrivateKeyFilePath)
                : Convert.FromBase64String(options.TransportPrivateKeyPkcs8Base64);
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(key, out var read);
            if (read != key.Length || rsa.KeySize < 3072) throw new CryptographicException();
            return key;
        }
        catch (Exception ex) when (ex is FormatException or CryptographicException)
        {
            throw new InvalidOperationException("Encrypted API transport requires a valid server RSA private key of at least 3072 bits.");
        }
    }

    public TransportRequest Decode(JsonObject envelope, DateTimeOffset now)
    {
        var id = String(envelope, "id");
        if (id.Length != 32 || id.Any(c => !char.IsAsciiHexDigit(c))) throw new CryptographicException();
        var timestamp = envelope["timestamp"]!.GetValue<long>();
        if (timestamp < now.ToUnixTimeMilliseconds() - 60000 || timestamp > now.ToUnixTimeMilliseconds() + 60000)
            throw new CryptographicException();
        var version = envelope["version"]!.GetValue<int>();
        if (version < 1) throw new CryptographicException();
        var gzip = envelope.ContainsKey("payload_encoding");
        if (gzip && (envelope["payload_encoding"] is not JsonValue encoding ||
            !encoding.TryGetValue<string>(out var name) || name != "gzip")) throw new CryptographicException();
        var nonce = Convert.FromBase64String(String(envelope, "nonce"));
        var data = Convert.FromBase64String(String(envelope, "data"));
        if (nonce.Length != 12 || data.Length < 16 || data.Length > 12 * 1024 * 1024) throw new CryptographicException();
        using var rsa = RSA.Create();
        rsa.ImportPkcs8PrivateKey(privateKey, out _);
        var key = rsa.Decrypt(Convert.FromBase64String(String(envelope, "key")), RSAEncryptionPadding.OaepSHA256);
        try
        {
            if (key.Length != 32) throw new CryptographicException();
            var plain = new byte[data.Length - 16];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, data.AsSpan(0, plain.Length), data.AsSpan(plain.Length), plain,
                gzip ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Aad("request", id, timestamp, version)) +
                    "\npayload_encoding=gzip") : Aad("request", id, timestamp, version));
            if (gzip) plain = InflatePayload(plain);
            var payload = JsonNode.Parse(plain) as JsonObject ?? throw new CryptographicException();
            var method = String(payload, "method");
            var path = String(payload, "path");
            if (!IsAllowed(method, path)) throw new CryptographicException();
            if (gzip && (method != "POST" || path is not
                ("/api/general/resource_packages" or "/api0000/general/resource_packages"))) throw new CryptographicException();
            var authorization = payload["authorization"]?.GetValue<string>() ?? "";
            var operation = payload["operation"]?.GetValue<string>() ?? "";
            if (authorization.Length > 512 || authorization.Any(c => c < 32 || c > 126) ||
                operation.Length > 128 || operation.Any(c => c < 32 || c > 126)) throw new CryptographicException();
            var body = Convert.FromBase64String(String(payload, "body"));
            if (body.Length > MaxBodyBytes || (method == "GET" && body.Length != 0)) throw new CryptographicException();
            return new TransportRequest(id, timestamp, version, key, method, path, authorization, operation, body)
            { DeviceDiagnostic = ClientDeviceDiagnostic.Read(payload["client_device"]) };
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private static byte[] InflatePayload(byte[] compressed)
    {
        try
        {
            // Only one member without optional headers is emitted by our client.
            // GZipStream alone can tolerate a truncated trailer.
            if (compressed.Length < 18 || compressed[0] != 0x1f || compressed[1] != 0x8b ||
                compressed[2] != 8 || compressed[3] != 0) throw new CryptographicException();
            var expectedLength = BinaryPrimitives.ReadUInt32LittleEndian(compressed.AsSpan(compressed.Length - 4));
            if (expectedLength > MaxPayloadBytes) throw new CryptographicException();
            using var input = new MemoryStream(compressed, writable: false);
            using var gzip = new GZipStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[16384];
            int count;
            while ((count = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + count > MaxPayloadBytes) throw new CryptographicException();
                output.Write(buffer, 0, count);
            }
            if (output.Length != expectedLength) throw new CryptographicException();
            return output.ToArray();
        }
        catch (InvalidDataException ex) { throw new CryptographicException("Invalid compressed payload.", ex); }
    }

    public static bool IsAllowed(string method, string path) =>
        path.Length < 200 && path.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-') &&
        method == "POST" && (path.StartsWith("/api/", StringComparison.Ordinal) ||
            path.StartsWith("/api0000/", StringComparison.Ordinal));

    public static byte[] Aad(string direction, string id, long timestamp, int version) =>
        Encoding.UTF8.GetBytes($"LF1\n{direction}\n{id}\n{timestamp.ToString(CultureInfo.InvariantCulture)}\n{version.ToString(CultureInfo.InvariantCulture)}");

    public static JsonObject Encode(TransportRequest request, int status, string contentType, byte[] body)
    {
        var (nonce, data) = EncryptResponse(request, status, contentType, body);
        return new JsonObject
        {
            ["id"] = request.Id, ["timestamp"] = request.Timestamp, ["version"] = request.Version,
            ["nonce"] = Convert.ToBase64String(nonce), ["data"] = Convert.ToBase64String(data)
        };
    }

    public static Task WriteResponseAsync(Stream output, TransportRequest request, int status,
        string contentType, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
        WriteResponseAsync(output, request, status, contentType, body, cancellationToken, null);

    internal static async Task WriteResponseAsync(Stream output, TransportRequest request, int status,
        string contentType, ReadOnlyMemory<byte> body, CancellationToken cancellationToken,
        RequestObservation? observation)
    {
        observation?.Mark("encrypt_response");
        cancellationToken.ThrowIfCancellationRequested();
        var (nonce, data) = EncryptResponse(request, status, contentType, body);
        var header = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = request.Id, timestamp = request.Timestamp, version = request.Version,
            nonce = Convert.ToBase64String(nonce)
        });
        if (observation is not null)
            observation.PlannedWireBytes = header.Length - 1L + 9 + Base64.GetMaxEncodedToUtf8Length(data.Length) + 2;
        observation?.Mark("write_response");
        await output.WriteAsync(header.AsMemory(0, header.Length - 1), cancellationToken);
        if (observation is not null) observation.WrittenWireBytes += header.Length - 1;
        await output.WriteAsync(",\"data\":\""u8.ToArray(), cancellationToken);
        if (observation is not null) observation.WrittenWireBytes += 9;
        // Base64 has no JSON quote or backslash characters. Write it in bounded,
        // three-byte-aligned chunks instead of allocating a complete string/JSON copy.
        const int chunkBytes = 48 * 1024;
        var buffer = new byte[64 * 1024];
        for (var offset = 0; offset < data.Length; offset += chunkBytes)
        {
            var count = Math.Min(chunkBytes, data.Length - offset);
            Base64.EncodeToUtf8(data.AsSpan(offset, count), buffer, out _, out var written);
            await output.WriteAsync(buffer.AsMemory(0, written), cancellationToken);
            if (observation is not null) observation.WrittenWireBytes += written;
        }
        await output.WriteAsync("\"}"u8.ToArray(), cancellationToken);
        if (observation is not null) observation.WrittenWireBytes += 2;
    }

    private static (byte[] Nonce, byte[] Data) EncryptResponse(TransportRequest request, int status,
        string contentType, ReadOnlyMemory<byte> body)
    {
        var header = JsonSerializer.SerializeToUtf8Bytes(new { status, content_type = contentType, request_payload_encoding = "gzip" });
        ReadOnlySpan<byte> bodyField = ",\"body\":\""u8;
        var base64Length = Base64.GetMaxEncodedToUtf8Length(body.Length);
        var payload = new byte[checked(header.Length - 1 + bodyField.Length + base64Length + 2)];
        header.AsSpan(0, header.Length - 1).CopyTo(payload);
        bodyField.CopyTo(payload.AsSpan(header.Length - 1));
        Base64.EncodeToUtf8(body.Span, payload.AsSpan(header.Length - 1 + bodyField.Length), out _, out _);
        "\"}"u8.CopyTo(payload.AsSpan(payload.Length - 2));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var data = new byte[payload.Length + 16];
        using var aes = new AesGcm(request.Key, 16);
        aes.Encrypt(nonce, payload, data.AsSpan(0, payload.Length), data.AsSpan(payload.Length),
            Aad("response", request.Id, request.Timestamp, request.Version));
        return (nonce, data);
    }

    private static string String(JsonObject body, string name) => body[name]!.GetValue<string>();
}

public sealed record TransportRequest(string Id, long Timestamp, int Version, byte[] Key,
    string Method, string Path, string Authorization, string Operation, byte[] Body)
{
    public ClientDeviceDiagnostic DeviceDiagnostic { get; init; } = ClientDeviceDiagnostic.Unknown;
}
