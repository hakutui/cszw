using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

public sealed class ProtocolResponseCaptureWriter(
    IOptions<ProtocolCaptureOptions> optionsAccessor,
    IWebHostEnvironment environment,
    ILogger<ProtocolResponseCaptureWriter> logger)
{
    private static readonly string[] SensitiveFragments =
    ["token", "session", "device_uuid", "uuid", "password", "mail", "secret"];
    private readonly ProtocolCaptureOptions options = optionsAccessor.Value;
    private readonly string captureDirectory = Path.GetFullPath(
        optionsAccessor.Value.DecryptedResponseCaptureDirectory,
        environment.ContentRootPath);
    private readonly object fileGate = new();
    private readonly HashSet<string> fullPathWarnings = new(StringComparer.Ordinal);

    public void TryCapture(ProtocolRequest request, JsonObject body, PlayerRecord? flowPlayer = null)
    {
        if (!options.EnableDecryptedResponseCapture)
        {
            return;
        }

        try
        {
            var userId = flowPlayer?.UserId ?? request.Player?.UserId;
            if (userId is null || !options.DecryptedResponseCaptureUserIds.Contains(userId.Value) ||
                !options.DecryptedResponseCapturePaths.Any(path =>
                    request.RequestPath.EndsWith(path, StringComparison.Ordinal)))
            {
                return;
            }

            var redactedKeys = new JsonArray();
            var redactedBody = (JsonObject)body.DeepClone();
            Redact(redactedBody, redactedKeys);
            var serializedBody = redactedBody.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = false
            });
            var bodyBytes = Encoding.UTF8.GetByteCount(serializedBody);
            var truncated = bodyBytes > options.MaxBodyBytes;
            JsonNode storedBody = truncated
                ? serializedBody[..Math.Min(options.MaxBodyBytes, serializedBody.Length)]
                : redactedBody;
            var pathSlug = ToPathSlug(request.RequestPath);
            var artifact = new JsonObject
            {
                ["captured_at_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["path"] = request.RequestPath,
                ["user_id"] = userId.Value,
                ["byte_length"] = bodyBytes,
                ["truncated"] = truncated,
                ["redacted_keys"] = redactedKeys,
                ["body"] = storedBody
            };

            lock (fileGate)
            {
                Directory.CreateDirectory(captureDirectory);
                var existingCount = Directory.EnumerateFiles(
                    captureDirectory, $"*-{pathSlug}-u*.json").Count();
                if (existingCount >= options.MaxFilesPerPath)
                {
                    if (fullPathWarnings.Add(pathSlug))
                    {
                        logger.LogInformation(
                            "Protocol response capture limit reached for path slug {PathSlug}", pathSlug);
                    }

                    return;
                }

                var timestamp = DateTimeOffset.UtcNow.ToString(
                    "yyyyMMddTHHmmssfffZ", System.Globalization.CultureInfo.InvariantCulture);
                var artifactPath = Path.Combine(
                    captureDirectory, $"{timestamp}-{pathSlug}-u{userId.Value}.json");
                var temporaryPath = artifactPath + ".tmp";
                try
                {
                    File.WriteAllText(
                        temporaryPath,
                        artifact.ToJsonString(),
                        new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                    File.Move(temporaryPath, artifactPath);
                }
                finally
                {
                    if (File.Exists(temporaryPath))
                    {
                        File.Delete(temporaryPath);
                    }
                }
            }
        }
        catch (Exception exception)
        {
            logger.LogWarning(exception, "Unable to capture decrypted protocol response");
        }
    }

    private static void Redact(JsonObject node, JsonArray redactedKeys)
    {
        foreach (var property in node.ToList())
        {
            if (SensitiveFragments.Any(fragment =>
                    property.Key.Contains(fragment, StringComparison.OrdinalIgnoreCase)))
            {
                redactedKeys.Add(property.Key);
                node.Remove(property.Key);
                continue;
            }

            switch (property.Value)
            {
                case JsonObject child:
                    Redact(child, redactedKeys);
                    break;
                case JsonArray array:
                    foreach (var item in array)
                    {
                        Redact(item, redactedKeys);
                    }

                    break;
            }
        }
    }

    private static void Redact(JsonNode? node, JsonArray redactedKeys)
    {
        if (node is JsonObject objectNode)
        {
            Redact(objectNode, redactedKeys);
        }
        else if (node is JsonArray arrayNode)
        {
            foreach (var item in arrayNode)
            {
                Redact(item, redactedKeys);
            }
        }
    }

    private static string ToPathSlug(string path) =>
        new(path.Select(character =>
            character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9'
                ? character
                : '_').ToArray());
}
