using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class ExpeditionEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EnabledPermanentProjectionClearsTheNativeSlotWithoutAnOffer(string prefix)
    {
        using var projectionFactory = factory.WithWebHostBuilder(builder =>
            builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var response = await protocol.PostEncryptedAsync($"{prefix}/expedition/list", session.CryptoKey,
            new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var row = Assert.Single(body["user_expedition_requests"]!.AsArray())!.AsObject();
        Assert.Equal("40", row["status"]!.ToString());
        Assert.Equal("1", row["position"]!.ToString());
        Assert.Equal("0", row["is_expired"]!.ToString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionListDefaultsToNativeEmptyListsForAuthenticatedSessions(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(3, body.Count);
        Assert.Empty(body["opened_event_ids"]!.AsArray());
        Assert.Empty(body["user_expedition_requests"]!.AsArray());
        Assert.Empty(body["user_expedition_decks"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionListAcceptsTheNativeClientIdentityBody(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/list",
            session.CryptoKey,
            new JsonObject
            {
                ["user_id"] = session.UserId,
                ["uuid"] = Guid.NewGuid().ToString("D")
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Empty(body["user_expedition_requests"]!.AsArray());
        Assert.Empty(body["user_expedition_decks"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionListProjectsTheStablePermanentBeforeRequestWhenExplicitlyEnabled(
        string prefix)
    {
        using var projectionFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.True(
            JsonNode.DeepEquals(
                BuildPermanentBeforeExpeditionResponse(session.UserId),
                body),
            body.ToJsonString());

        var preload = await protocol.PostEncryptedAsync(
            $"{prefix}/user/preload",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);

        var expeditionSlotSetting = protocol.DecryptResponseBody(preload, session.CryptoKey)
            ["game_settings"]!
            .AsArray()
            .Single(setting =>
                setting!["key_category"]!.GetValue<string>() ==
                "max_num_expedition_request")!
            .AsObject();
        Assert.Equal("0", expeditionSlotSetting["key_id"]!.GetValue<string>());
        Assert.Equal("7", expeditionSlotSetting["value"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionListNeverOffersAnUndispatchedTripAsARunningCountdown(
        string prefix)
    {
        using var projectionFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        // The client renders end_time minus header.server_time, so every refresh of
        // an offer nobody dispatched has to read as elapsed. A future end_time here
        // showed a three hour trip the player never started, recomputed from each
        // response's server_time so leaving the screen restarted the countdown.
        for (var refresh = 1; refresh <= 2; refresh++)
        {
            var response = await protocol.PostEncryptedAsync(
                $"{prefix}/expedition/list",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var request = Assert.Single(
                protocol.DecryptResponseBody(response, session.CryptoKey)
                    ["user_expedition_requests"]!
                    .AsArray())!.AsObject();
            Assert.Equal("20", request["status"]!.GetValue<string>());

            var serverTime = ParseProtocolTime(
                response.Envelope["header"]!["server_time"]!.GetValue<string>());
            var endTime = ParseProtocolTime(request["end_time"]!.GetValue<string>());
            Assert.True(
                endTime < serverTime,
                $"Refresh {refresh} offered end_time {endTime:u} at server time {serverTime:u}.");
            Assert.NotEqual(
                serverTime.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
                endTime);
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ExpeditionCheckExpiredReturnsNativeEmptyRequestsForAuthenticatedSessions(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/check_expired",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(response, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray());
    }

    [Fact]
    public async Task ExpeditionCheckExpiredDoesNotMutateTheEnabledPermanentProjection()
    {
        using var projectionFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var expired = await protocol.PostEncryptedAsync(
            "/api/expedition/check_expired",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        Assert.Empty(
            protocol.DecryptResponseBody(expired, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray());

        var listed = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                BuildPermanentBeforeExpeditionResponse(session.UserId),
                protocol.DecryptResponseBody(listed, session.CryptoKey)));
    }

    [Fact]
    public async Task ExpeditionProjectionUsesAStablePerPlayerAuthIdWithoutCrossPlayerSharing()
    {
        using var projectionFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var firstSession = await EstablishSessionAsync(protocol, "/api");

        var firstAuthId = await ReadProjectedAuthIdAsync(protocol, "/api", firstSession);
        var reloginSession = await ReLoginAsync(protocol, "/api", firstSession);
        var reloginAuthId = await ReadProjectedAuthIdAsync(
            protocol,
            "/api",
            reloginSession);
        var secondSession = await EstablishSessionAsync(protocol, "/api");
        var secondAuthId = await ReadProjectedAuthIdAsync(protocol, "/api", secondSession);

        Assert.Equal(firstSession.UserId, reloginSession.UserId);
        Assert.Equal(firstAuthId, reloginAuthId);
        Assert.Equal(firstSession.UserId, firstAuthId);
        Assert.NotEqual(firstAuthId, secondAuthId);
        Assert.Equal(secondSession.UserId, secondAuthId);
    }

    [Fact]
    public async Task PermanentOfferUsesTheSameHistoricalClockAsTheResponseHeader()
    {
        using var projectionFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting(
                    "Expedition:EnablePermanentBeforeExpeditionProjection",
                    "true");
            });
        using var client = projectionFactory.CreateClient();
        var releases = projectionFactory.Services.GetRequiredService<IEventReleaseStore>();
        var now = DateTimeOffset.UtcNow;
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(
            eventGroupId: 1,
            createdAtUtc: now.AddMinutes(-2),
            CancellationToken.None,
            publishedStageIds: [5001101, 5001102, 5001103, 5001104, 5001105]);
        await releases.PublishAsync(
            revision.RevisionId,
            startsAtUtc: now.AddHours(-1),
            endsAtUtc: now.AddHours(1),
            publishedAtUtc: now.AddMinutes(-1),
            CancellationToken.None);

        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var response = await protocol.PostEncryptedAsync(
            "/api0000/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var serverTime = DateTime.ParseExact(
            response.Envelope["header"]!["server_time"]!.GetValue<string>(),
            ProtocolCodec.ServerTimeFormat,
            System.Globalization.CultureInfo.InvariantCulture);
        var request = Assert.Single(
            protocol.DecryptResponseBody(response, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!
            .AsObject();
        var receivedTime = DateTime.ParseExact(
            request["received_time"]!.GetValue<string>(),
            ProtocolCodec.ServerTimeFormat,
            System.Globalization.CultureInfo.InvariantCulture);
        var orderAvailableTime = DateTime.ParseExact(
            request["order_available_time"]!.GetValue<string>(),
            ProtocolCodec.ServerTimeFormat,
            System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(serverTime, receivedTime);
        var expectedHorizon = new DateTimeOffset(2050, 1, 1, 0, 0, 0, TimeSpan.Zero)
            .ToOffset(TimeSpan.FromHours(9));
        Assert.Equal(expectedHorizon.DateTime, orderAvailableTime);
    }

    [Fact]
    public async Task ExpeditionCheckExpiredRejectsMalformedBodiesAndInvalidSessions()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var malformed = await protocol.PostEncryptedAsync(
            "/api/expedition/check_expired",
            session.CryptoKey,
            new JsonObject { ["unexpected"] = true },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal(
            "invalid_expedition_check_expired_body",
            malformed.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var forged = await protocol.PostEncryptedAsync(
            "/api/expedition/check_expired",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"invalid-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExpeditionListRejectsRequestsWithoutALoginSession()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var account = await EstablishAccountAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            account.CryptoKey,
            new JsonObject(),
            account.UserId,
            account.AccessToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unauthorized",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExpeditionListAcceptsTheNativePercentEncodedEnvelope()
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var payload = protocol.BuildEncryptedEnvelope(
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        using var content = new StringContent(
            Uri.EscapeDataString(payload.ToJsonString()),
            Encoding.UTF8,
            "application/x-www-form-urlencoded");

        var response = await client.PostAsync(
            "/api0000/expedition/list",
            content);
        var envelope = JsonNode.Parse(
            await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ciphertext = envelope["body"]!.GetValue<string>();
        var body = JsonNode.Parse(
            new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(ciphertext, session.CryptoKey))!.AsObject();
        Assert.Empty(body["user_expedition_requests"]!.AsArray());
        Assert.Empty(body["user_expedition_decks"]!.AsArray());
    }

    [Fact]
    public async Task ExpeditionLifecycleRequiresItsOwnExplicitGate()
    {
        using var projectionFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true"));
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "expedition_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task PublicBetaExpeditionAcceptRequiresAPublishedRewardRevision()
    {
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                // This fixture verifies reward publication, not the physical combat archive.
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "content_release_reward_unavailable",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task PublicBetaExpeditionAcceptAllowsLocalPreviewWhenPublishedReleaseIsNotRequired()
    {
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "false");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var request = Assert.Single(
            protocol.DecryptResponseBody(response, session.CryptoKey)
                ["user_expedition_requests"]!.AsArray())!.AsObject();
        Assert.Equal("30", request["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task PublicBetaExpeditionFinishRequiresAPublishedRewardRevision()
    {
        var contentReleases = new InMemoryContentReleaseStore();
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IContentReleaseStore>();
                    services.AddSingleton<IContentReleaseStore>(contentReleases);
                });
            });
        var published = await contentReleases.PublishContentReleaseAsync(
            $"expedition-reward-retired-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow.AddMinutes(-5),
            CancellationToken.None);
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var accepted = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        await contentReleases.RetireAsync(
            published.RevisionId,
            "expedition-test",
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        var finished = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = session.UserId },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, finished.StatusCode);
        Assert.Equal(
            "content_release_reward_unavailable",
            finished.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var listed = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listedRequest = Assert.Single(
            protocol.DecryptResponseBody(listed, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!.AsObject();
        Assert.Equal("30", listedRequest["status"]!.GetValue<string>());

        var assets = lifecycleFactory.Services.GetRequiredService<InMemoryBattleSettlementStore>();
        var unchangedAssets = await assets.GetAssetsAsync(
            long.Parse(session.UserId, System.Globalization.CultureInfo.InvariantCulture),
            CancellationToken.None);
        Assert.Equal(0, unchangedAssets.OrdinaryCoin);
        Assert.Empty(unchangedAssets.Items);
        Assert.DoesNotContain(
            await assets.ListAssetLedgerAsync(
                long.Parse(session.UserId, System.Globalization.CultureInfo.InvariantCulture),
                CancellationToken.None),
            entry => entry.SourceKind == "expedition");
    }

    [Fact]
    public async Task PublicBetaExpeditionLifecycleCompletesWithPublishedMatchingRewardRevision()
    {
        const string compatibilityServerTime = "2030-05-06T12:00:00+09:00";
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        var contentReleases = new InMemoryContentReleaseStore();
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("LostFlag:CompatibilityServerTime", compatibilityServerTime);
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IContentReleaseStore>();
                    services.AddSingleton<IContentReleaseStore>(contentReleases);
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                });
            });
        await contentReleases.PublishContentReleaseAsync(
            $"expedition-reward-positive-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow.AddMinutes(-5),
            CancellationToken.None);

        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var accepted = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        AssertExpeditionTimes(
            accepted,
            protocol,
            session.CryptoKey,
            expectedStatus: "30",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime));

        clock.Advance(TimeSpan.FromSeconds(PermanentExpeditionPolicy.DurationSeconds));
        var expired = await protocol.PostEncryptedAsync(
            "/api/expedition/check_expired",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        AssertExpeditionTimes(
            expired,
            protocol,
            session.CryptoKey,
            expectedStatus: "30",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime));

        var finishBody = new JsonObject { ["auth_id"] = session.UserId };
        var finished = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            session.CryptoKey,
            finishBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        var finishedBody = protocol.DecryptResponseBody(finished, session.CryptoKey);
        Assert.Equal("200", finishedBody["reward"]!["ordinary_coin"]!.GetValue<string>());

        var replay = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            session.CryptoKey,
            finishBody,
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                finishedBody,
                protocol.DecryptResponseBody(replay, session.CryptoKey)));

        var listed = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listedBody = protocol.DecryptResponseBody(listed, session.CryptoKey);
        var nextRequest = Assert.Single(
            listedBody["user_expedition_requests"]!.AsArray())!.AsObject();
        Assert.Equal("20", nextRequest["status"]!.GetValue<string>());
        Assert.Equal(
            ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            ParseProtocolTime(nextRequest["received_time"]!.GetValue<string>()));
    }

    [Fact]
    public async Task BattleDroppedExpeditionRequestsPreserveSiblingsAcrossOneCompleteLifecycle()
    {
        const string compatibilityServerTime = "2030-05-06T12:00:00+09:00";
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:CompatibilityServerTime", compatibilityServerTime);
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton<TimeProvider>(clock);
                });
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var userId = long.Parse(
            session.UserId,
            System.Globalization.CultureInfo.InvariantCulture);
        var battleStore = lifecycleFactory.Services
            .GetRequiredService<InMemoryBattleSettlementStore>();
        var preload = await protocol.PostEncryptedAsync(
            "/api/user/preload", session.CryptoKey, new JsonObject(),
            session.UserId, session.AccessToken, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
        var slotCount = int.Parse(protocol.DecryptResponseBody(preload, session.CryptoKey)
            ["game_settings"]!.AsArray().Single(setting =>
                setting!["key_category"]!.GetValue<string>() == "max_num_expedition_request")!
            ["value"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);
        var snapshot = OrdinaryBattleDropRollServiceTests
            .CreateAssetAndExpeditionDropSnapshot();
        var startedAtUtc = clock.GetUtcNow();
        var start = await battleStore.StartAsync(
            userId,
            session.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "http-expedition-drop-start",
            startedAtUtc,
            CancellationToken.None,
            dropSnapshotFactory: () => snapshot);
        var ticket = await battleStore.GetTicketAsync(
            userId,
            session.SessionId,
            startedAtUtc,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, start.Status);
        Assert.NotNull(ticket);
        var battleFinish = await battleStore.FinishAsync(
            userId,
            session.SessionId,
            ticket!.TicketId,
            "http-expedition-drop-finish",
            1,
            startedAtUtc.AddSeconds(1),
            _ => "{\"ok\":true}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, battleFinish.Status);

        clock.Advance(TimeSpan.FromSeconds(1));
        var secondStartedAtUtc = clock.GetUtcNow();
        var secondStart = await battleStore.StartAsync(
            userId,
            session.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            "http-expedition-drop-start-2",
            secondStartedAtUtc,
            CancellationToken.None,
            allowSameSessionRepeat: true,
            dropSnapshotFactory: () => snapshot);
        var secondTicket = await battleStore.GetTicketAsync(
            userId,
            session.SessionId,
            secondStartedAtUtc,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, secondStart.Status);
        Assert.NotNull(secondTicket);
        var secondBattleFinish = await battleStore.FinishAsync(
            userId,
            session.SessionId,
            secondTicket!.TicketId,
            "http-expedition-drop-finish-2",
            1,
            secondStartedAtUtc.AddSeconds(1),
            _ => "{\"ok\":true}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, secondBattleFinish.Status);
        clock.Advance(TimeSpan.FromSeconds(1));

        var listed = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listedRequests = protocol.DecryptResponseBody(listed, session.CryptoKey)
            ["user_expedition_requests"]!.AsArray();
        Assert.Equal(3, listedRequests.Count);
        // The native controller indexes its preload-sized slot array by position.
        // A successful HTTP response is not usable if a later drop exceeds it.
        Assert.All(listedRequests, request => Assert.InRange(
            int.Parse(request!["position"]!.GetValue<string>(),
                System.Globalization.CultureInfo.InvariantCulture), 1, slotCount));
        var droppedRequests = listedRequests
            .Select(node => node!.AsObject())
            .Where(node => node["auth_id"]!.GetValue<string>() != session.UserId)
            .ToArray();
        Assert.Equal(2, droppedRequests.Length);
        var dropped = droppedRequests[0];
        var droppedAuthId = dropped["auth_id"]!.GetValue<string>();
        var siblingAuthId = droppedRequests[1]["auth_id"]!.GetValue<string>();
        Assert.Equal("20", dropped["status"]!.GetValue<string>());
        Assert.Equal("2", dropped["position"]!.GetValue<string>());
        Assert.Equal("6", dropped["expedition_request_id"]!.GetValue<string>());
        Assert.Equal("3", droppedRequests[1]["position"]!.GetValue<string>());

        var accepted = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(droppedAuthId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedRequests = protocol.DecryptResponseBody(accepted, session.CryptoKey)
            ["user_expedition_requests"]!.AsArray();
        Assert.Equal(3, acceptedRequests.Count);
        Assert.Equal(
            "30",
            acceptedRequests
                .Select(node => node!.AsObject())
                .Single(node => node["auth_id"]!.GetValue<string>() == droppedAuthId)
                ["status"]!.GetValue<string>());

        clock.Advance(TimeSpan.FromSeconds(PermanentExpeditionPolicy.DurationSeconds));
        var expired = await protocol.PostEncryptedAsync(
            "/api/expedition/check_expired",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        var expiredRequests = protocol.DecryptResponseBody(expired, session.CryptoKey)
            ["user_expedition_requests"]!.AsArray()
            .Select(node => node!.AsObject())
            .ToArray();
        Assert.Equal(3, expiredRequests.Length);
        var expiredRequest = expiredRequests.Single(
            node => node["auth_id"]!.GetValue<string>() == droppedAuthId);
        Assert.Equal(droppedAuthId, expiredRequest["auth_id"]!.GetValue<string>());
        Assert.Equal("30", expiredRequest["status"]!.GetValue<string>());
        Assert.Equal(
            "20",
            expiredRequests.Single(
                    node => node["auth_id"]!.GetValue<string>() == siblingAuthId)
                ["status"]!.GetValue<string>());

        var finished = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = droppedAuthId },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        var finishRemaining = protocol.DecryptResponseBody(finished, session.CryptoKey)
            ["user_expedition_requests"]!.AsArray()
            .Select(node => node!.AsObject())
            .ToArray();
        Assert.Equal(3, finishRemaining.Length);
        Assert.Contains(finishRemaining, node => node["auth_id"]!.GetValue<string>() == droppedAuthId &&
            node["status"]!.GetValue<string>() == "50");
        Assert.Contains(
            finishRemaining,
            node => node["auth_id"]!.GetValue<string>() == session.UserId &&
                node["status"]!.GetValue<string>() == "20");
        Assert.Contains(
            finishRemaining,
            node => node["auth_id"]!.GetValue<string>() == siblingAuthId &&
                node["status"]!.GetValue<string>() == "20");

        var relisted = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, relisted.StatusCode);
        var remaining = protocol.DecryptResponseBody(relisted, session.CryptoKey)
            ["user_expedition_requests"]!.AsArray()
            .Select(node => node!.AsObject())
            .ToArray();
        Assert.Equal(2, remaining.Length);
        Assert.Contains(
            remaining,
            node => node["auth_id"]!.GetValue<string>() == session.UserId &&
                node["status"]!.GetValue<string>() == "20");
        Assert.Contains(
            remaining,
            node => node["auth_id"]!.GetValue<string>() == siblingAuthId &&
                node["status"]!.GetValue<string>() == "20");
    }

    [Fact]
    public async Task ExpeditionAcceptRejectsMoreThanFiveSavedParticipants()
    {
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var unitIds = new[] { 101, 201, 301, 401, 501, 601 };
        var mutationGate =
            lifecycleFactory.Services.GetRequiredService<IInMemoryPlayerMutationSessionGate>();
        var seeded = await mutationGate.ExecuteAuthorizedPlayerMutationAsync(
            long.Parse(session.UserId, System.Globalization.CultureInfo.InvariantCulture),
            session.AccessToken,
            session.SessionId,
            session.DeviceUuid,
            current =>
            {
                var units = current.Units
                    .Concat(
                        unitIds
                            .Except(current.Units.Select(unit => unit.UnitId))
                            .Select(
                                unitId => new PlayerUnitRecord(
                                    unitId,
                                    DateTimeOffset.UtcNow,
                                    1,
                                    0,
                                    1,
                                    1,
                                    1,
                                    false,
                                    0,
                                    0)))
                    .ToArray();
                var deck = new PlayerDeckRecord(
                    1,
                    unitIds
                        .Select(
                            (unitId, index) =>
                                new PlayerDeckPositionRecord(index + 1, unitId))
                        .ToArray());
                return new InMemoryAuthorizedPlayerMutation<bool>(
                    current with { Units = units, Decks = [deck] },
                    true);
            },
            () => false,
            CancellationToken.None);
        Assert.True(seeded);

        var response = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId, unitIds),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_expedition_deck",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExpeditionAcceptRejectsAnotherPublishedRewardRevision()
    {
        var contentReleases = new InMemoryContentReleaseStore();
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IContentReleaseStore>();
                    services.AddSingleton<IContentReleaseStore>(contentReleases);
                });
            });
        await contentReleases.PublishContentReleaseAsync(
            $"expedition-reward-mismatch-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow.AddMinutes(-5),
            CancellationToken.None,
            rewardRevision: "another-reward-revision");
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "content_release_reward_unavailable",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExpeditionFinishRejectsAnotherPublishedRewardRevision()
    {
        var contentReleases = new InMemoryContentReleaseStore();
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IContentReleaseStore>();
                    services.AddSingleton<IContentReleaseStore>(contentReleases);
                });
            });
        await contentReleases.PublishContentReleaseAsync(
            $"expedition-reward-valid-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow.AddMinutes(-10),
            CancellationToken.None);
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var accepted = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        await contentReleases.PublishContentReleaseAsync(
            $"expedition-reward-invalid-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow.AddMinutes(-5),
            CancellationToken.None,
            rewardRevision: "another-reward-revision");
        var finished = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            session.CryptoKey,
            new JsonObject { ["auth_id"] = session.UserId },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, finished.StatusCode);
        Assert.Equal(
            "content_release_reward_unavailable",
            finished.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Fact]
    public async Task ExpeditionAcceptPersistsTheCanonicalSavedDeckAndReplaysEquivalentBodies()
    {
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var accepted = await protocol.PostEncryptedAsync(
            "/api0000/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedBody = protocol.DecryptResponseBody(accepted, session.CryptoKey);
        var acceptedRequest = Assert.Single(acceptedBody["user_expedition_requests"]!.AsArray())!.AsObject();
        Assert.Equal("30", acceptedRequest["status"]!.GetValue<string>());
        Assert.Equal("1", acceptedRequest["deck_id"]!.GetValue<string>());
        Assert.Equal(
            new[] { "101", "201" },
            acceptedBody["user_expedition_decks"]!.AsArray()[0]!["positions"]!.AsArray()
                .Select(position => position!["unit_id"]!.GetValue<string>()));

        var replay = await protocol.PostEncryptedAsync(
            "/api0000/expedition/accept",
            session.CryptoKey,
            BuildAcceptBody(session.UserId, reorderTopLevelFields: true),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var replayRequest = Assert.Single(
            protocol.DecryptResponseBody(replay, session.CryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!.AsObject();
        Assert.Equal(
            acceptedRequest["received_time"]!.GetValue<string>(),
            replayRequest["received_time"]!.GetValue<string>());

        var listed = await protocol.PostEncryptedAsync(
            "/api0000/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var listBody = protocol.DecryptResponseBody(listed, session.CryptoKey);
        Assert.Equal("30", Assert.Single(listBody["user_expedition_requests"]!.AsArray())!
            ["status"]!.GetValue<string>());
        Assert.Single(listBody["user_expedition_decks"]!.AsArray());
    }

    [Fact]
    public async Task ExpeditionLifecycleUsesOneCompatibilityClockAcrossThreeHoursAndASecondDispatch()
    {
        const string compatibilityServerTime = "2030-05-06T12:00:00+09:00";
        var clock = new ManualTimeProvider(
            new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("LostFlag:CompatibilityServerTime", compatibilityServerTime);
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<TimeProvider>();
                        services.AddSingleton<TimeProvider>(clock);
                    });
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var runningSession = await EstablishSessionAsync(protocol, "/api");
        var offered = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            runningSession.CryptoKey,
            new JsonObject(),
            runningSession.UserId,
            runningSession.AccessToken,
            runningSession.SessionId);
        Assert.Equal(HttpStatusCode.OK, offered.StatusCode);
        AssertExpeditionTimes(
            offered,
            protocol,
            runningSession.CryptoKey,
            expectedStatus: "20",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime));

        var accepted = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            runningSession.CryptoKey,
            BuildAcceptBody(runningSession.UserId),
            runningSession.UserId,
            runningSession.AccessToken,
            runningSession.SessionId);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var acceptedRequest = AssertExpeditionTimes(
            accepted,
            protocol,
            runningSession.CryptoKey,
            expectedStatus: "30",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime));

        clock.Advance(TimeSpan.FromHours(1));
        var relogin = await ReLoginAsync(protocol, "/api", runningSession);
        var relisted = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            relogin.CryptoKey,
            new JsonObject(),
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, relisted.StatusCode);
        var relistedRequest = AssertExpeditionTimes(
            relisted,
            protocol,
            relogin.CryptoKey,
            expectedStatus: "30",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime).AddHours(1),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime));
        Assert.Equal(
            acceptedRequest["received_time"]!.GetValue<string>(),
            relistedRequest["received_time"]!.GetValue<string>());
        Assert.Equal(
            acceptedRequest["end_time"]!.GetValue<string>(),
            relistedRequest["end_time"]!.GetValue<string>());

        clock.Advance(TimeSpan.FromHours(2));

        var expired = await protocol.PostEncryptedAsync(
            "/api/expedition/check_expired",
            relogin.CryptoKey,
            new JsonObject(),
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
        AssertExpeditionTimes(
            expired,
            protocol,
            relogin.CryptoKey,
            expectedStatus: "30",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime));

        var finishBody = new JsonObject { ["auth_id"] = relogin.UserId };
        var finished = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            relogin.CryptoKey,
            finishBody,
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, finished.StatusCode);
        Assert.Equal(
            ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds)
                .ToString(ProtocolCodec.ServerTimeFormat, System.Globalization.CultureInfo.InvariantCulture),
            finished.Envelope["header"]!["server_time"]!.GetValue<string>());
        var finishedBody = protocol.DecryptResponseBody(finished, relogin.CryptoKey);
        var reward = finishedBody["reward"]!.AsObject();
        Assert.Equal("200", reward["ordinary_coin"]!.GetValue<string>());
        Assert.Equal("0", reward["boost_ordinary_coin"]!.GetValue<string>());
        // ExpeditionFinishResponseRewardData carries five fields. These two used to be
        // omitted, and the client renders whatever the payload omits as zero — hence the
        // "Exp +0" rows and the blank conquest-point counter on the result screen.
        Assert.Equal(
            PermanentExpeditionPolicy.RewardUnitExp.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            reward["unit_exp"]!.GetValue<string>());
        Assert.Equal("0", reward["boost_unit_exp"]!.GetValue<string>());
        Assert.Equal(
            PermanentExpeditionPolicy.RewardConquestPoint.ToString(
                System.Globalization.CultureInfo.InvariantCulture),
            reward["conquest_point"]!.GetValue<string>());

        // reward_type is RewardTypeID (40 = REWARD_COMPLETE), not the AssortmentTypeID
        // that the master table's identically named column holds. Publishing 2201 here
        // fed a value outside the enum to the client's label switch, which then activated
        // no sprite and drew the reward tile as a white box.
        var rewardRow = finishedBody["rewards"]!.AsArray()[0]!.AsObject();
        Assert.Equal("40", rewardRow["reward_type"]!.GetValue<string>());
        Assert.Equal("2201", rewardRow["any_type"]!.GetValue<string>());

        // The single-claim payload is ExtendRewardData, whose one member is the singular
        // object event_point. Publishing the plural array event_points here was the
        // finish_auto shape (ExtendRewardAutoData), so the client deserialised event_point
        // as null and dropped any event points the claim granted.
        var extendsRewards = finishedBody["extends_rewards"]!.AsObject();
        Assert.Equal("event_point", Assert.Single(extendsRewards).Key);
        Assert.Null(extendsRewards["event_point"]);

        var replay = await protocol.PostEncryptedAsync(
            "/api/expedition/finish",
            relogin.CryptoKey,
            finishBody,
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(
            JsonNode.DeepEquals(
                finishedBody,
                protocol.DecryptResponseBody(replay, relogin.CryptoKey)));

        var offeredAgain = await protocol.PostEncryptedAsync(
            "/api/expedition/list",
            relogin.CryptoKey,
            new JsonObject(),
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, offeredAgain.StatusCode);
        AssertExpeditionTimes(
            offeredAgain,
            protocol,
            relogin.CryptoKey,
            expectedStatus: "20",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds));

        var acceptedAgain = await protocol.PostEncryptedAsync(
            "/api/expedition/accept",
            relogin.CryptoKey,
            BuildAcceptBody(relogin.UserId),
            relogin.UserId,
            relogin.AccessToken,
            relogin.SessionId);
        Assert.Equal(HttpStatusCode.OK, acceptedAgain.StatusCode);
        AssertExpeditionTimes(
            acceptedAgain,
            protocol,
            relogin.CryptoKey,
            expectedStatus: "30",
            expectedServerTime: ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
            expectedReceivedAt: ParseProtocolTime(compatibilityServerTime)
                .AddSeconds(PermanentExpeditionPolicy.DurationSeconds));
    }

    [Fact]
    public async Task PostgresExpeditionTimerSurvivesApplicationRestartAndCanDispatchAgain()
    {
        var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
        var schemaName = $"lostflag_expedition_http_{Guid.NewGuid():N}";
        await ExecuteSchemaSqlAsync(
            schemaConnectionString,
            $"CREATE SCHEMA \"{schemaName}\";");

        try
        {
            var scopedConnectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
            {
                SearchPath = schemaName,
                ApplicationName = schemaName
            }.ConnectionString;
            var compatibilityServerTime = "2030-05-06T12:00:00+09:00";
            var clock = new ManualTimeProvider(
                new DateTimeOffset(2030, 5, 6, 3, 0, 0, TimeSpan.Zero));
            SessionCredentials session;
            JsonObject acceptedBody;
            JsonObject finishedBody;

            using (var firstFactory = CreatePostgresFactory(
                       scopedConnectionString,
                       compatibilityServerTime,
                       clock))
            using (var client = firstFactory.CreateClient())
            {
                var protocol = new ProtocolTestClient(client);
                session = await EstablishSessionAsync(protocol, "/api");

                var accepted = await protocol.PostEncryptedAsync(
                    "/api/expedition/accept",
                    session.CryptoKey,
                    BuildNativeAcceptBody(session.UserId),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: Guid.NewGuid().ToString("N"));
                Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
                acceptedBody = protocol.DecryptResponseBody(accepted, session.CryptoKey);
                var acceptedRequest = Assert.Single(
                    acceptedBody["user_expedition_requests"]!.AsArray())!.AsObject();
                Assert.Equal("30", acceptedRequest["status"]!.GetValue<string>());
                Assert.Equal(
                    ParseProtocolTime(compatibilityServerTime),
                    ParseProtocolTime(acceptedRequest["received_time"]!.GetValue<string>()));
                Assert.Equal(
                    ParseProtocolTime(compatibilityServerTime)
                        .AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
                    ParseProtocolTime(acceptedRequest["end_time"]!.GetValue<string>()));
            }

            clock.Advance(TimeSpan.FromHours(1));
            using (var restartedFactory = CreatePostgresFactory(
                       scopedConnectionString,
                       compatibilityServerTime,
                       clock))
            using (var client = restartedFactory.CreateClient())
            {
                var protocol = new ProtocolTestClient(client);
                var listed = await protocol.PostEncryptedAsync(
                    "/api/expedition/list",
                    session.CryptoKey,
                    new JsonObject(),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);
                Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
                var listedBody = protocol.DecryptResponseBody(listed, session.CryptoKey);
                var listedRequest = Assert.Single(
                    listedBody["user_expedition_requests"]!.AsArray())!.AsObject();
                Assert.Equal("30", listedRequest["status"]!.GetValue<string>());
                Assert.Equal(
                    acceptedBody["user_expedition_requests"]![0]!["received_time"]!
                        .GetValue<string>(),
                    listedRequest["received_time"]!.GetValue<string>());
                Assert.Equal(
                    acceptedBody["user_expedition_requests"]![0]!["end_time"]!
                        .GetValue<string>(),
                    listedRequest["end_time"]!.GetValue<string>());

                clock.Advance(TimeSpan.FromHours(2));
                var expired = await protocol.PostEncryptedAsync(
                    "/api/expedition/check_expired",
                    session.CryptoKey,
                    new JsonObject(),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);
                Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
                var expiredBody = protocol.DecryptResponseBody(expired, session.CryptoKey);
                var expiredRequest = Assert.Single(
                    expiredBody["user_expedition_requests"]!.AsArray())!.AsObject();
                Assert.Equal("30", expiredRequest["status"]!.GetValue<string>());
                Assert.Equal(
                    acceptedBody["user_expedition_requests"]![0]!["end_time"]!
                        .GetValue<string>(),
                    expiredRequest["end_time"]!.GetValue<string>());

                var finish = await protocol.PostEncryptedAsync(
                    "/api/expedition/finish",
                    session.CryptoKey,
                    new JsonObject { ["auth_id"] = session.UserId },
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: Guid.NewGuid().ToString("N"));
                Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
                finishedBody = protocol.DecryptResponseBody(finish, session.CryptoKey);

                var replay = await protocol.PostEncryptedAsync(
                    "/api/expedition/finish",
                    session.CryptoKey,
                    new JsonObject { ["auth_id"] = session.UserId },
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                Assert.True(
                    JsonNode.DeepEquals(
                        finishedBody,
                        protocol.DecryptResponseBody(replay, session.CryptoKey)));
            }

            clock.Advance(TimeSpan.FromSeconds(1));
            using (var finalFactory = CreatePostgresFactory(
                       scopedConnectionString,
                       compatibilityServerTime,
                       clock))
            using (var client = finalFactory.CreateClient())
            {
                var protocol = new ProtocolTestClient(client);
                var offered = await protocol.PostEncryptedAsync(
                    "/api/expedition/list",
                    session.CryptoKey,
                    new JsonObject(),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId);
                Assert.Equal(HttpStatusCode.OK, offered.StatusCode);
                var offeredBody = protocol.DecryptResponseBody(offered, session.CryptoKey);
                Assert.Equal(
                    "20",
                    Assert.Single(offeredBody["user_expedition_requests"]!.AsArray())!
                        ["status"]!.GetValue<string>());

                var acceptedAgain = await protocol.PostEncryptedAsync(
                    "/api/expedition/accept",
                    session.CryptoKey,
                    BuildNativeAcceptBody(session.UserId),
                    session.UserId,
                    session.AccessToken,
                    session.SessionId,
                    operationId: Guid.NewGuid().ToString("N"));
                Assert.Equal(HttpStatusCode.OK, acceptedAgain.StatusCode);
                var acceptedAgainBody = protocol.DecryptResponseBody(
                    acceptedAgain,
                    session.CryptoKey);
                var requestAgain = Assert.Single(
                    acceptedAgainBody["user_expedition_requests"]!.AsArray())!.AsObject();
                Assert.Equal("30", requestAgain["status"]!.GetValue<string>());
                Assert.NotEqual(
                    acceptedBody["user_expedition_requests"]![0]!["received_time"]!
                        .GetValue<string>(),
                    requestAgain["received_time"]!.GetValue<string>());
            }
        }
        catch (NpgsqlException exception)
        {
            throw PostgresTestEnvironment.Unavailable(exception);
        }
        finally
        {
            await ExecuteSchemaSqlAsync(
                schemaConnectionString,
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;");
        }
    }

    [Fact]
    public async Task ExpeditionAcceptFallsBackToTheSavedDeckForNativeBodiesWithoutDeckInfo()
    {
        using var lifecycleFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Expedition:EnablePermanentBeforeExpeditionProjection", "true");
                builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            });
        using var client = lifecycleFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");

        var accepted = await protocol.PostEncryptedAsync(
            "/api0000/expedition/accept",
            session.CryptoKey,
            new JsonObject
            {
                ["auth_id"] = session.UserId,
                ["deck_id"] = "1",
                ["uuid"] = Guid.NewGuid().ToString("D")
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        var body = protocol.DecryptResponseBody(accepted, session.CryptoKey);
        Assert.Equal(
            new[] { "101", "201" },
            Assert.Single(body["user_expedition_decks"]!.AsArray())!["positions"]!
                .AsArray()
                .Select(position => position!["unit_id"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("accept_auto")]
    [InlineData("finish_auto")]
    public async Task DisabledExpeditionAutoRoutesReturnAControlledProtocolError(string operation)
    {
        using var disabledFactory = factory.WithWebHostBuilder(b =>
            b.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "false"));
        using var client = disabledFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            $"/api/expedition/{operation}",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "expedition_disabled",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    private static JsonObject BuildNativeAcceptBody(string userId)
    {
        var deck = ExpeditionDeckPolicyTests.Deck(1, 101);
        deck["positions"]!.AsArray().Add(new JsonObject
        {
            ["pos"] = 2, ["unit_id"] = 201, ["equipments"] = new JsonArray()
        });
        return new JsonObject
        {
            ["auth_id"] = long.Parse(userId, System.Globalization.CultureInfo.InvariantCulture),
            ["deck_id"] = 1, ["decks"] = new JsonArray(deck)
        };
    }

    private static JsonObject BuildAcceptBody(string userId, bool reorderTopLevelFields = false)
    {
        return BuildAcceptBody(userId, [101, 201], reorderTopLevelFields);
    }

    private static JsonObject BuildAcceptBody(
        string userId,
        IReadOnlyList<int> unitIds,
        bool reorderTopLevelFields = false)
    {
        var deckInfo = new JsonObject
        {
            ["user_decks"] = new JsonArray
            {
                new JsonObject
                {
                    ["deck_id"] = "1",
                    ["positions"] = new JsonArray(
                        unitIds
                            .Select(
                                (unitId, index) =>
                                    (JsonNode)new JsonObject
                                    {
                                        ["pos"] = (index + 1).ToString(
                                            System.Globalization.CultureInfo.InvariantCulture),
                                        ["unit_id"] = unitId.ToString(
                                            System.Globalization.CultureInfo.InvariantCulture)
                                    })
                            .ToArray())
                }
            }
        };
        return reorderTopLevelFields
            ? new JsonObject
            {
                ["deckInfo"] = deckInfo,
                ["deck_id"] = "1",
                ["auth_id"] = userId
            }
            : new JsonObject
            {
                ["auth_id"] = userId,
                ["deck_id"] = "1",
                ["deckInfo"] = deckInfo
            };
    }

    private static DateTimeOffset ParseProtocolTime(string value) =>
        new(
            DateTime.ParseExact(
                value[..19].Replace('T', ' '),
                ProtocolCodec.ServerTimeFormat,
                System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.FromHours(9));

    private static JsonObject AssertExpeditionTimes(
        ProtocolHttpResponse response,
        ProtocolTestClient protocol,
        string cryptoKey,
        string expectedStatus,
        DateTimeOffset expectedServerTime,
        DateTimeOffset expectedReceivedAt)
    {
        var serverTime = response.Envelope["header"]!["server_time"]!.GetValue<string>();
        var request = Assert.Single(
            protocol.DecryptResponseBody(response, cryptoKey)
                ["user_expedition_requests"]!
                .AsArray())!.AsObject();
        Assert.Equal(expectedStatus, request["status"]!.GetValue<string>());
        Assert.Equal(expectedServerTime, ParseProtocolTime(serverTime));
        Assert.Equal(expectedReceivedAt, ParseProtocolTime(request["received_time"]!.GetValue<string>()));
        var endTime = ParseProtocolTime(request["end_time"]!.GetValue<string>());
        if (expectedStatus == "20")
        {
            // ApplyResponseRequest feeds every row to GetReminededTime, including
            // the ones InitRequestInfo skips, so an undispatched offer has to read
            // as already elapsed. A future end_time here rendered the offer as a
            // running trip whose countdown restarted on every refresh.
            Assert.True(
                endTime < expectedServerTime,
                $"Before offers must expose an elapsed end_time; got {endTime:u} against server time {expectedServerTime:u}.");
        }
        else
        {
            Assert.Equal(
                expectedReceivedAt.AddSeconds(PermanentExpeditionPolicy.DurationSeconds),
                endTime);
        }

        return request;
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset current = utcNow;

        public override DateTimeOffset GetUtcNow() => current;

        public void Advance(TimeSpan elapsed) => current = current.Add(elapsed);
    }

    private WebApplicationFactory<Program> CreatePostgresFactory(
        string connectionString,
        string compatibilityServerTime,
        ManualTimeProvider clock) =>
        factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Runtime:Tier", "Diagnostic");
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Events:EnablePublishedEvents", "false");
            builder.UseSetting(
                "Expedition:EnablePermanentBeforeExpeditionProjection",
                "true");
            builder.UseSetting("Expedition:EnablePermanentExpeditionLifecycle", "true");
            builder.UseSetting("LostFlag:CompatibilityServerTime", compatibilityServerTime);
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });

    private static async Task ExecuteSchemaSqlAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var account = await EstablishAccountAsync(protocol, prefix);

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            account.CryptoKey,
            new JsonObject { ["uuid"] = account.DeviceUuid },
            account.UserId,
            account.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, account.CryptoKey);

        return new SessionCredentials(
            account.UserId,
            account.CryptoKey,
            login.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!.GetValue<string>(),
            account.DeviceUuid);
    }

    private static async Task<SessionCredentials> ReLoginAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            session.CryptoKey,
            new JsonObject { ["uuid"] = session.DeviceUuid },
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, session.CryptoKey);

        return session with
        {
            AccessToken = login.Envelope["header"]!.AsObject()["access_token"]!
                .GetValue<string>(),
            SessionId = loginBody["user_login"]!.AsObject()["session_id"]!
                .GetValue<string>()
        };
    }

    private static async Task<string> ReadProjectedAuthIdAsync(
        ProtocolTestClient protocol,
        string prefix,
        SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/expedition/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        return protocol.DecryptResponseBody(response, session.CryptoKey)
            ["user_expedition_requests"]!
            .AsArray()[0]!
            .AsObject()["auth_id"]!
            .GetValue<string>();
    }

    private static JsonObject BuildPermanentBeforeExpeditionResponse(string userId) =>
        new()
        {
            ["user_expedition_requests"] = new JsonArray
            {
                new JsonObject
                {
                    ["user_id"] = userId,
                    ["status"] = "20",
                    ["position"] = "1",
                    ["auth_id"] = userId,
                    ["event_id"] = "0",
                    ["expedition_request_id"] = "1",
                    ["deck_id"] = "0",
                    ["strength"] = "0",
                    ["order_available_time"] = "2050-01-01 09:00:00",
                    ["received_time"] = "2026-04-23 13:59:59",
                    ["reduced_time"] = "0",
                    // received_time minus ElapsedEndTimeFloorSeconds: an offer
                    // nobody dispatched has to read as elapsed, not as a trip
                    // ending three hours from whenever the client last refreshed.
                    ["end_time"] = "2026-04-23 13:58:59",
                    ["is_expired"] = "0",
                    ["mercenary"] = null
                }
            },
            ["user_expedition_decks"] = new JsonArray(),
            ["opened_event_ids"] = new JsonArray()
        };

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"expedition-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);

        return new AccountCredentials(
            authBody["user_id"]!.GetValue<string>(),
            authBody["crypto_key"]!.GetValue<string>(),
            auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>(),
            uuid);
    }

    private sealed record AccountCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string DeviceUuid);

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);
}
