using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class EventBackendControlIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api", 1, 101, 300100, 300100)]
    [InlineData("/api", 2, 201, 0, 300100)]
    [InlineData("/api", 3, 303, 300300, 300300)]
    [InlineData("/api", 5, 501, 300500, 300500)]
    [InlineData("/api0000", 1, 101, 300100, 300100)]
    [InlineData("/api0000", 2, 201, 0, 300100)]
    [InlineData("/api0000", 3, 303, 300300, 300300)]
    [InlineData("/api0000", 5, 501, 300500, 300500)]
    public async Task SameEncryptedSessionTracksBackendPublicationRetirementAndRollback(
        string prefix,
        int eventGroupId,
        int eventTopGroupId,
        int expectedEventChapterId,
        int expectedArchiveChapterId)
    {
        // In-memory protocol-isolation fixture only: it does not prove PostgreSQL persistence,
        // native-resource closure, or device/resource delivery. The setting below isolates only
        // the native-resource gate so this test exercises backend release publication.
        using var eventFactory = factory.WithWebHostBuilder(
            builder => ConfigureBackendControlledEventFixture(builder));
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        await AssertEventTopNotActiveAsync(
            protocol,
            session,
            prefix,
            eventTopGroupId);

        var now = DateTimeOffset.UtcNow;
        var catalog = eventFactory.Services.GetRequiredService<RecoveredEventCatalog>();
        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == eventGroupId);
        var nativeCombatDependencies = eventFactory.Services
            .GetRequiredService<EventNativeCombatDependencyLedgerCatalog>();
        var publishedStageIds = eventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId
            ? nativeCombatDependencies.RuntimePublishedStageIds.ToArray()
            : group.Stages
                .OrderBy(stage => stage.StageNo)
                .ThenBy(stage => stage.StageId)
                .Select(stage => stage.StageId)
                .ToArray();
        var eventReleases = eventFactory.Services.GetRequiredService<IEventReleaseStore>();
        var contentReleases = eventFactory.Services.GetRequiredService<IContentReleaseStore>();
        var revision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            eventGroupId,
            now.AddMinutes(-20),
            CancellationToken.None,
            publishedStageIds: publishedStageIds);
        var deployment = await eventReleases.PublishAsync(
            revision.RevisionId,
            now.AddMinutes(-15),
            now.AddHours(1),
            now.AddMinutes(-10),
            CancellationToken.None);

        // An active deployment alone must not bypass the ContentRelease activity-revision gate.
        await AssertEventTopNotActiveAsync(
            protocol,
            session,
            prefix,
            eventTopGroupId);

        await contentReleases.PublishContentReleaseAsync(
            $"event-{eventGroupId}-initial-content",
            revision.RevisionId.ToString("D"),
            now.AddMinutes(-10),
            CancellationToken.None);

        AssertVisibleEventTop(
            await GetVisibleEventTopAsync(protocol, session, prefix, eventTopGroupId),
            eventGroupId,
            expectedEventChapterId);

        await eventReleases.RetireAsync(
            deployment.DeploymentId,
            now.AddMinutes(-3),
            CancellationToken.None);

        await AssertEventTopNotActiveAsync(
            protocol,
            session,
            prefix,
            eventTopGroupId);

        var archivePreload = await GetPreloadBodyAsync(protocol, session, prefix);
        Assert.Contains(
            expectedArchiveChapterId.ToString(CultureInfo.InvariantCulture),
            archivePreload["archived_chapter_ids"]!.AsArray()
                .Select(chapterId => chapterId!.GetValue<string>()));

        var archiveEpisodeId = expectedArchiveChapterId switch
        {
            300100 => 30010001,
            300300 => 30030001,
            300500 => 30050001,
            _ => throw new InvalidOperationException("Unexpected archive fixture.")
        };
        var archiveFinish = await protocol.PostEncryptedAsync(
            $"{prefix}/story/episode_finish", session.CryptoKey,
            new JsonObject { ["episode_id"] = archiveEpisodeId },
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, archiveFinish.StatusCode);
        Assert.True((await eventFactory.Services.GetRequiredService<IStoryStore>()
            .GetProgressAsync(long.Parse(session.UserId, CultureInfo.InvariantCulture),
                archiveEpisodeId, CancellationToken.None))?.IsCompleted);
        await AssertEventTopNotActiveAsync(protocol, session, prefix, eventTopGroupId);

        await eventReleases.RollbackAsync(
            revision.RevisionId,
            now.AddMinutes(-2),
            now.AddHours(1),
            now.AddMinutes(-2),
            CancellationToken.None);
        await contentReleases.PublishContentReleaseAsync(
            $"event-{eventGroupId}-stale-content",
            Guid.NewGuid().ToString("D"),
            now.AddMinutes(-5),
            CancellationToken.None);

        // Rollback does not revive gameplay through a stale ContentRelease binding.
        await AssertEventTopNotActiveAsync(
            protocol,
            session,
            prefix,
            eventTopGroupId);

        await contentReleases.PublishContentReleaseAsync(
            $"event-{eventGroupId}-rollback-content",
            revision.RevisionId.ToString("D"),
            now.AddMinutes(-4),
            CancellationToken.None);

        AssertVisibleEventTop(
            await GetVisibleEventTopAsync(protocol, session, prefix, eventTopGroupId),
            eventGroupId,
            expectedEventChapterId);
    }

    private static void ConfigureBackendControlledEventFixture(IWebHostBuilder builder)
    {
        builder.UseSetting("Runtime:Tier", "PublicBeta");
        builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
        builder.UseSetting("Story:EnableEventStoryArchive", "true");
        builder.UseSetting("Story:EnableDirectEventStoryArchiveViewing", "true");
        builder.UseSetting("Story:PublishedEventArchiveChapterIds:0", "300100");
        builder.UseSetting("Story:PublishedEventArchiveChapterIds:1", "300300");
        builder.UseSetting("Story:PublishedEventArchiveChapterIds:2", "300500");
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
        builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-events-740-master-candidate-v2.json");
        builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-v1.json");
    }

    private static async Task AssertEventTopNotActiveAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        string prefix,
        int eventTopGroupId)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/event/top",
            session.CryptoKey,
            EventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "event_top_not_active",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static async Task<JsonObject> GetVisibleEventTopAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        string prefix,
        int eventTopGroupId)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/event/top",
            session.CryptoKey,
            EventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static void AssertVisibleEventTop(
        JsonObject body,
        int expectedEventGroupId,
        int expectedEventChapterId)
    {
        var userEvent = Assert.Single(body["user_events"]!.AsArray())!;
        Assert.Equal(
            expectedEventGroupId.ToString(CultureInfo.InvariantCulture),
            userEvent["event_group_id"]!.GetValue<string>());
        Assert.Equal("1", userEvent["status"]!.GetValue<string>());
        Assert.Equal("0", userEvent["event_point"]!.GetValue<string>());
        Assert.Equal("0", userEvent["total_event_point"]!.GetValue<string>());
        Assert.Equal(
            expectedEventChapterId.ToString(CultureInfo.InvariantCulture),
            body["event_top_switching"]!["chapter_id"]!.GetValue<string>());
    }

    private static async Task<JsonObject> GetPreloadBodyAsync(
        ProtocolTestClient protocol,
        SessionCredentials session,
        string prefix)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static JsonObject EventTopBody(
        SessionCredentials session,
        int eventTopGroupId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["event_top_group_id"] = eventTopGroupId
        };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"event-backend-control-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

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
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            uuid);
    }

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
