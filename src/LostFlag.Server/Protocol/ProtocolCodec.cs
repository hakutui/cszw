using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using LostFlag.Server.Resources;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Protocol;

public sealed class ProtocolCodec(
    ProtocolCrypto crypto,
    IOptions<LostFlagOptions> options,
    ILogger<ProtocolCodec> logger,
    ProtocolResponseCaptureWriter? captureWriter = null,
    ResourceCatalog? resourceCatalog = null)
{
    public const int DefaultMaxRequestBodyBytes = 1024 * 1024;
    public const int ResourcePackagesMaxRequestBodyBytes = 8 * 1024 * 1024;
    // The native 7.4.0 client accepts the recovered protocol date shape.
    // Keep this identical for response headers and dynamic user date fields.
    public const string ServerTimeFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = null,
        WriteIndented = false
    };

    public async Task<ProtocolRequest> DecodeAsync(
        HttpRequest request,
        ProtocolKeyMode keyMode,
        IPlayerStore playerStore,
        CancellationToken cancellationToken,
        int maxRequestBodyBytes = DefaultMaxRequestBodyBytes)
    {
        var raw = await ReadBodyAsync(
            request,
            maxRequestBodyBytes,
            cancellationToken);
        var envelope = ParseEnvelope(raw);
        var headerNode = envelope["header"] as JsonObject
            ?? throw new ProtocolException("missing_header", "The protocol header is required.");
        ProtocolHeader header;
        try
        {
            header = ParseHeader(headerNode);
        }
        catch (JsonException exception)
        {
            logger.LogWarning(
                exception,
                "Invalid protocol header shape: {HeaderShape}",
                DescribeHeaderShape(headerNode));
            throw new ProtocolException("invalid_header", "The protocol header is invalid.");
        }

        var bodyNode = envelope["body"];
        var errorResponseContext = TryCreateEncryptedErrorResponseContext(
            header,
            bodyNode,
            keyMode);

        try
        {
            var player = await ResolvePlayerAsync(header, keyMode, playerStore,
                cancellationToken);
            var key = ResolveKey(header, keyMode, player);

            if (bodyNode is JsonValue value &&
                value.TryGetValue<string>(out var ciphertext))
            {
                if (!crypto.IsValidHash(ciphertext, header.Hash))
                {
                    throw new ProtocolException("invalid_hash", "The encrypted body hash does not match.");
                }

                var plaintext = crypto.Decrypt(ciphertext, key);
                JsonObject body;
                try
                {
                    body = JsonNode.Parse(plaintext) as JsonObject
                        ?? throw new ProtocolException(
                            "invalid_body",
                            "The decrypted body must be a JSON object.");
                }
                catch (JsonException)
                {
                    throw new ProtocolException(
                        "invalid_body",
                        "The decrypted body must be a JSON object.");
                }

                LogProbe(request, header, encrypted: true);
                return new ProtocolRequest(header, body, true, key, player)
                {
                    RequestPath = request.Path.Value ?? string.Empty,
                    ClientVersion = LostFlag.Server.Endpoints.ClientVersionFilter.ReadVersion(request),
                    DecryptedBody = plaintext
                };
            }

            if (!options.Value.AllowPlaintext)
            {
                throw new ProtocolException("plaintext_disabled", "Plaintext protocol requests are disabled.");
            }

            var plaintextBody = bodyNode as JsonObject ?? new JsonObject();
            LogProbe(request, header, encrypted: false);
            return new ProtocolRequest(header, plaintextBody, false, key, player)
            {
                RequestPath = request.Path.Value ?? string.Empty,
                ClientVersion = LostFlag.Server.Endpoints.ClientVersionFilter.ReadVersion(request)
            };
        }
        catch (ProtocolException exception) when (errorResponseContext is not null)
        {
            exception.SetErrorResponseContext(errorResponseContext);
            throw;
        }
    }

    public string Encode(
        ProtocolRequest request,
        FlowResponse flow,
        DateTimeOffset? compatibilityServerTime = null,
        bool includeServerTime = true)
    {
        // One response-owned copy is shared by compatibility projections. The
        // flow's durable replay body must remain unchanged across encodings.
        var body = (JsonObject)flow.Body.DeepClone();
        MusicPackProtocolProjection.ApplyOwned(body, request.ClientVersion);
        if (captureWriter is not null)
        {
            captureWriter.TryCapture(request, body, flow.Player);
        }

        var responseHeader = CreateResponseHeader(
            ResolveResponseResourceVersion(request.Header.ResourceVersion, request.ClientVersion),
            flow.Player?.AccessToken ?? request.Header.AccessToken,
            flow.Player?.UserId.ToString() ?? request.Header.UserId,
            compatibilityServerTime,
            includeServerTime);

        JsonNode responseBody;
        if (request.IsEncrypted)
        {
            var plaintext = JsonSerializer.SerializeToUtf8Bytes(body, JsonOptions);
            var ciphertext = crypto.Encrypt(plaintext, request.EncryptionKey);
            responseHeader["hash"] = crypto.ComputeHash(ciphertext);
            responseBody = JsonValue.Create(ciphertext)!;
        }
        else
        {
            responseBody = body;
        }

        var envelope = new JsonObject
        {
            ["header"] = responseHeader,
            ["error"] = null,
            ["body"] = responseBody
        };
        // The authenticated outer transport exposes only the configured resource
        // origin.193 routes native resource reads through its exact APK cache;
        // newer/missing versions still use this server-owned origin.
        if (request.ClientVersion >= 216 &&
            request.RequestPath is "/api/general/startup" or "/api0000/general/startup" or
                "/api/general/resource_packages" or "/api0000/general/resource_packages")
            envelope["lostflag_resource_origin"] = options.Value.ResourceServer.TrimEnd('/') + "/";
        if (request.ClientVersion >= 216 &&
            request.RequestPath is "/api/general/resource_packages" or "/api0000/general/resource_packages")
            envelope["lostflag_resource_packages"] = body["packages"]?.DeepClone();
        // This outer extension remains authenticated by transport/v1 and is
        // readable by the Android adapter before Unity opens the native body.
        if (request.ClientVersion >= MusicPackCatalog.MinimumClientVersion &&
            request.RequestPath is "/api/user/preload" or "/api0000/user/preload" or
                "/api/user/home" or "/api0000/user/home")
            envelope["lostflag_music_catalog"] = MusicPackProtocolProjection.Catalog();
        return envelope.ToJsonString(JsonOptions);
    }

    public string EncodeError(
        ProtocolException exception,
        ProtocolRequest? request = null,
        DateTimeOffset? compatibilityServerTime = null,
        bool includeServerTime = true,
        JsonObject? nativeError = null,
        JsonObject? errorBody = null)
    {
        var errorResponseContext = request is { IsEncrypted: true }
            ? new ProtocolErrorResponseContext(request.Header, request.EncryptionKey)
            : exception.ErrorResponseContext;
        var responseHeader = errorResponseContext is null
            ? CreateResponseHeader(
                resourceCatalog?.GetProtocolResourceVersion(options.Value.ResourceVersion, request?.ClientVersion ?? 0) ?? options.Value.ResourceVersion,
                compatibilityServerTime: compatibilityServerTime,
                includeServerTime: includeServerTime)
            : CreateResponseHeader(
                ResolveResponseResourceVersion(errorResponseContext.Header.ResourceVersion, request?.ClientVersion ?? 0),
                errorResponseContext.Header.AccessToken,
                errorResponseContext.Header.UserId,
                compatibilityServerTime,
                includeServerTime);
        JsonNode responseBody = errorBody?.DeepClone() ?? new JsonObject();
        if (errorResponseContext is not null)
        {
            var ciphertext = crypto.Encrypt(responseBody.ToJsonString(JsonOptions), errorResponseContext.EncryptionKey);
            responseHeader["hash"] = crypto.ComputeHash(ciphertext);
            responseBody = JsonValue.Create(ciphertext)!;
        }

        return new JsonObject
        {
            ["header"] = responseHeader,
            ["error"] = nativeError?.DeepClone() ?? new JsonObject
            {
                ["code"] = exception.Code,
                ["cap"] = "Protocol error",
                ["mes"] = exception.Message,
                ["debug"] = null,
                ["btns"] = new JsonArray()
            },
            ["body"] = responseBody
        }.ToJsonString(JsonOptions);
    }

    private static ProtocolErrorResponseContext? TryCreateEncryptedErrorResponseContext(
        ProtocolHeader header,
        JsonNode? bodyNode,
        ProtocolKeyMode keyMode)
    {
        if (bodyNode is not JsonValue value ||
            !value.TryGetValue<string>(out _))
        {
            return null;
        }

        var key = keyMode switch
        {
            ProtocolKeyMode.Fixed or
            ProtocolKeyMode.FixedAccount or
            ProtocolKeyMode.FixedSession => ProtocolCrypto.FixedKey,
            ProtocolKeyMode.FixedOrSession when string.IsNullOrEmpty(header.CryptoKey) ||
                                                 string.Equals(
                                                     header.CryptoKey,
                                                     ProtocolCrypto.FixedKey,
                                                     StringComparison.Ordinal) => ProtocolCrypto.FixedKey,
            _ when !string.IsNullOrEmpty(header.CryptoKey) => header.CryptoKey,
            _ => null
        };

        return key is null ? null : new ProtocolErrorResponseContext(header, key);
    }

    private async Task<PlayerRecord?> ResolvePlayerAsync(
        ProtocolHeader header,
        ProtocolKeyMode keyMode,
        IPlayerStore store,
        CancellationToken cancellationToken)
    {
        if (keyMode == ProtocolKeyMode.Fixed)
        {
            return null;
        }

        if (keyMode == ProtocolKeyMode.FixedOrSession &&
            (string.IsNullOrEmpty(header.CryptoKey) ||
             string.Equals(header.CryptoKey, ProtocolCrypto.FixedKey, StringComparison.Ordinal)))
        {
            return null;
        }

        if (!long.TryParse(header.UserId, out var userId))
        {
            throw new ProtocolException("invalid_user", "A valid user_id is required.");
        }

        var requireSessionId = keyMode is not (
                                   ProtocolKeyMode.FixedAccount or
                                   ProtocolKeyMode.Account) &&
                               options.Value.RequireSessionId;
        var player = await store.GetAuthorizedAsync(
            userId,
            header.AccessToken,
            header.SessionId,
            requireSessionId,
            cancellationToken);

        return player ?? throw new ProtocolException(
            "unauthorized",
            "登录会话已失效，请重新登录。");
    }

    private static string ResolveKey(
        ProtocolHeader header,
        ProtocolKeyMode keyMode,
        PlayerRecord? player)
    {
        if (keyMode is ProtocolKeyMode.Fixed or
            ProtocolKeyMode.FixedAccount or
            ProtocolKeyMode.FixedSession ||
            (keyMode == ProtocolKeyMode.FixedOrSession && player is null))
        {
            if (!string.IsNullOrEmpty(header.CryptoKey) &&
                !string.Equals(header.CryptoKey, ProtocolCrypto.FixedKey, StringComparison.Ordinal))
            {
                throw new ProtocolException("invalid_crypto_key", "The fixed-key request used an unknown key.");
            }

            return ProtocolCrypto.FixedKey;
        }

        if (player is null)
        {
            throw new ProtocolException("unauthorized", "An account encryption key is required.");
        }

        if (!string.Equals(header.CryptoKey, player.CryptoKey, StringComparison.Ordinal))
        {
            throw new ProtocolException(
                "invalid_crypto_key",
                "The account encryption key does not match the account.");
        }

        return player.CryptoKey;
    }

    private static async Task<string> ReadBodyAsync(
        HttpRequest request,
        int maxRequestBodyBytes,
        CancellationToken cancellationToken)
    {
        if (maxRequestBodyBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRequestBodyBytes));
        }

        if (request.ContentLength > maxRequestBodyBytes)
        {
            throw new ProtocolException("request_too_large", "The request body is too large.");
        }

        using var body = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            var read = await request.Body.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            if (body.Length + read > maxRequestBodyBytes)
            {
                throw new ProtocolException("request_too_large", "The request body is too large.");
            }

            await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
        }

        return Encoding.UTF8.GetString(body.GetBuffer(), 0, checked((int)body.Length))
            .TrimStart('\uFEFF');
    }

    private static JsonObject ParseEnvelope(string raw)
    {
        var value = raw.Trim();
        if (!value.StartsWith('{'))
        {
            var equalsIndex = value.IndexOf('=');
            if (equalsIndex >= 0)
            {
                value = value[(equalsIndex + 1)..];
            }

            try
            {
                value = Uri.UnescapeDataString(
                    value.Replace("+", " ", StringComparison.Ordinal));
            }
            catch (UriFormatException)
            {
                throw new ProtocolException(
                    "invalid_form_encoding",
                    "The request body is not valid form data.");
            }
        }

        try
        {
            return JsonNode.Parse(value) as JsonObject
                ?? throw new ProtocolException("invalid_envelope", "The request must be a JSON object.");
        }
        catch (JsonException)
        {
            throw new ProtocolException("invalid_json", "The request body is not valid JSON.");
        }
    }

    private static ProtocolHeader ParseHeader(JsonObject header)
    {
        return new ProtocolHeader
        {
            AppVersion = ReadHeaderScalar(header, "app_version"),
            NpcRescueVersion = ReadHeaderScalar(header, "npc_rescue_version"),
            ResourceVersion = ReadHeaderScalar(header, "res_version"),
            UserId = ReadHeaderScalar(header, "user_id"),
            AccessToken = ReadHeaderScalar(header, "access_token"),
            DeviceType = ReadHeaderScalar(header, "device_type"),
            SessionId = ReadHeaderScalar(header, "session_id"),
            CryptoKey = ReadHeaderScalar(header, "crypto_key"),
            Hash = ReadHeaderScalar(header, "hash")
        };
    }

    private static string ReadHeaderScalar(JsonObject header, string propertyName)
    {
        if (!header.TryGetPropertyValue(propertyName, out var node) || node is null)
        {
            return string.Empty;
        }

        if (node is not JsonValue value)
        {
            throw new JsonException($"Protocol header property '{propertyName}' must be a scalar.");
        }

        return value.GetValueKind() switch
        {
            JsonValueKind.String => value.GetValue<string>() ?? string.Empty,
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False =>
                value.ToJsonString(JsonOptions),
            JsonValueKind.Null => string.Empty,
            _ => throw new JsonException(
                $"Protocol header property '{propertyName}' must be a scalar.")
        };
    }

    private static string DescribeHeaderShape(JsonObject header)
    {
        return string.Join(
            ", ",
            header.Select(
                property => $"{property.Key}:{DescribeNodeKind(property.Value)}"));
    }

    private JsonObject CreateResponseHeader(
        string resourceVersion,
        string? accessToken = null,
        string? userId = null,
        DateTimeOffset? compatibilityServerTime = null,
        bool includeServerTime = true)
    {
        var header = new JsonObject();
        if (accessToken is not null)
        {
            header["access_token"] = accessToken;
        }

        header["app_version"] = options.Value.AppVersion;
        header["res_version"] = resourceVersion;
        if (userId is not null)
        {
            header["user_id"] = userId;
        }

        if (includeServerTime)
        {
            header["server_time"] = (
                compatibilityServerTime ?? options.Value.CompatibilityServerTime).ToString(
                ServerTimeFormat,
                CultureInfo.InvariantCulture);
        }
        header["server_time_type"] = options.Value.ServerTimeType.ToString(
            CultureInfo.InvariantCulture);
        return header;
    }

    private static bool IsUninitializedResourceVersion(string? resourceVersion)
    {
        return string.IsNullOrWhiteSpace(resourceVersion)
            || string.Equals(resourceVersion, "-1", StringComparison.Ordinal);
    }

    private string ResolveResponseResourceVersion(string? requestResourceVersion, int clientVersion = 0)
    {
        var configured = resourceCatalog?.GetProtocolResourceVersion(options.Value.ResourceVersion, clientVersion) ?? options.Value.ResourceVersion;
        if (IsUninitializedResourceVersion(requestResourceVersion) ||
            string.Equals(requestResourceVersion, configured, StringComparison.Ordinal))
        {
            return configured;
        }

        // Public Beta owns a numeric resource protocol version. A legacy cache
        // may still send 9005 (or another stale numeric value); echoing it would
        // keep the native client in an update loop. Preserve historical string
        // compatibility for non-numeric test profiles, but migrate stale
        // numeric requests to the configured server version.
        if (int.TryParse(configured, out _) &&
            int.TryParse(requestResourceVersion, out _))
        {
            return configured;
        }

        return requestResourceVersion ?? configured;
    }

    private static string DescribeNodeKind(JsonNode? node)
    {
        return node switch
        {
            null => "null",
            JsonObject => "object",
            JsonArray => "array",
            JsonValue value => value.GetValueKind().ToString(),
            _ => "unknown"
        };
    }

    private void LogProbe(HttpRequest request, ProtocolHeader header, bool encrypted)
    {
        logger.LogInformation(
            "Protocol probe {Method} {Path} encrypted={Encrypted} app={AppVersion} res={ResourceVersion}",
            request.Method, request.Path.Value, encrypted, header.AppVersion, header.ResourceVersion);
    }
}
