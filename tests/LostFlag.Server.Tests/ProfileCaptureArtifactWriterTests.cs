using System.Diagnostics;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProfileCaptureArtifactWriterTests
{
    [Fact]
    public async Task WriteFailureIsReportedAndDoesNotLeaveTemporaryFile()
    {
        var root = CreateTestRoot();
        try
        {
            var blockingFile = Path.Combine(root, "not-a-directory");
            await File.WriteAllTextAsync(blockingFile, "blocked");
            var writer = CreateWriter(root, Path.Combine(blockingFile, "captures"));

            var exception = await Assert.ThrowsAsync<ProtocolException>(
                () => writer.WriteAsync(
                    "comment",
                    "/api/user/comment",
                    new JsonObject { ["comment"] = "sentinel" },
                    12,
                    CancellationToken.None));

            Assert.Equal("profile_capture_failed", exception.Code);
            Assert.Empty(Directory.GetFiles(root, "*.tmp", SearchOption.AllDirectories));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancellationLeavesNoTemporaryFile()
    {
        var root = CreateTestRoot();
        var captureDirectory = Path.Combine(root, "captures");
        try
        {
            var writer = CreateWriter(root, captureDirectory);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => writer.WriteAsync(
                    "profile_setting",
                    "/api0000/user/profile_setting",
                    new JsonObject { ["profile"] = "sentinel" },
                    12,
                    cancellation.Token));

            Assert.False(Directory.Exists(captureDirectory));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DirectoryLinkIntoWebRootIsRejected()
    {
        var root = CreateTestRoot();
        var webRoot = Path.Combine(root, "wwwroot");
        var captureLink = Path.Combine(root, "capture-link");
        Directory.CreateDirectory(webRoot);
        CreateDirectoryLink(captureLink, webRoot);
        try
        {
            var writer = CreateWriter(root, captureLink, webRoot);

            var exception = await Assert.ThrowsAsync<ProtocolException>(
                () => writer.WriteAsync(
                    "comment",
                    "/api/user/comment",
                    new JsonObject { ["comment"] = "sentinel" },
                    12,
                    CancellationToken.None));

            Assert.Equal("profile_capture_failed", exception.Code);
            Assert.Empty(Directory.GetFiles(webRoot));
        }
        finally
        {
            Directory.Delete(captureLink);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ArtifactQuotaFailsClosedWithoutReplacingExistingEvidence()
    {
        var root = CreateTestRoot();
        var captureDirectory = Path.Combine(root, "captures");
        try
        {
            var writer = CreateWriter(root, captureDirectory, maxCaptureArtifacts: 1);
            var body = new JsonObject { ["comment"] = "sentinel" };

            await writer.WriteAsync(
                "comment",
                "/api/user/comment",
                body,
                12,
                CancellationToken.None);
            var exception = await Assert.ThrowsAsync<ProtocolException>(
                () => writer.WriteAsync(
                    "comment",
                    "/api/user/comment",
                    body,
                    12,
                    CancellationToken.None));

            Assert.Equal("profile_capture_quota_reached", exception.Code);
            Assert.Single(Directory.GetFiles(captureDirectory, "*.json"));
            Assert.Empty(Directory.GetFiles(captureDirectory, "*.tmp"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void LexicalCapturePathInsideWebRootIsRejected()
    {
        var root = CreateTestRoot();
        try
        {
            var webRoot = Path.Combine(root, "wwwroot");
            var captureDirectory = Path.Combine(webRoot, "profile-captures");
            Directory.CreateDirectory(webRoot);

            Assert.False(
                ProfileCaptureArtifactWriter.IsCaptureDirectoryOutsideWebRoot(
                    captureDirectory,
                    root,
                    webRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ProfileCaptureArtifactWriter CreateWriter(
        string contentRoot,
        string captureDirectory,
        string? webRoot = null,
        int maxCaptureArtifacts = 64)
    {
        var environment = new TestWebHostEnvironment
        {
            ContentRootPath = contentRoot,
            WebRootPath = webRoot ?? Path.Combine(contentRoot, "wwwroot")
        };
        return new ProfileCaptureArtifactWriter(
            Options.Create(
                new ProfileOptions
                {
                    EnableDecryptedRequestCapture = true,
                    DecryptedRequestCaptureDirectory = captureDirectory,
                    MaxCaptureArtifacts = maxCaptureArtifacts
                }),
            environment,
            NullLogger<ProfileCaptureArtifactWriter>.Instance);
    }

    private static string CreateTestRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "lost-flag-profile-writer-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    private static void CreateDirectoryLink(string linkPath, string targetPath)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return;
        }

        using var process = Process.Start(
            new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/d /c mklink /J \"{linkPath}\" \"{targetPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }) ?? throw new InvalidOperationException("Unable to start junction creation process.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"Unable to create test junction: {process.StandardError.ReadToEnd()}");
        }
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = string.Empty;

        public string EnvironmentName { get; set; } = "Testing";

        public string ContentRootPath { get; set; } = string.Empty;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
