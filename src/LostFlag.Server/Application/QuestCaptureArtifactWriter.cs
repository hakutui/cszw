using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Options;

namespace LostFlag.Server.Application;

/// <summary>
/// Writes opt-in forensic artifacts for encrypted Quest requests. The writer
/// deliberately receives only the authorized user ID, request path, and
/// decrypted body, never the protocol envelope or its credentials.
/// </summary>
public sealed class QuestCaptureArtifactWriter(
    IOptions<QuestOptions> optionsAccessor,
    IWebHostEnvironment environment,
    ILogger<QuestCaptureArtifactWriter> logger)
{
    private readonly QuestOptions options = optionsAccessor.Value;
    private readonly string captureDirectory = ResolveCaptureDirectory(
        optionsAccessor.Value.DecryptedRequestCaptureDirectory,
        environment.ContentRootPath);
    private readonly string webRootDirectory = ResolveWebRootDirectory(
        environment.ContentRootPath,
        environment.WebRootPath);

    public async Task WriteAsync(
        string operation,
        string requestPath,
        string? decryptedBody,
        long authorizedUserId,
        CancellationToken cancellationToken)
    {
        if (!options.EnableDecryptedRequestCapture ||
            decryptedBody is not { } plaintext)
        {
            return;
        }

        var capturedAtUtc = DateTimeOffset.UtcNow;
        var artifact = new JsonObject
        {
            ["schema_version"] = 1,
            ["captured_at_utc"] = capturedAtUtc.ToString("O"),
            ["path"] = requestPath,
            ["operation"] = operation,
            ["authorized_user_id"] = authorizedUserId,
            ["plaintext_sha256"] = Convert.ToHexString(
                    SHA256.HashData(Encoding.UTF8.GetBytes(plaintext)))
                .ToLowerInvariant(),
            ["decrypted_body"] = plaintext
        };

        var artifactName = string.Concat(
            "quest-",
            capturedAtUtc.ToString("yyyyMMddTHHmmssfffffff", System.Globalization.CultureInfo.InvariantCulture),
            "-",
            Guid.NewGuid().ToString("N"),
            ".json");
        var artifactPath = Path.Combine(captureDirectory, artifactName);
        var temporaryPath = string.Concat(artifactPath, ".tmp");
        var temporaryWriteAttempted = false;
        var published = false;

        try
        {
            Directory.CreateDirectory(captureDirectory);
            EnsureCaptureDirectoryIsSafe(captureDirectory, webRootDirectory);
            temporaryWriteAttempted = true;
            await File.WriteAllTextAsync(
                temporaryPath,
                artifact.ToJsonString(),
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                cancellationToken);
            File.Move(temporaryPath, artifactPath);
            published = true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogError(
                exception,
                "Unable to write Quest capture artifact for operation={Operation} user_id={UserId}",
                operation,
                authorizedUserId);
            throw new ProtocolException(
                "battle_capture_failed",
                "The local service could not persist the battle request capture.");
        }
        finally
        {
            if (temporaryWriteAttempted && !published)
            {
                TryDeleteTemporaryFile(temporaryPath);
            }
        }
    }

    public static bool IsCaptureDirectoryOutsideWebRoot(
        string captureDirectory,
        string contentRootPath,
        string? webRootPath)
    {
        if (string.IsNullOrWhiteSpace(captureDirectory))
        {
            return false;
        }

        var resolvedCaptureDirectory = ResolveCaptureDirectory(captureDirectory, contentRootPath);
        var resolvedWebRoot = ResolveWebRootDirectory(contentRootPath, webRootPath);
        var relativePath = Path.GetRelativePath(resolvedWebRoot, resolvedCaptureDirectory);
        return string.Equals(relativePath, "..", StringComparison.Ordinal) ||
               Path.IsPathRooted(relativePath) ||
               relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
               relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static void EnsureCaptureDirectoryIsSafe(
        string resolvedCaptureDirectory,
        string resolvedWebRoot)
    {
        if (!IsPathOutside(resolvedCaptureDirectory, resolvedWebRoot) ||
            ContainsReparsePoint(resolvedCaptureDirectory))
        {
            throw new UnauthorizedAccessException(
                "The Quest capture directory must not traverse links or resolve inside the web root.");
        }
    }

    private static bool IsPathOutside(string path, string root)
    {
        var relativePath = Path.GetRelativePath(root, path);
        return string.Equals(relativePath, "..", StringComparison.Ordinal) ||
               Path.IsPathRooted(relativePath) ||
               relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
               relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal);
    }

    private static bool ContainsReparsePoint(string path)
    {
        for (var directory = new DirectoryInfo(path); directory is not null; directory = directory.Parent)
        {
            if (directory.Exists &&
                (directory.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return true;
            }
        }

        return false;
    }

    private static string ResolveCaptureDirectory(string configuredDirectory, string contentRootPath) =>
        Path.GetFullPath(configuredDirectory, contentRootPath);

    private static string ResolveWebRootDirectory(string contentRootPath, string? webRootPath) =>
        Path.GetFullPath(
            string.IsNullOrWhiteSpace(webRootPath)
                ? Path.Combine(contentRootPath, "wwwroot")
                : webRootPath,
            contentRootPath);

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
