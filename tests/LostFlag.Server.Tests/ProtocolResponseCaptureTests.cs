using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ProtocolResponseCaptureTests
{
    [Fact]
    public void CapturesMatchingResponseAndRedactsSecrets()
    {
        var root = CreateRoot();
        try
        {
            var writer = CreateWriter(root, enabled: true);
            writer.TryCapture(Request("/api0000/user/home", 8),
                new JsonObject
                {
                    ["user_units"] = new JsonArray(201),
                    ["access_token"] = "planted-token"
                });

            var file = Assert.Single(Directory.GetFiles(root, "*.json"));
            var artifact = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.Equal(8, artifact["user_id"]!.GetValue<long>());
            Assert.Equal(201, artifact["body"]!["user_units"]![0]!.GetValue<int>());
            Assert.Contains("access_token", artifact["redacted_keys"]!.AsArray()
                .Select(node => node!.GetValue<string>()));
            Assert.DoesNotContain("planted-token", File.ReadAllText(file));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("/api0000/user/preload", 8, true)]
    [InlineData("/api0000/user/home", 9, true)]
    [InlineData("/api0000/user/home", 8, false)]
    public void NonMatchingPathUserOrDisabledCaptureWritesNothing(
        string path, long userId, bool enabled)
    {
        var root = CreateRoot();
        try
        {
            CreateWriter(root, enabled).TryCapture(Request(path, userId), new JsonObject());
            Assert.Empty(Directory.GetFiles(root, "*.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TruncatesBodyAndHonorsPerPathLimit()
    {
        var root = CreateRoot();
        try
        {
            var writer = CreateWriter(root, true, maxFiles: 1, maxBodyBytes: 1024);
            var request = Request("/api0000/user/home", 8);
            writer.TryCapture(request, new JsonObject { ["large"] = new string('x', 5000) });
            writer.TryCapture(request, new JsonObject { ["large"] = "second" });

            var file = Assert.Single(Directory.GetFiles(root, "*.json"));
            var artifact = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            Assert.True(artifact["truncated"]!.GetValue<bool>());
            Assert.True(new FileInfo(file).Length < 3000);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CodecOutputIsUnchangedWhenCaptureIsEnabled()
    {
        var root = CreateRoot();
        try
        {
            var request = Request("/api0000/user/home", 8);
            var flow = new FlowResponse(new JsonObject { ["user_units"] = new JsonArray(201) },
                Player(8));
            var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
            var withoutCapture = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()),
                NullLogger<ProtocolCodec>.Instance);
            var withCapture = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()),
                NullLogger<ProtocolCodec>.Instance, CreateWriter(root, true));

            Assert.Equal(withoutCapture.Encode(request, flow, new DateTimeOffset(2026, 9, 12,
                0, 0, 0, TimeSpan.Zero)), withCapture.Encode(request, flow, new DateTimeOffset(2026,
                9, 12, 0, 0, 0, TimeSpan.Zero)));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void CaptureDirectoryUnderWebRootFailsTheSharedSafetyCheck()
    {
        var root = CreateRoot();
        try
        {
            var webRoot = Path.Combine(root, "wwwroot");
            Directory.CreateDirectory(webRoot);
            Assert.False(QuestCaptureArtifactWriter.IsCaptureDirectoryOutsideWebRoot(
                webRoot, root, webRoot));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static ProtocolResponseCaptureWriter CreateWriter(
        string root, bool enabled, int maxFiles = 20, int maxBodyBytes = 4_000_000) =>
        new(Options.Create(new ProtocolCaptureOptions
        {
            EnableDecryptedResponseCapture = enabled,
            DecryptedResponseCaptureDirectory = root,
            DecryptedResponseCapturePaths = ["/user/home"],
            DecryptedResponseCaptureUserIds = [8],
            MaxFilesPerPath = maxFiles,
            MaxBodyBytes = maxBodyBytes
        }), new TestWebHostEnvironment { ContentRootPath = root },
            NullLogger<ProtocolResponseCaptureWriter>.Instance);

    private static ProtocolRequest Request(string path, long userId) =>
        new(new ProtocolHeader { UserId = userId.ToString() }, new JsonObject(), false, "", Player(userId))
        { RequestPath = path };

    private static PlayerRecord Player(long userId) =>
        new(userId, "", "", "", "", "", "", false, 0, null, 0, false, []);

    private static string CreateRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "lost-flag-protocol-capture-tests",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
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
