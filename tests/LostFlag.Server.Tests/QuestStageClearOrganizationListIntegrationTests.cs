using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class QuestStageClearOrganizationListIntegrationTests(
    LostFlagFactory factory) : IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ListReturnsTheExactEmptyProjectionWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await PostAsync(protocol, prefix, session, CapturedBody());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal("{\"stage_clear_organization_list\":[]}", body.ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The read-only stage clear organization list changed the player snapshot.");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ListRejectsAnyBodyOtherThanTheCapturedNonTrainingFirstStage(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        foreach (var body in InvalidBodies())
        {
            var response = await PostAsync(protocol, prefix, session, body);

            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal(
                "invalid_stage_clear_organization_list_body",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ListRequiresTheCurrentGameSessionEvenWhenGlobalValidationIsRelaxed(
        string prefix)
    {
        using var looseFactory = new StageClearOrganizationLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missing = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/stage_clear_organization_list",
            session.CryptoKey,
            CapturedBody(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(missing.Envelope["error"]!.AsObject(), "code"));

        var forged = await protocol.PostEncryptedAsync(
            $"{prefix}/quest/stage_clear_organization_list",
            session.CryptoKey,
            CapturedBody(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(forged.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TrainingListReturnsTheExactEmptyProjectionWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/training/stage_clear_organization_list",
            session.CryptoKey,
            new JsonObject
            {
                ["stage_id"] = 401,
                ["isTraining"] = true
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"stage_clear_organization_list\":[]}",
            protocol.DecryptResponseBody(response, session.CryptoKey).ToJsonString());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(long.Parse(session.UserId), CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TrainingListRequiresTrainingContextAndCurrentSession(string prefix)
    {
        using var looseFactory = new StageClearOrganizationLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missingSession = await protocol.PostEncryptedAsync(
            $"{prefix}/training/stage_clear_organization_list",
            session.CryptoKey,
            new JsonObject { ["stage_id"] = 401, ["isTraining"] = true },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missingSession.StatusCode);
        Assert.Equal(
            "unauthorized",
            RequiredString(missingSession.Envelope["error"]!.AsObject(), "code"));

        foreach (var body in new[]
        {
            new JsonObject(),
            new JsonObject { ["stage_id"] = 401 },
            new JsonObject { ["stage_id"] = 1, ["isTraining"] = false },
            new JsonObject { ["stage_id"] = 0, ["isTraining"] = true },
            new JsonObject { ["stage_id"] = "1", ["isTraining"] = true },
            new JsonObject { ["stage_id"] = 401, ["isTraining"] = true, ["extra"] = 1 }
        })
        {
            var malformed = await protocol.PostEncryptedAsync(
                $"{prefix}/training/stage_clear_organization_list",
                session.CryptoKey,
                body,
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
            Assert.Equal(
                "invalid_training_stage_clear_organization_list_body",
                RequiredString(malformed.Envelope["error"]!.AsObject(), "code"));
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TrainingListFailsClosedWithoutAPublishedPublicBetaRelease(string prefix)
    {
        using var gatedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Runtime:Tier", "PublicBeta");
            builder.UseSetting("PublicBeta:Enabled", "true");
            builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(new InMemoryContentReleaseStore());
            });
        });
        using var client = gatedFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/training/stage_clear_organization_list",
            session.CryptoKey,
            new JsonObject { ["stage_id"] = 401, ["isTraining"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "content_release_training_unavailable",
            RequiredString(response.Envelope["error"]!.AsObject(), "code"));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task TrainingListUsesThePublishedTrainingRevision(
        string prefix,
        bool publishesTraining)
    {
        var contentReleases = new InMemoryContentReleaseStore();
        await contentReleases.PublishContentReleaseAsync(
            $"training-list-release-{prefix.Trim('/')}-{publishesTraining}",
            "training-list-activity",
            DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None,
            trainingRevision: publishesTraining
                ? TrainingReleaseCatalog.Revision
                : TrainingReleaseCatalog.UnpublishedRevision);
        using var gatedFactory = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Runtime:Tier", "PublicBeta");
            builder.UseSetting("PublicBeta:Enabled", "true");
            builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(contentReleases);
            });
        });
        using var client = gatedFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/training/stage_clear_organization_list",
            session.CryptoKey,
            new JsonObject { ["stage_id"] = 401, ["isTraining"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(
            publishesTraining ? HttpStatusCode.OK : HttpStatusCode.BadRequest,
            response.StatusCode);
        if (publishesTraining)
        {
            Assert.Equal(
                "{\"stage_clear_organization_list\":[]}",
                protocol.DecryptResponseBody(response, session.CryptoKey).ToJsonString());
        }
        else
        {
            Assert.Equal(
                "content_release_training_unavailable",
                RequiredString(response.Envelope["error"]!.AsObject(), "code"));
        }
    }

    private static IReadOnlyList<JsonObject> InvalidBodies() =>
    [
        new JsonObject(),
        new JsonObject
        {
            ["stage_id"] = "110110101",
            ["isTraining"] = false
        },
        new JsonObject
        {
            ["stage_id"] = 110110102,
            ["isTraining"] = false
        },
        new JsonObject
        {
            ["stage_id"] = 110110101,
            ["isTraining"] = true
        },
        new JsonObject
        {
            ["stage_id"] = 110110101,
            ["isTraining"] = false,
            ["unexpected"] = true
        }
    ];

    private static JsonObject CapturedBody() =>
        new()
        {
            ["stage_id"] = 110110101,
            ["isTraining"] = false
        };

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            $"{prefix}/quest/stage_clear_organization_list",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"stage-clear-organization-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);

        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"));
    }

    private static string RequiredString(JsonObject objectNode, string propertyName) =>
        objectNode[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId);
}

public sealed class StageClearOrganizationLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}
