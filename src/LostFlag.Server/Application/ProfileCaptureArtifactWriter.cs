using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Writes opt-in, credential-free forensic artifacts for profile editing
/// requests. The writer never receives a protocol envelope and never writes
/// the decrypted body or any request scalar value.
/// </summary>
public sealed class ProfileCaptureArtifactWriter(
    IOptions<ProfileOptions> optionsAccessor,
    IWebHostEnvironment environment,
    ILogger<ProfileCaptureArtifactWriter> logger)
{
    private const int SchemaVersion = 1;
    private const int MaxShapeDepth = 4;
    private const int MaxShapeProperties = 32;
    private const int MaxPathLength = 512;

    private readonly ProfileOptions options = optionsAccessor.Value;
    private readonly string captureDirectory = ResolveCaptureDirectory(
        optionsAccessor.Value.DecryptedRequestCaptureDirectory,
        environment.ContentRootPath);
    private readonly string webRootDirectory = ResolveWebRootDirectory(
        environment.ContentRootPath,
        environment.WebRootPath);
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private readonly byte[] requestHmacKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Writes a capture artifact from the parsed request body. Values are
    /// intentionally not retained; the body contributes only a process-keyed
    /// HMAC, sorted sanitized keys, and a bounded type/cardinality shape.
    /// </summary>
    public Task WriteAsync(
        string operation,
        string requestPath,
        JsonObject body,
        long authorizedUserId,
        CancellationToken cancellationToken) =>
        WriteArtifactAsync(
            operation,
            requestPath,
            body,
            authorizedUserId,
            cancellationToken);

    private async Task WriteArtifactAsync(
        string operation,
        string requestPath,
        JsonObject body,
        long authorizedUserId,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!options.EnableDecryptedRequestCapture)
        {
            return;
        }

        var capturedAtUtc = DateTimeOffset.UtcNow;
        var shape = BuildShape(body, MaxShapeDepth);
        var artifact = new JsonObject
        {
            ["schema_version"] = SchemaVersion,
            ["captured_at_utc"] = capturedAtUtc.ToString("O", CultureInfo.InvariantCulture),
            ["path"] = LimitPath(requestPath),
            ["operation"] = operation,
            ["authorized_user_id"] = authorizedUserId,
            ["request_hmac_sha256"] = ComputeRequestHmac(body),
            ["canonical_shape_sha256"] = JsonSemanticFingerprint.Compute(shape),
            ["keys"] = BuildSortedKeys(body),
            ["shape"] = shape
        };

        var artifactName = string.Concat(
            "profile-",
            capturedAtUtc.ToString(
                "yyyyMMddTHHmmssfffffff",
                CultureInfo.InvariantCulture),
            "-",
            Guid.NewGuid().ToString("N"),
            ".json");
        var artifactPath = Path.Combine(captureDirectory, artifactName);
        var temporaryPath = string.Concat(artifactPath, ".tmp");
        var temporaryWriteAttempted = false;
        var published = false;
        var writeGateAcquired = false;

        try
        {
            await writeGate.WaitAsync(cancellationToken);
            writeGateAcquired = true;
            EnsureCaptureDirectoryIsSafe(captureDirectory, webRootDirectory);
            Directory.CreateDirectory(captureDirectory);
            EnsureCaptureDirectoryIsSafe(captureDirectory, webRootDirectory);

            if (Directory
                    .EnumerateFiles(
                        captureDirectory,
                        "*.json",
                        SearchOption.TopDirectoryOnly)
                    .Take(options.MaxCaptureArtifacts)
                    .Count() >= options.MaxCaptureArtifacts)
            {
                throw new ProtocolException(
                    "profile_capture_quota_reached",
                    "The profile capture directory reached its configured artifact limit.");
            }

            temporaryWriteAttempted = true;
            await WriteTemporaryArtifactAsync(
                temporaryPath,
                artifact.ToJsonString(),
                cancellationToken);
            EnsureCaptureDirectoryIsSafe(captureDirectory, webRootDirectory);
            File.Move(temporaryPath, artifactPath);
            published = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or
            ArgumentException or NotSupportedException)
        {
            logger.LogError(
                exception,
                "Unable to write profile capture artifact for operation={Operation} user_id={UserId}",
                operation,
                authorizedUserId);
            throw new ProtocolException(
                "profile_capture_failed",
                "The local service could not persist the profile request capture.");
        }
        finally
        {
            if (temporaryWriteAttempted && !published)
            {
                TryDeleteTemporaryFile(temporaryPath);
            }

            if (writeGateAcquired)
            {
                writeGate.Release();
            }
        }
    }

    /// <summary>
    /// Returns whether a configured capture directory is lexically outside
    /// the web root. The writer additionally rejects reparse points at write
    /// time to prevent a link from redirecting artifacts into web content.
    /// </summary>
    public static bool IsCaptureDirectoryOutsideWebRoot(
        string captureDirectory,
        string contentRootPath,
        string? webRootPath)
    {
        if (string.IsNullOrWhiteSpace(captureDirectory))
        {
            return false;
        }

        try
        {
            var resolvedCaptureDirectory = ResolveCaptureDirectory(
                captureDirectory,
                contentRootPath);
            var resolvedWebRoot = ResolveWebRootDirectory(contentRootPath, webRootPath);
            var relativePath = Path.GetRelativePath(
                resolvedWebRoot,
                resolvedCaptureDirectory);
            return IsOutside(relativePath) &&
                   !ContainsReparsePoint(resolvedCaptureDirectory) &&
                   !ContainsReparsePoint(resolvedWebRoot);
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static JsonArray BuildSortedKeys(JsonObject body)
    {
        var keys = new JsonArray();
        foreach (var key in body
                     .Select(property => SanitizePropertyName(property.Key))
                     .Order(StringComparer.Ordinal))
        {
            keys.Add(key);
        }

        return keys;
    }

    /// <summary>
    /// Builds a bounded, value-free shape. Objects retain only field names and
    /// child shapes; arrays retain their length and the first item's shape;
    /// scalars become their JSON type. Credential field names are redacted so
    /// the artifact cannot become a credential-key index.
    /// </summary>
    internal static JsonNode BuildShape(JsonNode? node, int depth)
    {
        if (node is null)
        {
            return JsonValue.Create("null")!;
        }

        if (depth <= 0)
        {
            return JsonValue.Create(GetJsonType(node))!;
        }

        return node switch
        {
            JsonObject value => BuildObjectShape(value, depth),
            JsonArray value => BuildArrayShape(value, depth),
            JsonValue => JsonValue.Create(GetJsonType(node))!,
            _ => JsonValue.Create("unknown")!
        };
    }

    private static JsonObject BuildObjectShape(JsonObject value, int depth)
    {
        var shape = new JsonObject();
        var ordinalByName = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var property in value
                     .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                     .Take(MaxShapeProperties))
        {
            var key = SanitizePropertyName(property.Key);
            if (ordinalByName.TryGetValue(key, out var ordinal))
            {
                ordinal++;
                ordinalByName[key] = ordinal;
                key = string.Concat(key, "_", ordinal.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                ordinalByName[key] = 1;
            }

            shape[key] = BuildShape(property.Value, depth - 1);
        }

        if (value.Count > MaxShapeProperties)
        {
            shape["<truncated>"] = "object";
        }

        return shape;
    }

    private static JsonObject BuildArrayShape(JsonArray value, int depth)
    {
        var shape = new JsonObject
        {
            ["<type>"] = "array",
            ["<length>"] = value.Count
        };
        if (value.Count > 0)
        {
            shape["<item>"] = BuildShape(value[0], depth - 1);
        }

        return shape;
    }

    private static string GetJsonType(JsonNode node) =>
        node switch
        {
            JsonObject => "object",
            JsonArray => "array",
            JsonValue value => value.GetValueKind() switch
            {
                JsonValueKind.String => "string",
                JsonValueKind.Number => "number",
                JsonValueKind.True or JsonValueKind.False => "boolean",
                JsonValueKind.Null => "null",
                _ => "value"
            },
            _ => "unknown"
        };

    private static string SanitizePropertyName(string name)
    {
        if (IsCredentialProperty(name))
        {
            return "<redacted>";
        }

        return new(
            name.Take(48)
                .Select(character =>
                    char.IsLetterOrDigit(character) || character is '_' or '-'
                        ? character
                        : '?')
                .ToArray());
    }

    private static bool IsCredentialProperty(string name)
    {
        var normalized = new string(
            name
                .Where(char.IsLetterOrDigit)
                .Select(char.ToLowerInvariant)
                .ToArray());
        return normalized is "userid" or "uuid" or "deviceid" ||
               normalized.Contains("uuid", StringComparison.Ordinal) ||
               normalized.Contains("session", StringComparison.Ordinal) ||
               normalized.Contains("password", StringComparison.Ordinal) ||
               normalized.Contains("token", StringComparison.Ordinal) ||
               normalized.Contains("secret", StringComparison.Ordinal) ||
               normalized.Contains("credential", StringComparison.Ordinal) ||
               normalized.Contains("authorization", StringComparison.Ordinal) ||
               normalized.Contains("cryptokey", StringComparison.Ordinal) ||
               normalized.Contains("accesskey", StringComparison.Ordinal) ||
               normalized.EndsWith("key", StringComparison.Ordinal);
    }

    private static string LimitPath(string path) =>
        new(
            path
                .Take(MaxPathLength)
                .Select(character => char.IsControl(character) ? '?' : character)
                .ToArray());

    private static void EnsureCaptureDirectoryIsSafe(
        string resolvedCaptureDirectory,
        string resolvedWebRoot)
    {
        if (!IsOutside(Path.GetRelativePath(resolvedWebRoot, resolvedCaptureDirectory)) ||
            ContainsReparsePoint(resolvedCaptureDirectory) ||
            ContainsReparsePoint(resolvedWebRoot))
        {
            throw new UnauthorizedAccessException(
                "The profile capture directory must not traverse links or resolve inside the web root.");
        }
    }

    private static bool IsOutside(string relativePath) =>
        string.Equals(relativePath, "..", StringComparison.Ordinal) ||
        Path.IsPathRooted(relativePath) ||
        relativePath.StartsWith(
            $"..{Path.DirectorySeparatorChar}",
            StringComparison.Ordinal) ||
        relativePath.StartsWith(
            $"..{Path.AltDirectorySeparatorChar}",
            StringComparison.Ordinal);

    private static bool ContainsReparsePoint(string path)
    {
        for (var directory = new DirectoryInfo(path);
             directory is not null;
             directory = directory.Parent)
        {
            if (directory.Exists &&
                (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveCaptureDirectory(
        string configuredDirectory,
        string contentRootPath) =>
        Path.GetFullPath(configuredDirectory, contentRootPath);

    private static string ResolveWebRootDirectory(
        string contentRootPath,
        string? webRootPath) =>
        Path.GetFullPath(
            string.IsNullOrWhiteSpace(webRootPath)
                ? Path.Combine(contentRootPath, "wwwroot")
                : webRootPath,
            contentRootPath);

    private string ComputeRequestHmac(JsonObject body)
    {
        var canonicalBodySha256 = JsonSemanticFingerprint.Compute(body);
        var input = Encoding.UTF8.GetBytes(
            string.Concat("lostflag-profile-capture-v1:", canonicalBodySha256));
        return Convert.ToHexString(
                HMACSHA256.HashData(requestHmacKey, input))
            .ToLowerInvariant();
    }

    private static async Task WriteTemporaryArtifactAsync(
        string temporaryPath,
        string artifactText,
        CancellationToken cancellationToken)
    {
        var bytes = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)
            .GetBytes(artifactText);
        await using var stream = new FileStream(
            temporaryPath,
            new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                Options = FileOptions.Asynchronous | FileOptions.WriteThrough
            });
        await stream.WriteAsync(bytes, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    private static void TryDeleteTemporaryFile(string temporaryPath)
    {
        try
        {
            File.Delete(temporaryPath);
        }
        catch (IOException)
        {
            // The final artifact is never published until after the rename.
        }
        catch (UnauthorizedAccessException)
        {
            // The request remains diagnostic-only even when cleanup is denied.
        }
    }
}
