using System.Diagnostics;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class QuestCaptureArtifactWriterTests
{
    [Fact]
    public async Task WriteFailureIsReportedAsCaptureFailure()
    {
        var root = CreateTestRoot();
        try
        {
            var blockingFile = Path.Combine(root, "not-a-directory");
            await File.WriteAllTextAsync(blockingFile, "blocked");
            var writer = CreateWriter(
                root,
                Path.Combine(blockingFile, "captures"));

            var exception = await Assert.ThrowsAsync<ProtocolException>(
                () => writer.WriteAsync(
                    "battle_start",
                    "/api0000/quest/battle_start",
                    "{\"stage_id\":110110101}",
                    12,
                    CancellationToken.None));

            Assert.Equal("battle_capture_failed", exception.Code);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancellationLeavesNoTemporaryPlaintext()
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
                    "battle_finish",
                    "/api0000/quest/battle_finish",
                    new string('x', 1024 * 1024),
                    12,
                    cancellation.Token));

            Assert.Empty(Directory.GetFiles(
                captureDirectory,
                "*",
                SearchOption.TopDirectoryOnly));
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
                    "battle_skip",
                    "/api0000/quest/battle_skip",
                    "{\"stage_id\":110110101,\"deck_id\":1,\"skip_num\":1}",
                    12,
                    CancellationToken.None));

            Assert.Equal("battle_capture_failed", exception.Code);
            Assert.Empty(Directory.GetFiles(webRoot));
        }
        finally
        {
            Directory.Delete(captureLink);
            Directory.Delete(root, recursive: true);
        }
    }

    private static QuestCaptureArtifactWriter CreateWriter(
        string contentRoot,
        string captureDirectory,
        string? webRoot = null)
    {
        var environment = new TestWebHostEnvironment
        {
            ContentRootPath = contentRoot,
            WebRootPath = webRoot ?? Path.Combine(contentRoot, "wwwroot")
        };
        return new QuestCaptureArtifactWriter(
            Options.Create(
                new QuestOptions
                {
                    EnableDecryptedRequestCapture = true,
                    DecryptedRequestCaptureDirectory = captureDirectory
                }),
            environment,
            NullLogger<QuestCaptureArtifactWriter>.Instance);
    }

    private static string CreateTestRoot()
    {
        var root = Path.Combine(
            Path.GetTempPath(),
            "lost-flag-quest-writer-tests",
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
