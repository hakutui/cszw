using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MissionEndpointsIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HomeReadsCharacterMissionClaimsOnceForAllOwnedMissionUnits(string prefix)
    {
        var claims = new TestCharacterMissionRewardClaimStore();
        var catalog = LoadCharacterMissionCatalog(
            MissionGroup(4010101, 101,
                [CharacterMission(401010101, 1, "Unit level one", 202, 101, 1, 2201, 30000006, 1)]),
            MissionGroup(4020101, 201,
                [CharacterMission(402010101, 1, "Unit level one", 202, 201, 1, 2201, 30000006, 1),
                 CharacterMission(402010102, 2, "Battle wins two", 311, 201, 2, 2201, 30000006, 1)]),
            MissionGroup(4020201, 202,
                [CharacterMission(402020101, 1, "Unowned unit", 202, 202, 1, 2201, 30000006, 1)]));
        using var homeFactory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<CharacterMissionCatalog>();
            services.AddSingleton(catalog);
            services.RemoveAll<ICharacterMissionRewardClaimStore>();
            services.AddSingleton<ICharacterMissionRewardClaimStore>(claims);
            services.RemoveAll<IUnitBattleWinCountStore>();
            services.AddSingleton<IUnitBattleWinCountStore>(
                new FixedUnitBattleWinCountStore(new Dictionary<int, long> { [201] = 2 }));
            services.RemoveAll<IKoikoiMissionCountStore>();
            services.AddSingleton<IKoikoiMissionCountStore>(new FixedKoikoiMissionCountStore(
                new Dictionary<int, long>(), new Dictionary<int, IReadOnlySet<int>>()));
        }));
        using var client = homeFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        claims.SeedClaimedMission(userId, 201, 402010101);
        claims.SeedClaimedMission(userId + 1, 101, 401010101);
        var singleReads = claims.ListCalls;
        var batchReads = claims.BatchListCalls;

        async Task<JsonArray> ReadCharacterBadgesAsync()
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/user/home", session.CryptoKey,
                new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.CryptoKey)["notifications"]!.AsArray()
                .Single(row => row!["type"]!.ToString() == NotificationProtocolProjection.CharacterMissionType)!
                ["data"]!.AsArray();
        }

        var first = await ReadCharacterBadgesAsync();
        Assert.Equal(singleReads, claims.ListCalls);
        Assert.Equal(batchReads + 1, claims.BatchListCalls);
        Assert.Equal(userId, claims.LastBatchUserId);
        Assert.Equal(new[] { 101, 201 }, claims.LastBatchUnitIds);
        Assert.Equal(new[] { "101", "201" }, first.Select(row => row!["category"]!.ToString()));
        Assert.Equal(new[] { "1", "1" }, first.Select(row => row!["count"]!.ToString()));

        claims.SeedClaimedMission(userId, 101, 401010101);
        var refreshed = await ReadCharacterBadgesAsync();
        Assert.Equal(singleReads, claims.ListCalls);
        Assert.Equal(batchReads + 2, claims.BatchListCalls);
        Assert.Equal(new[] { "0", "1" }, refreshed.Select(row => row!["count"]!.ToString()));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RetiredCharacterBoardRoutesRejectWithoutReadingCountersOrChangingClaims(string prefix)
    {
        var claims = new TestCharacterMissionRewardClaimStore();
        var battleWins = new FixedUnitBattleWinCountStore(new Dictionary<int, long> { [201] = 3 });
        using var boardFactory = factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<CharacterMissionCatalog>();
            services.AddSingleton(CreateCharacterMissionCatalog());
            services.RemoveAll<ICharacterMissionRewardClaimStore>();
            services.AddSingleton<ICharacterMissionRewardClaimStore>(claims);
            services.RemoveAll<IUnitBattleWinCountStore>();
            services.AddSingleton<IUnitBattleWinCountStore>(battleWins);
            services.RemoveAll<IKoikoiMissionCountStore>();
            services.AddSingleton<IKoikoiMissionCountStore>(new FixedKoikoiMissionCountStore(new Dictionary<int, long>(),
                new Dictionary<int, IReadOnlySet<int>>()));
        }));
        using var client = boardFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        claims.SeedClaimedMission(long.Parse(session.UserId), 201, 402010106);
        claims.SeedReceipt(long.Parse(session.UserId), "board190", "{\"historical\":true}");
        async Task<ProtocolHttpResponse> Post(string route, JsonObject body) => await protocol.PostEncryptedAsync(
            prefix + route, session.CryptoKey, body, session.UserId, session.AccessToken, session.SessionId);
        var assets = boardFactory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var playerStore = boardFactory.Services.GetRequiredService<IPlayerStore>();
        var userId = long.Parse(session.UserId);
        var beforeAssets = JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, default));
        var beforePlayer = JsonSerializer.Serialize(await playerStore.GetByUserIdAsync(userId, default));
        foreach (var (route, code) in new[]
        {
            ("/mission/character_list", "character_board_disabled"),
            ("/mission/character_reward_gain", "character_batch_claim_disabled")
        })
        {
            var missing = await protocol.PostEncryptedAsync(prefix + route, session.CryptoKey,
                new JsonObject(), session.UserId, session.AccessToken);
            Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
            Assert.Equal("unauthorized", missing.Envelope["error"]!["code"]!.GetValue<string>());
            foreach (var body in new[] { new JsonObject(), new JsonObject { ["request_id"] = "board190" },
                         new JsonObject { ["request_id"] = "board190" } })
            {
                var rejected = await Post(route, body);
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                Assert.Equal(code, rejected.Envelope["error"]!["code"]!.GetValue<string>());
            }
        }
        Assert.Equal(0, battleWins.ReadCount);
        Assert.Equal(0, claims.ClaimCalls);
        Assert.Equal(0, claims.ListCalls);
        Assert.Equal(new[] { 402010106 }, claims.GetClaimedMissionIds(userId, 201));
        Assert.Equal("{\"historical\":true}", claims.GetReceipt(userId, "board190"));
        Assert.Equal(beforeAssets, JsonSerializer.Serialize(await assets.GetAssetsAsync(userId, default)));
        Assert.Equal(beforePlayer, JsonSerializer.Serialize(await playerStore.GetByUserIdAsync(userId, default)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionListReturnsCompleteEmptyNativeShapeWithoutMutatingThePlayer(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(2, body.Count);
        Assert.IsType<JsonArray>(body["opened_event_ids"]);

        var missions = body["missions"]!.AsObject();
        Assert.Equal(4, missions.Count);
        Assert.Empty(missions["daily_missions"]!.AsArray());
        Assert.Empty(missions["normal_missions"]!.AsArray());
        Assert.Empty(missions["campaign_missions"]!.AsArray());
        Assert.Empty(missions["event_missions"]!.AsArray());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The read-only mission list changed the persisted player snapshot.");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionListRejectsMissingOrForgedSessionsEvenWhenGlobalValidationIsRelaxed(
        string prefix)
    {
        using var looseFactory = new MissionLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var missing = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(
            "unauthorized",
            missing.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var forged = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("lostflag-mission-q101-readonly/v1")]
    [InlineData("mission-test")]
    public async Task PublishedContentReleaseWithAnotherMissionRevisionFailsClosed(
        string missionRevision)
    {
        var contentReleases = new InMemoryContentReleaseStore();
        using var releaseFactory = factory.WithWebHostBuilder(
            builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(contentReleases);
            }));
        await contentReleases.PublishContentReleaseAsync(
            $"mission-mismatch-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow,
            CancellationToken.None,
            missionRevision: missionRevision);
        using var client = releaseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var response = await protocol.PostEncryptedAsync(
            "/api/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "content_release_mission_unavailable",
            response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PublishedContentReleaseWithCurrentMissionRevisionSucceeds(
        string prefix)
    {
        var contentReleases = new InMemoryContentReleaseStore();
        using var releaseFactory = factory.WithWebHostBuilder(
            builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(contentReleases);
            }));
        await contentReleases.PublishContentReleaseAsync(
            $"mission-current-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow,
            CancellationToken.None,
            missionRevision: MissionReleaseCatalog.Revision);
        using var client = releaseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var missions = protocol.DecryptResponseBody(response, session.CryptoKey)
            ["missions"]!.AsObject();
        Assert.Empty(missions["normal_missions"]!.AsArray());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LegacyQ101MissionRevisionRemainsUsableWithoutPublishingEventMissions(
        string prefix)
    {
        var contentReleases = new InMemoryContentReleaseStore();
        using var releaseFactory = factory.WithWebHostBuilder(
            builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(contentReleases);
            }));
        await contentReleases.PublishContentReleaseAsync(
            $"mission-legacy-{Guid.NewGuid():N}",
            Guid.NewGuid().ToString("D"),
            DateTimeOffset.UtcNow,
            CancellationToken.None,
            missionRevision: MissionReleaseCatalog.Q101RewardClaimRevision);
        using var client = releaseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var list = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Empty(protocol.DecryptResponseBody(list, session.CryptoKey)
            ["missions"]!["event_missions"]!.AsArray());

        var eventClaim = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(500110112) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"legacy-event-mission-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, eventClaim.StatusCode);
        Assert.Equal(
            MissionRewardClaimPolicy.EventMissionUnavailableErrorCode,
            eventClaim.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(
        nameof(EventReleaseSnapshotStore.UnavailableEvent1ActivityRevisionScenarios),
        MemberType = typeof(EventReleaseSnapshotStore))]
    public async Task Event1MissionProjectionAndClaimRejectDirtyOrStoryOnlyActivityRevisions(
        string _,
        int[] publishedStageIds,
        int[] publishedEpisodeIds)
    {
        var contentReleases = new InMemoryContentReleaseStore();
        var eventReleases = new EventReleaseSnapshotStore();
        using var releaseFactory = factory.WithWebHostBuilder(
            builder => builder.ConfigureServices(services =>
            {
                services.RemoveAll<IContentReleaseStore>();
                services.AddSingleton<IContentReleaseStore>(contentReleases);
                services.RemoveAll<IEventReleaseStore>();
                services.AddSingleton<IEventReleaseStore>(eventReleases);
            }));
        var now = DateTimeOffset.UtcNow;
        var (revision, deployment) = EventReleaseSnapshotStore.CreateCurrentEvent1(
            releaseFactory.Services.GetRequiredService<RecoveredEventCatalog>(),
            now,
            publishedStageIds,
            publishedEpisodeIds);
        eventReleases.SetCurrent(revision, deployment);
        await contentReleases.PublishContentReleaseAsync(
            $"mission-event1-gate-{Guid.NewGuid():N}",
            revision.RevisionId.ToString("D"),
            now.AddMinutes(-10),
            CancellationToken.None,
            missionRevision: MissionReleaseCatalog.Revision);

        using var client = releaseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");

        var list = await protocol.PostEncryptedAsync(
            "/api/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        Assert.Empty(protocol.DecryptResponseBody(list, session.CryptoKey)
            ["missions"]!["event_missions"]!.AsArray());

        var claim = await protocol.PostEncryptedAsync(
            "/api/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(500110112) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"event1-gate-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, claim.StatusCode);
        Assert.Equal(
            MissionRewardClaimPolicy.EventMissionUnavailableErrorCode,
            claim.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionListAcceptsTheNativePercentEncodedEnvelope(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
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

        var response = await client.PostAsync($"{prefix}/mission/list", content);
        var envelope = JsonNode.Parse(
            await response.Content.ReadAsStringAsync())!.AsObject();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var ciphertext = envelope["body"]!.GetValue<string>();
        var body = JsonNode.Parse(
            new ProtocolCrypto(TestMessageCipher.Instance).Decrypt(ciphertext, session.CryptoKey))!.AsObject();
        var missions = body["missions"]!.AsObject();
        Assert.Equal(4, missions.Count);
        Assert.Empty(missions["daily_missions"]!.AsArray());
        Assert.Empty(missions["normal_missions"]!.AsArray());
        Assert.Empty(missions["campaign_missions"]!.AsArray());
        Assert.Empty(missions["event_missions"]!.AsArray());
    }

    [Theory]
    [InlineData(1, "2", "1", "1")]
    [InlineData(3, "2", "2", "1")]
    [InlineData(7, "2", "2", "2")]
    public void FirstStageMissionProjectionUsesNativeStatusValues(
        int missionMask,
        string victoryStatus,
        string threeSurvivorsStatus,
        string fourSurvivorsStatus)
    {
        var body = MissionFlowService.BuildListBody(
            new BattleStageProgressState(
                FirstNormalStageSettlementPolicy.StageId,
                ClearCount: 1,
                MissionMask: missionMask));

        var rows = body["missions"]!["normal_missions"]!.AsArray();
        Assert.Equal(
            new[] { "20011", "20012", "20013" },
            rows.Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.Equal(
            new[] { victoryStatus, threeSurvivorsStatus, fourSurvivorsStatus },
            rows.Select(row => row!["status"]!.GetValue<string>()));
        Assert.Equal(
            rows.Select(row => row!["status"]!.GetValue<string>() == "2" ? "1" : "0"),
            rows.Select(row => row!["progress"]!.GetValue<string>()));
        Assert.All(
            rows,
            row =>
            {
                var chunked = row!["chunked_huge_int_progress"]!.AsObject();
                Assert.Equal("0", chunked["progress_36_25"]!.GetValue<string>());
                Assert.Equal("0", chunked["progress_24_13"]!.GetValue<string>());
                Assert.Equal(
                    row["progress"]!.GetValue<string>(),
                    chunked["progress_12_1"]!.GetValue<string>());
            });
        Assert.Equal(
            new[]
            {
                FirstNormalStageSettlementPolicy.VictoryMissionId,
                FirstNormalStageSettlementPolicy.ThreeSurvivorsMissionId,
                FirstNormalStageSettlementPolicy.FourSurvivorsMissionId
            },
            MissionReleaseCatalog.MissionIds);
        Assert.True(MissionReleaseCatalog.RewardClaimEnabled);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionListProjectsCompletedFirstStageWithoutWritingPlayerState(
        string prefix)
    {
        using var projectionFactory = new MissionProjectionFactory();
        using var client = projectionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = projectionFactory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var rows = body["missions"]!["normal_missions"]!.AsArray();
        Assert.Equal(3, rows.Count);
        Assert.Equal(
            new[] { "20011", "20012", "20013" },
            rows.Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.All(
            rows,
            row =>
            {
                Assert.Equal("2", row!["status"]!.GetValue<string>());
                Assert.Equal("1", row["progress"]!.GetValue<string>());
            });

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionRewardGainRejectsIncompleteMissionWithoutChangingPlayerState(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20011) },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "mission_not_completed",
            response.Envelope["error"]!["code"]!.GetValue<string>());

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(before, after));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LegacyMissionRewardFailureCanRetryAfterBattleCompletion(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var first = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20011) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, first.StatusCode);
        Assert.Equal(
            "mission_not_completed",
            first.Envelope["error"]!["code"]!.GetValue<string>());

        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var userId = long.Parse(session.UserId);
        var now = DateTimeOffset.UtcNow;
        var started = await settlement.StartAsync(
            userId,
            session.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            $"legacy-mission-retry-start-{Guid.NewGuid():N}",
            now,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, started.Status);
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            now,
            CancellationToken.None);
        Assert.NotNull(ticket);
        var finished = await settlement.FinishAsync(
            userId,
            session.SessionId,
            ticket!.TicketId,
            $"legacy-mission-retry-finish-{Guid.NewGuid():N}",
            missionMask: 1,
            now,
            _ => "{}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, finished.Status);

        var retry = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20011) },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        var body = protocol.DecryptResponseBody(retry, session.CryptoKey);
        Assert.Equal(
            "3",
            Assert.Single(body["user_missions"]!.AsArray())!["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("too_many")]
    [InlineData("extra_property")]
    [InlineData("non_integer")]
    [InlineData("null_entry")]
    public async Task MissionRewardGainRejectsMalformedMissionLists(string kind)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var body = kind switch
        {
            "missing" => new JsonObject(),
            "duplicate" => new JsonObject
            {
                ["mission_ids"] = new JsonArray(20011, 20011)
            },
            "unknown" => new JsonObject
            {
                ["mission_ids"] = new JsonArray(999999)
            },
            "too_many" => new JsonObject
            {
                ["mission_ids"] = new JsonArray(20011, 20012, 20013, 20014)
            },
            "extra_property" => new JsonObject
            {
                ["mission_ids"] = new JsonArray(20011),
                ["source"] = "mission"
            },
            "non_integer" => new JsonObject
            {
                ["mission_ids"] = new JsonArray("not-an-id")
            },
            "null_entry" => new JsonObject
            {
                ["mission_ids"] = new JsonArray(new JsonNode?[] { null })
            },
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null)
        };

        var response = await protocol.PostEncryptedAsync(
            "/api/mission/reward_gain",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"mission-malformed-{kind}-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_mission_reward_gain_body",
            response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionRewardGainConfirmsSettledRewardExactlyOnce(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var now = DateTimeOffset.UtcNow;

        var started = await settlement.StartAsync(
            userId,
            session.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            $"mission-reward-gain-start-{Guid.NewGuid():N}",
            now,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, started.Status);
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            now,
            CancellationToken.None);
        Assert.NotNull(ticket);
        var finished = await settlement.FinishAsync(
            userId,
            session.SessionId,
            ticket!.TicketId,
            $"mission-reward-gain-finish-{Guid.NewGuid():N}",
            missionMask: 1,
            now,
            _ => "{}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, finished.Status);

        var assetsBefore = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        var ledgerBefore = await settlement.ListAssetLedgerAsync(userId, CancellationToken.None);
        var stageBefore = await settlement.GetStageProgressAsync(
            userId,
            FirstNormalStageSettlementPolicy.StageId,
            CancellationToken.None);

        var operationId = $"mission-claim-{Guid.NewGuid():N}";
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20011) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var firstBody = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(
            new[] { "rewards", "user_missions", "released_episode_ids", "user_items", "notifications", "opened_event_ids" },
            firstBody.Select(property => property.Key));
        var normalBadge = firstBody["notifications"]!.AsArray()
            .Single(row => row!["type"]!.GetValue<string>() == "10")!["data"]!.AsArray()
            .Single(row => row!["category"]!.GetValue<string>() == "2")!;
        Assert.Equal("0", normalBadge["count"]!.GetValue<string>());
        var firstReward = Assert.Single(firstBody["rewards"]!.AsArray())!.AsObject();
        Assert.Equal("10", firstReward["reward_type"]!.GetValue<string>());
        Assert.Equal("1002", firstReward["any_type"]!.GetValue<string>());
        Assert.Equal("20", firstReward["any_num"]!.GetValue<string>());
        Assert.Equal("0", firstReward["added_num"]!.GetValue<string>());
        Assert.Equal("3", Assert.Single(firstBody["user_missions"]!.AsArray())!["status"]!.GetValue<string>());
        Assert.Equal(
            JsonSerializer.Serialize(assetsBefore),
            JsonSerializer.Serialize(
                await settlement.GetAssetsAsync(userId, CancellationToken.None)));
        Assert.Equal(ledgerBefore, await settlement.ListAssetLedgerAsync(userId, CancellationToken.None));
        Assert.Equal(
            stageBefore,
            await settlement.GetStageProgressAsync(
                userId,
                FirstNormalStageSettlementPolicy.StageId,
                CancellationToken.None));

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20011) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            firstBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

        var duplicate = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20011) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"mission-claim-duplicate-{Guid.NewGuid():N}");
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(
            "mission_reward_already_claimed",
            duplicate.Envelope["error"]!["code"]!.GetValue<string>());

        var missionList = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, missionList.StatusCode);
        var missionRow = Assert.IsType<JsonObject>(Assert.Single(
            protocol.DecryptResponseBody(missionList, session.CryptoKey)
                ["missions"]!["normal_missions"]!.AsArray(),
            row => row?["mission_id"]?.GetValue<string>() == "20011"));
        Assert.Equal("3", missionRow["status"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MissionRewardGainConfirmsAllSettledMissionsInOneRequest(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var now = DateTimeOffset.UtcNow;

        var started = await settlement.StartAsync(
            userId,
            session.SessionId,
            FirstNormalStageSettlementPolicy.StageId,
            [new BattleDeckPositionSnapshot(1, 101)],
            $"mission-reward-all-start-{Guid.NewGuid():N}",
            now,
            CancellationToken.None);
        Assert.Equal(PersistentBattleTicketStartStatus.Created, started.Status);
        var ticket = await settlement.GetTicketAsync(
            userId,
            session.SessionId,
            now,
            CancellationToken.None);
        Assert.NotNull(ticket);
        var finished = await settlement.FinishAsync(
            userId,
            session.SessionId,
            ticket!.TicketId,
            $"mission-reward-all-finish-{Guid.NewGuid():N}",
            missionMask: 7,
            now,
            _ => "{}",
            CancellationToken.None);
        Assert.Equal(PersistentBattleFinishStatus.Completed, finished.Status);

        var assetsBefore = await settlement.GetAssetsAsync(userId, CancellationToken.None);
        var ledgerBefore = await settlement.ListAssetLedgerAsync(userId, CancellationToken.None);
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject { ["mission_ids"] = new JsonArray(20013, 20011, 20012) },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: $"mission-claim-all-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(
            new[] { "20011", "20012", "20013" },
            body["user_missions"]!.AsArray()
                .Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.All(
            body["user_missions"]!.AsArray(),
            row => Assert.Equal("3", row!["status"]!.GetValue<string>()));
        Assert.Equal(3, body["rewards"]!.AsArray().Count);
        Assert.All(
            body["rewards"]!.AsArray(),
            reward => Assert.Equal("0", reward!["added_num"]!.GetValue<string>()));
        Assert.Equal(
            JsonSerializer.Serialize(assetsBefore),
            JsonSerializer.Serialize(
                await settlement.GetAssetsAsync(userId, CancellationToken.None)));
        Assert.Equal(ledgerBefore, await settlement.ListAssetLedgerAsync(userId, CancellationToken.None));

        var missionList = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        var rows = protocol.DecryptResponseBody(missionList, session.CryptoKey)
            ["missions"]!["normal_missions"]!.AsArray();
        Assert.Equal(3, rows.Count);
        Assert.All(rows, row => Assert.Equal("3", row!["status"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListReturnsAReadOnlyProjectionForOwnedCharacters(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var store = factory.Services.GetRequiredService<IPlayerStore>();
        var before = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(2, body.Count);
        Assert.IsType<JsonArray>(body["opened_event_ids"]);
        Assert.IsType<JsonArray>(body["missions"]);

        var after = JsonSerializer.SerializeToNode(
            await store.GetByUserIdAsync(
                long.Parse(session.UserId),
                CancellationToken.None));
        Assert.True(
            JsonNode.DeepEquals(before, after),
            "The read-only unit mission list changed the persisted player snapshot.");
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListRejectsCharactersThePlayerDoesNotOwn(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 999999 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "unit_not_available",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListRejectsMissingOrForgedSessionsEvenWhenGlobalValidationIsRelaxed(
        string prefix)
    {
        using var looseFactory = new MissionLooseSessionFactory();
        using var client = looseFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var body = new JsonObject { ["unit_id"] = 201 };

        var missing = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal(
            "unauthorized",
            missing.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var forged = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            $"{session.SessionId}-forged");
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);
        Assert.Equal(
            "unauthorized",
            forged.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListRejectsMalformedBodies(string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = "invalid" },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_unit_mission_list_body",
            response.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    // The live client sends object{user_id|uuid|unit_id} when a character row's
    // mission page opens. The contract catalog's `characterId` is the native
    // helper's C# parameter, not the serialized key, and reading `character_id`
    // rejected every real request. These two cases pin the captured wire name so
    // the helper signature cannot quietly become the contract again.
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListReadsTheCapturedUnitIdKeyAndNotTheHelperParameterName(
        string prefix)
    {
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var captured = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, captured.StatusCode);
        Assert.IsType<JsonArray>(
            protocol.DecryptResponseBody(captured, session.CryptoKey)["missions"]);

        var helperParameterName = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["character_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.BadRequest, helperParameterName.StatusCode);
        Assert.Equal(
            "invalid_unit_mission_list_body",
            helperParameterName.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListAndRewardGainUseCatalogProgressAndClaimState(
        string prefix)
    {
        var claimStore = new TestMissionRewardClaimStore();
        var characterClaimStore = new TestCharacterMissionRewardClaimStore();
        using var missionFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CharacterMissionCatalog>();
                services.AddSingleton(CreateCharacterMissionCatalog());
                services.RemoveAll<IUnitBattleWinCountStore>();
                services.AddSingleton<IUnitBattleWinCountStore>(
                    new FixedUnitBattleWinCountStore(new Dictionary<int, long>
                    {
                        [201] = 3
                    }));
                services.RemoveAll<IKoikoiMissionCountStore>();
                services.AddSingleton<IKoikoiMissionCountStore>(
                    new FixedKoikoiMissionCountStore(
                        new Dictionary<int, long> { [201] = 2 },
                        new Dictionary<int, IReadOnlySet<int>>
                        {
                            [201] = new HashSet<int> { 42 }
                        }));
                services.RemoveAll<IMissionRewardClaimStore>();
                services.AddSingleton<IMissionRewardClaimStore>(claimStore);
                services.RemoveAll<ICharacterMissionRewardClaimStore>();
                services.AddSingleton<ICharacterMissionRewardClaimStore>(characterClaimStore);
            }));
        using var client = missionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);

        var listed = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var initialRows = protocol.DecryptResponseBody(listed, session.CryptoKey)["missions"]!
            .AsArray();
        Assert.Equal(6, initialRows.Count);
        Assert.Equal(
            new[] { "2", "2", "2", "2", "1", "2" },
            initialRows.Select(row => row!["status"]!.GetValue<string>()));
        Assert.Equal(
            new[] { "1", "3", "2", "1", "3", "1" },
            initialRows.Select(row => row!["progress"]!.GetValue<string>()));
        Assert.Equal(
            "402010101",
            initialRows[0]!["mission_id"]!.GetValue<string>());
        Assert.Equal(
            "3",
            initialRows[1]!["chunked_huge_int_progress"]!["progress_12_1"]!
                .GetValue<string>());

        var firstClaim = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject
            {
                ["mission_ids"] = new JsonArray(
                    JsonValue.Create(402010101),
                    JsonValue.Create(402010102),
                    JsonValue.Create(402010103))
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);

        Assert.Equal(HttpStatusCode.OK, firstClaim.StatusCode);
        var firstClaimBody = protocol.DecryptResponseBody(firstClaim, session.CryptoKey);
        Assert.Equal(
            new[] { "2201", "1002", "6000" },
            firstClaimBody["rewards"]!.AsArray()
                .Select(reward => reward!["reward_type"]!.GetValue<string>()));
        Assert.All(firstClaimBody["rewards"]!.AsArray(), reward =>
        {
            Assert.NotNull(reward!["any_type"]);
            Assert.NotNull(reward["any_id"]);
            Assert.NotNull(reward["any_num"]);
        });

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject
            {
                ["mission_ids"] = new JsonArray(
                    JsonValue.Create(402010101),
                    JsonValue.Create(402010102),
                    JsonValue.Create(402010103))
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            firstClaimBody,
            protocol.DecryptResponseBody(replay, session.CryptoKey)));

        var fourthReward = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject
            {
                ["mission_ids"] = new JsonArray(JsonValue.Create(402010106))
            },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, fourthReward.StatusCode);
        Assert.Equal(
            "2201",
            Assert.Single(protocol.DecryptResponseBody(fourthReward, session.CryptoKey)["rewards"]!
                .AsArray())!["reward_type"]!.GetValue<string>());

        var afterClaims = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, afterClaims.StatusCode);
        Assert.Equal(
            new[] { "3", "3", "3", "2", "1", "3" },
            protocol.DecryptResponseBody(afterClaims, session.CryptoKey)["missions"]!
                .AsArray()
                .Select(row => row!["status"]!.GetValue<string>()));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task CharacterClaimAllPaysOnlyNewlyClaimableMissionsAndReplays(
        string prefix)
    {
        var claimStore = new TestCharacterMissionRewardClaimStore();
        var battleWins = new MutableUnitBattleWinCountStore();
        using var missionFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CharacterMissionCatalog>();
                services.AddSingleton(CreateClaimAllCharacterMissionCatalog());
                services.RemoveAll<IUnitBattleWinCountStore>();
                services.AddSingleton<IUnitBattleWinCountStore>(battleWins);
                services.RemoveAll<IKoikoiMissionCountStore>();
                services.AddSingleton<IKoikoiMissionCountStore>(
                    new FixedKoikoiMissionCountStore(
                        new Dictionary<int, long>(),
                        new Dictionary<int, IReadOnlySet<int>>()));
                services.RemoveAll<ICharacterMissionRewardClaimStore>();
                services.AddSingleton<ICharacterMissionRewardClaimStore>(claimStore);
            }));

        using var client = missionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        var orderedIds = Enumerable.Range(1, 61)
            .Select(index => index <= 30
                ? 400201100 + index
                : 400201200 + index - 30)
            .ToArray();
        claimStore.SeedClaimedMission(userId, 201, orderedIds[0]);
        battleWins.Count = 3;
        var requestIds = orderedIds.Reverse().ToArray();

        var firstClaim = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(requestIds),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, firstClaim.StatusCode);
        var firstBody = protocol.DecryptResponseBody(firstClaim, session.CryptoKey);
        Assert.Equal(
            orderedIds.Skip(1).Take(2).Select(id => id.ToString()),
            firstBody["user_missions"]!.AsArray()
                .Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.Equal(2, firstBody["rewards"]!.AsArray().Count);
        Assert.Equal(3, claimStore.GetClaimedMissionIds(userId, 201).Count);

        var replay = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(requestIds),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            firstBody,
            protocol.DecryptResponseBody(replay, session.CryptoKey)));
        Assert.Equal(3, claimStore.GetClaimedMissionIds(userId, 201).Count);

        battleWins.Count = 5;
        var newlyAchieved = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(requestIds),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, newlyAchieved.StatusCode);
        var newBody = protocol.DecryptResponseBody(newlyAchieved, session.CryptoKey);
        Assert.Equal(
            orderedIds.Skip(3).Take(2).Select(id => id.ToString()),
            newBody["user_missions"]!.AsArray()
                .Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.Equal(2, newBody["rewards"]!.AsArray().Count);
        Assert.Equal(5, claimStore.GetClaimedMissionIds(userId, 201).Count);

        var alreadyClaimed = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(orderedIds.Take(5)),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, alreadyClaimed.StatusCode);
        Assert.Equal(
            MissionRewardClaimPolicy.AlreadyClaimedErrorCode,
            alreadyClaimed.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var notCompleted = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(orderedIds.Skip(9).Take(3)),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, notCompleted.StatusCode);
        Assert.Equal(
            MissionRewardClaimPolicy.MissionNotCompletedErrorCode,
            notCompleted.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var crossUnit = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(new[] { orderedIds[0], 400202101 }),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, crossUnit.StatusCode);
        Assert.Equal(
            "invalid_mission_reward_gain_body",
            crossUnit.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());

        var overLimit = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(orderedIds.Append(400202101)),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, overLimit.StatusCode);
        Assert.Equal(
            "invalid_mission_reward_gain_body",
            overLimit.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("catalog")]
    [InlineData("unit_battle_count")]
    [InlineData("koikoi_count")]
    [InlineData("character_claim_store")]
    public async Task MissingCharacterMissionDependencyReturnsEmptyListAndUnavailableClaim(
        string missingDependency)
    {
        var claimStore = new TestCharacterMissionRewardClaimStore();
        using var missionFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CharacterMissionCatalog>();
                services.AddSingleton(CreateCharacterMissionCatalog());
                services.RemoveAll<IUnitBattleWinCountStore>();
                services.AddSingleton<IUnitBattleWinCountStore>(
                    new FixedUnitBattleWinCountStore(new Dictionary<int, long> { [201] = 3 }));
                services.RemoveAll<IKoikoiMissionCountStore>();
                services.AddSingleton<IKoikoiMissionCountStore>(
                    new FixedKoikoiMissionCountStore(
                        new Dictionary<int, long> { [201] = 2 },
                        new Dictionary<int, IReadOnlySet<int>>()));
                services.RemoveAll<ICharacterMissionRewardClaimStore>();
                services.AddSingleton<ICharacterMissionRewardClaimStore>(claimStore);

                switch (missingDependency)
                {
                    case "catalog":
                        services.RemoveAll<CharacterMissionCatalog>();
                        break;
                    case "unit_battle_count":
                        services.RemoveAll<IUnitBattleWinCountStore>();
                        break;
                    case "koikoi_count":
                        services.RemoveAll<IKoikoiMissionCountStore>();
                        break;
                    case "character_claim_store":
                        services.RemoveAll<ICharacterMissionRewardClaimStore>();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException(nameof(missingDependency));
                }
            }));

        using var client = missionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var listed = await protocol.PostEncryptedAsync(
            "/api/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        Assert.Empty(protocol.DecryptResponseBody(listed, session.CryptoKey)["missions"]!.AsArray());

        var missionId = missingDependency == "catalog"
            ? CharacterMissionCatalog.Load().Groups.SelectMany(group => group.Missions).First().MissionId
            : 402010101;
        var claim = await protocol.PostEncryptedAsync(
            "/api/mission/reward_gain",
            session.CryptoKey,
            CharacterMissionRequest(new[] { missionId }),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, claim.StatusCode);
        Assert.Equal(
            MissionRewardClaimPolicy.RewardUnavailableErrorCode,
            claim.Envelope["error"]!.AsObject()["code"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task UnitMissionListUsesSpecialKoikoiConditionsAndScopedSkillRows(
        string prefix)
    {
        var claimStore = new TestCharacterMissionRewardClaimStore();
        var skills = new FixedPlayerUnitSkillReader(
        [
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.ActiveSlot, 400020101, 4),
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.BasePassiveSlot, 100020101, 2),
            new PlayerUnitSkillRecord(202, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.ActiveSlot, 400020201, 99)
        ]);
        using var missionFactory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<CharacterMissionCatalog>();
                services.AddSingleton(CreateSkillProgressCharacterMissionCatalog());
                services.RemoveAll<IUnitBattleWinCountStore>();
                services.AddSingleton<IUnitBattleWinCountStore>(
                    new FixedUnitBattleWinCountStore(new Dictionary<int, long>()));
                services.RemoveAll<IKoikoiMissionCountStore>();
                services.AddSingleton<IKoikoiMissionCountStore>(
                    new FixedKoikoiMissionCountStore(
                        new Dictionary<int, long>(),
                        new Dictionary<int, IReadOnlySet<int>>
                        {
                            [201] = new HashSet<int> { 42 }
                        },
                        new Dictionary<int, long> { [201] = 90 }));
                services.RemoveAll<ICharacterMissionRewardClaimStore>();
                services.AddSingleton<ICharacterMissionRewardClaimStore>(claimStore);
                services.RemoveAll<IPlayerUnitSkillReader>();
                services.AddSingleton<IPlayerUnitSkillReader>(skills);
            }));

        using var client = missionFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var listed = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/unit_mission_list",
            session.CryptoKey,
            new JsonObject { ["unit_id"] = 201 },
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, listed.StatusCode);
        var rows = protocol.DecryptResponseBody(listed, session.CryptoKey)["missions"]!.AsArray();
        Assert.Equal(
            new[] { "1", "1", "4", "2", "0" },
            rows.Select(row => row!["progress"]!.GetValue<string>()));
        Assert.Equal(
            new[] { "2", "2", "2", "2", "1" },
            rows.Select(row => row!["status"]!.GetValue<string>()));
    }

    private static CharacterMissionCatalog CreateClaimAllCharacterMissionCatalog()
    {
        var firstGroupMissions = Enumerable.Range(1, 30)
            .Select(sortNo => CharacterMission(
                400201100 + sortNo,
                sortNo,
                $"Battle wins {sortNo}",
                311,
                201,
                sortNo,
                2201,
                30000006,
                1))
            .ToArray();
        var secondGroupMissions = Enumerable.Range(31, 31)
            .Select(sortNo => CharacterMission(
                400201200 + sortNo - 30,
                sortNo,
                $"Battle wins {sortNo}",
                311,
                201,
                sortNo,
                2201,
                30000006,
                1))
            .ToArray();
        var otherUnitMission = CharacterMission(
            400202101, 1, "Other unit battle win", 311, 202, 1, 2201, 30000006, 1);

        return LoadCharacterMissionCatalog(
            MissionGroup(4002011, 201, firstGroupMissions),
            MissionGroup(4002012, 201, secondGroupMissions),
            MissionGroup(4002021, 202, [otherUnitMission]));
    }

    private static CharacterMissionCatalog CreateSkillProgressCharacterMissionCatalog()
    {
        var missions = new JsonObject[]
        {
            CharacterMission(402010101, 1, "Koikoi yaku 42", 1204, 999, 1,
                2201, 30000006, 1, subConditionType: 5, subCondition: "42"),
            CharacterMission(402010102, 2, "Koikoi ninety points", 1202, 201, 1,
                2201, 30000006, 1, subConditionType: 4, subCondition: "90"),
            CharacterMission(402010103, 3, "Active skill level", 205, 201, 3,
                2201, 30000006, 1),
            CharacterMission(402010104, 4, "Base passive level", 206, 201, 2,
                2201, 30000006, 1),
            CharacterMission(402010105, 5, "Rank passive level", 207, 201, 1,
                2201, 30000006, 1)
        };

        return LoadCharacterMissionCatalog(MissionGroup(4020101, 201, missions));
    }

    private static CharacterMissionCatalog LoadCharacterMissionCatalog(
        params JsonObject[] groups) =>
        CharacterMissionCatalog.LoadJson(new JsonObject
        {
            ["revision"] = CharacterMissionCatalog.Revision,
            ["sourcePackageMetadata"] = new JsonObject { ["fixture"] = "mission-flow" },
            ["groups"] = new JsonArray(groups.Cast<JsonNode?>().ToArray())
        }.ToJsonString());

    private static JsonObject MissionGroup(
        int groupId,
        int unitId,
        IReadOnlyList<JsonObject> missions) =>
        new()
        {
            ["groupId"] = groupId,
            ["unitId"] = unitId,
            ["priority"] = 0,
            ["resetType"] = 0,
            ["missions"] = new JsonArray(missions.Cast<JsonNode?>().ToArray())
        };

    private static JsonObject CharacterMissionRequest(IEnumerable<int> missionIds)
    {
        var ids = new JsonArray();
        foreach (var missionId in missionIds)
        {
            ids.Add(missionId);
        }

        return new JsonObject { ["mission_ids"] = ids };
    }

    private static CharacterMissionCatalog CreateCharacterMissionCatalog()
    {
        var group = new JsonObject
        {
            ["groupId"] = 4020101,
            ["unitId"] = 201,
            ["priority"] = 0,
            ["resetType"] = 0,
            ["missions"] = new JsonArray(
                CharacterMission(402010101, 1, "Unit level one", 202, 201, 1, 2201, 30000006, 1),
                CharacterMission(402010102, 2, "Battle wins two", 311, 201, 2, 1002, 0, 10),
                CharacterMission(402010103, 3, "Koi-koi wins two", 1202, 201, 2, 6000, 0, 5),
                CharacterMission(402010104, 4, "Koi-koi yaku 42", 1204, 999, 1, 2201, 30000006, 1,
                    subConditionType: 5, subCondition: "42"),
                CharacterMission(402010105, 5, "Battle wins five", 311, 201, 5, 2201, 30000006, 1),
                CharacterMission(402010106, 6, "Second item reward", 202, 201, 1, 2201, 30000006, 1))
        };
        return CharacterMissionCatalog.LoadJson(new JsonObject
        {
            ["revision"] = CharacterMissionCatalog.Revision,
            ["sourcePackageMetadata"] = new JsonObject { ["fixture"] = "mission-flow" },
            ["groups"] = new JsonArray(group)
        }.ToJsonString());
    }

    private static JsonObject CharacterMission(
        int missionId,
        int sortNo,
        string description,
        int conditionType,
        int conditionId,
        long conditionValue,
        int rewardType,
        long rewardId,
        long rewardNum,
        int subConditionType = 0,
        string subCondition = "") =>
        new()
        {
            ["missionId"] = missionId,
            ["sortNo"] = sortNo,
            ["description"] = description,
            ["conditionType"] = conditionType,
            ["conditionId"] = conditionId,
            ["subConditionType"] = subConditionType,
            ["subCondition"] = subCondition,
            ["conditionValue"] = conditionValue,
            ["rewardType"] = rewardType,
            ["rewardId"] = rewardId,
            ["rewardNum"] = rewardNum,
            ["unlockConditionType"] = 0,
            ["unlockConditionId"] = 0,
            ["unlockConditionValue"] = 0
        };

    private sealed class FixedUnitBattleWinCountStore(
        IReadOnlyDictionary<int, long> counts) : IUnitBattleWinCountStore
    {
        public int ReadCount { get; private set; }

        public Task<IReadOnlyDictionary<int, long>> GetAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ReadCount++;
            return Task.FromResult(counts);
        }
    }

    private sealed class FixedKoikoiMissionCountStore(
        IReadOnlyDictionary<int, long> winCounts,
        IReadOnlyDictionary<int, IReadOnlySet<int>> yaku,
        IReadOnlyDictionary<int, long>? bestWinningPoints = null) : IKoikoiMissionCountStore
    {
        public Task<IReadOnlyDictionary<int, long>> GetBestWinningPointsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(bestWinningPoints ?? new Dictionary<int, long>());
        }

        public Task<IReadOnlyDictionary<int, long>> GetWinCountsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(winCounts);
        }

        public Task<IReadOnlyDictionary<int, IReadOnlySet<int>>> GetYakuAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(yaku);
        }
    }

    private sealed class MutableUnitBattleWinCountStore : IUnitBattleWinCountStore
    {
        public long Count { get; set; }

        public Task<IReadOnlyDictionary<int, long>> GetAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyDictionary<int, long>>(
                new Dictionary<int, long> { [201] = Count });
        }
    }

    private sealed class FixedPlayerUnitSkillReader(
        IReadOnlyList<PlayerUnitSkillRecord> skills) : IPlayerUnitSkillReader
    {
        public Task<IReadOnlyList<PlayerUnitSkillRecord>> GetUnitSkillsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(skills);
        }
    }

    private sealed class TestCharacterMissionRewardClaimStore : ICharacterMissionRewardClaimStore
    {
        public int ClaimCalls { get; private set; }
        public int ListCalls { get; private set; }

        private sealed record StoredClaim(string RequestFingerprint, string ResponseJson);

        private readonly object gate = new();
        private readonly Dictionary<(long UserId, int MissionId), int> claimedMissionUnits = [];
        private readonly Dictionary<(long UserId, string OperationId), StoredClaim> operations = [];

        public void SeedReceipt(long userId, string operationId, string responseJson) =>
            operations[(userId, operationId)] = new StoredClaim("character-board-v1", responseJson);

        public string GetReceipt(long userId, string operationId) => operations[(userId, operationId)].ResponseJson;

        public void SeedClaimedMission(long userId, int unitId, int missionId)
        {
            lock (gate)
            {
                claimedMissionUnits[(userId, missionId)] = unitId;
            }
        }

        public IReadOnlySet<int> GetClaimedMissionIds(long userId, int unitId)
        {
            lock (gate)
            {
                return claimedMissionUnits
                    .Where(entry => entry.Key.UserId == userId && entry.Value == unitId)
                    .Select(entry => entry.Key.MissionId)
                    .ToHashSet();
            }
        }

        public Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(
            long userId,
            int unitId,
            CancellationToken cancellationToken)
        {
            ListCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(GetClaimedMissionIds(userId, unitId));
        }

        public int BatchListCalls { get; private set; }
        public long LastBatchUserId { get; private set; }
        public IReadOnlyList<int> LastBatchUnitIds { get; private set; } = [];

        public Task<IReadOnlyDictionary<int, IReadOnlySet<int>>> ListClaimedMissionIdsByUnitAsync(
            long userId, IReadOnlyCollection<int> unitIds, CancellationToken cancellationToken)
        {
            BatchListCalls++;
            LastBatchUserId = userId;
            LastBatchUnitIds = unitIds.ToArray();
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyDictionary<int, IReadOnlySet<int>> result = unitIds.Distinct()
                .ToDictionary(unitId => unitId, unitId => GetClaimedMissionIds(userId, unitId));
            return Task.FromResult(result);
        }

        public Task<CharacterMissionClaimResult> ClaimAsync(
            CharacterMissionClaimCommand command,
            Func<IReadOnlyList<CharacterMissionClaimCandidate>, PlayerAssetBalances, string> responseFactory,
            CancellationToken cancellationToken)
        {
            ClaimCalls++;
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(responseFactory);
            lock (gate)
            {
                var operationKey = (command.UserId, command.OperationId);
                if (operations.TryGetValue(operationKey, out var previous))
                {
                    return Task.FromResult(string.Equals(
                            previous.RequestFingerprint,
                            command.RequestFingerprint,
                            StringComparison.Ordinal)
                        ? new CharacterMissionClaimResult(
                            CharacterMissionClaimStatus.Replayed,
                            previous.ResponseJson,
                            null)
                        : new CharacterMissionClaimResult(
                            CharacterMissionClaimStatus.Conflict,
                            null,
                            null));
                }

                var payable = command.Candidates
                    .Where(candidate => candidate.IsAchieved &&
                        !claimedMissionUnits.ContainsKey((command.UserId, candidate.MissionId)))
                    .ToArray();
                if (payable.Length == 0)
                {
                    var errorCode = command.Candidates.Any(candidate => candidate.IsAchieved)
                        ? MissionRewardClaimPolicy.AlreadyClaimedErrorCode
                        : MissionRewardClaimPolicy.MissionNotCompletedErrorCode;
                    return Task.FromResult(new CharacterMissionClaimResult(
                        CharacterMissionClaimStatus.Failed,
                        null,
                        errorCode));
                }

                if (payable.Any(candidate => candidate.Grants.Count == 0))
                {
                    return Task.FromResult(new CharacterMissionClaimResult(
                        CharacterMissionClaimStatus.Failed,
                        null,
                        MissionRewardClaimPolicy.RewardUnavailableErrorCode));
                }

                var responseJson = responseFactory(payable, PlayerAssetBalances.Empty);
                foreach (var candidate in payable)
                {
                    claimedMissionUnits[(command.UserId, candidate.MissionId)] = candidate.UnitId > 0 ? candidate.UnitId : command.UnitId;
                }

                operations.Add(operationKey, new StoredClaim(
                    command.RequestFingerprint,
                    responseJson));
                return Task.FromResult(new CharacterMissionClaimResult(
                    CharacterMissionClaimStatus.Completed,
                    responseJson,
                    null));
            }
        }
    }

    private sealed class TestMissionRewardClaimStore : IMissionRewardClaimStore
    {
        private sealed record StoredClaim(string RequestFingerprint, string ResponseJson);

        private readonly object gate = new();
        private readonly HashSet<int> claimedMissionIds = [];
        private readonly Dictionary<(long UserId, string OperationId), StoredClaim> operations = [];

        public string ProviderName => "TestCharacterMission";

        public Task InitializeAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        }

        public Task<IReadOnlySet<int>> ListClaimedMissionIdsAsync(
            long userId,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (gate)
            {
                return Task.FromResult<IReadOnlySet<int>>(claimedMissionIds.ToHashSet());
            }
        }

        public Task<MissionRewardClaimResult> ClaimAsync(
            MissionRewardClaimCommand command,
            Func<IReadOnlyList<int>, long, PlayerAssetBalances, string> responseFactory,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ArgumentNullException.ThrowIfNull(responseFactory);
            lock (gate)
            {
                var key = (command.UserId, command.OperationId);
                if (operations.TryGetValue(key, out var previous))
                {
                    var sameRequest = string.Equals(
                        previous.RequestFingerprint,
                        command.RequestFingerprint,
                        StringComparison.Ordinal);
                    return Task.FromResult(sameRequest
                        ? new MissionRewardClaimResult(
                            MissionRewardClaimStatus.Replayed,
                            previous.ResponseJson,
                            null)
                        : new MissionRewardClaimResult(
                            MissionRewardClaimStatus.Conflict,
                            null,
                            null));
                }

                if (command.MissionIds.Any(claimedMissionIds.Contains))
                {
                    return Task.FromResult(new MissionRewardClaimResult(
                        MissionRewardClaimStatus.Failed,
                        "{}",
                        MissionRewardClaimPolicy.AlreadyClaimedErrorCode));
                }

                var responseJson = responseFactory(command.MissionIds, 1, PlayerAssetBalances.Empty);
                foreach (var missionId in command.MissionIds)
                {
                    claimedMissionIds.Add(missionId);
                }

                operations.Add(key, new StoredClaim(command.RequestFingerprint, responseJson));
                return Task.FromResult(new MissionRewardClaimResult(
                    MissionRewardClaimStatus.Completed,
                    responseJson,
                    null));
            }
        }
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
            login.Envelope["header"]!.AsObject()["access_token"]!
                .GetValue<string>(),
            loginBody["user_login"]!.AsObject()["session_id"]!
                .GetValue<string>());
    }

    private static async Task<AccountCredentials> EstablishAccountAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"mission-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);

        return new AccountCredentials(
            authBody["user_id"]!.GetValue<string>(),
            authBody["crypto_key"]!.GetValue<string>(),
            auth.Envelope["header"]!.AsObject()["access_token"]!
                .GetValue<string>(),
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
        string SessionId);
}

public sealed class MissionLooseSessionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);
        builder.UseSetting("Runtime:Tier", "Diagnostic");
        builder.UseSetting("LostFlag:RequireSessionId", "false");

    }
}

public sealed class MissionProjectionFactory : WebApplicationFactory<Program>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        TestMessageCipher.Register(builder);

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<IStageMissionProgressReader>();
            services.AddSingleton<IStageMissionProgressReader>(
                new CompletedFirstStageProgressReader());
        });
    }
}

public sealed class CompletedFirstStageProgressReader : IStageMissionProgressReader
{
    public Task<BattleStageProgressState?> GetStageProgressAsync(
        long userId,
        int stageId,
        CancellationToken cancellationToken)
    {
        return Task.FromResult<BattleStageProgressState?>(
            stageId == FirstNormalStageSettlementPolicy.StageId
                ? new BattleStageProgressState(stageId, ClearCount: 1, MissionMask: 7)
                : null);
    }
}

internal sealed class EventReleaseSnapshotStore : IEventReleaseStore
{
    private EventReleaseRevision? revision;
    private EventReleaseDeployment? deployment;

    public string ProviderName => "TestSnapshot";

    public static IEnumerable<object[]> UnavailableEvent1ActivityRevisionScenarios
    {
        get
        {
            yield return
            [
                "legacy-dirty-stage-set",
                new[] { 5001101, 5001102, 5001103, 5001104, 5001105, 5001106 },
                new[] { 30010001 }
            ];
            yield return ["story-only", Array.Empty<int>(), new[] { 30010001 }];
        }
    }

    public void SetCurrent(
        EventReleaseRevision currentRevision,
        EventReleaseDeployment currentDeployment)
    {
        revision = currentRevision;
        deployment = currentDeployment;
    }

    public static (EventReleaseRevision Revision, EventReleaseDeployment Deployment)
        CreateCurrentEvent1(
            RecoveredEventCatalog catalog,
            DateTimeOffset now,
            IReadOnlyCollection<int> publishedStageIds,
            IReadOnlyCollection<int> publishedEpisodeIds)
    {
        var group = catalog.Groups.Single(candidate =>
            candidate.EventGroupId == Event1PointMissionCatalog.EventGroupId);
        var currentRevision = EventReleasePolicy.Snapshot(
            group,
            EventUnlockPolicy.Prerequisites,
            now.AddMinutes(-3),
            publishedStageIds: publishedStageIds,
            publishedExhibitionStageIds: [],
            publishedEpisodeIds: publishedEpisodeIds) with
        {
            ContentState = EventContentState.Published,
            ResourceEvidence = new EventReleaseEvidence(
                "event-release/test/resources",
                now.AddMinutes(-2)),
            ProtocolEvidence = new EventReleaseEvidence(
                "event-release/test/protocol",
                now.AddMinutes(-1))
        };
        return (
            currentRevision,
            new EventReleaseDeployment(
                Guid.NewGuid(),
                currentRevision.RevisionId,
                currentRevision.EventGroupId,
                now.AddMinutes(-1),
                now.AddHours(1),
                now.AddMinutes(-1),
                null,
                null));
    }

    public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task<EventReleaseRevision> CreateDraftRevisionAsync(
        int eventGroupId,
        DateTimeOffset createdAtUtc,
        CancellationToken cancellationToken,
        EventUnlockPolicy unlockPolicy = EventUnlockPolicy.Prerequisites,
        IReadOnlyCollection<int>? publishedStageIds = null,
        IReadOnlyCollection<int>? publishedExhibitionStageIds = null,
        IReadOnlyCollection<int>? publishedEpisodeIds = null) =>
        throw new NotSupportedException();

    public Task<EventReleaseRevision?> GetRevisionAsync(
        Guid revisionId,
        CancellationToken cancellationToken) =>
        Task.FromResult(
            revision is { RevisionId: var currentRevisionId } && currentRevisionId == revisionId
                ? revision
                : null);

    public Task<EventReleaseRevision> AdvanceRevisionAsync(
        Guid revisionId,
        EventContentState targetState,
        CancellationToken cancellationToken,
        EventReleaseEvidence? resourceEvidence = null,
        EventReleaseEvidence? protocolEvidence = null) =>
        throw new NotSupportedException();

    public Task<EventReleaseDeployment> PublishAsync(
        Guid revisionId,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EventReleaseDeployment> RetireAsync(
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EventReleaseDeployment> RetireAndRecordPreparationRecoveryAsync(
        string releaseId,
        Guid deploymentId,
        DateTimeOffset retiredAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EventReleaseDeployment?> RecoverPreparationDeploymentAsync(
        string releaseId,
        Guid revisionId,
        DateTimeOffset configuredStartsAtUtc,
        DateTimeOffset configuredEndsAtUtc,
        DateTimeOffset recoveredAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EventReleaseDeployment> RollbackAsync(
        Guid revisionId,
        DateTimeOffset startsAtUtc,
        DateTimeOffset endsAtUtc,
        DateTimeOffset publishedAtUtc,
        CancellationToken cancellationToken) =>
        throw new NotSupportedException();

    public Task<EventReleaseDeployment?> GetCurrentAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken) =>
        Task.FromResult(
            deployment is { } currentDeployment && currentDeployment.IsCurrentAt(nowUtc)
                ? deployment
                : null);

    public Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<EventReleaseRevision>>(
            revision is null ? [] : [revision]);

    public Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
        CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<EventReleaseDeployment>>(
            deployment is null ? [] : [deployment]);
}
