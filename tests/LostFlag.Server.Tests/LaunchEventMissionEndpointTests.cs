using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class LaunchEventMissionEndpointTests
{
    public static IEnumerable<object[]> PrefixAndGroupCases =>
        new[] { "/api", "/api0000" }
            .SelectMany(prefix => new[] { 1, 2, 3, 4, 5 }
                .Select(eventGroupId => new object[] { prefix, eventGroupId }));

    [Theory]
    [MemberData(nameof(PrefixAndGroupCases))]
    public async Task PublishedLaunchGroupUsesEncryptedMissionListAndIdempotentPostgresClaimAcrossRebuild(
        string prefix,
        int eventGroupId)
    {
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            Path.Combine(ServerContentRoot, "Content"));
        var group = Assert.Single(
            closure.Groups,
            candidate => candidate.EventGroupId == eventGroupId);
        var releases = new InMemoryContentReleaseStore();

        await using var scope = await EventStageBattlePostgresIntegrationTests
            .PostgresEventStageBattleScope.CreateAsync();

        PostgresNormalShopEndpointIntegrationTests.SessionCredentials session;
        long userId;
        int missionId;

        using (var factory = CreateLaunchFactory(scope, releases, group))
        {
            var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var deployment = await PublishEventAsync(
                factory.Services.GetRequiredService<IEventReleaseStore>(),
                scope.ConnectionString,
                group.EventGroupId,
                group.Stages.Select(stage => stage.StageId).ToArray(),
                now);

            await releases.PublishContentReleaseAsync(
                $"launch-mission-{eventGroupId}-{Guid.NewGuid():N}",
                deployment.RevisionId.ToString("D"),
                now.AddMinutes(-10),
                CancellationToken.None,
                missionRevision: LaunchEventMissionCatalog.ReleaseRevision);

            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(
                protocol,
                prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);

            var catalog = factory.Services.GetRequiredService<LaunchEventMissionCatalog>();
            var mission = catalog.Missions
                .Where(candidate =>
                    candidate.EventGroupId == eventGroupId &&
                    candidate.ConditionType == 301 &&
                    candidate.PrerequisiteMissionId is null &&
                    LaunchEventMissionCatalog.IsAvailable(candidate, deployment, now))
                .OrderBy(candidate => candidate.MissionId)
                .First();
            missionId = mission.MissionId;

            await SeedCompletedStageAsync(
                scope.ConnectionString,
                userId,
                mission.ConditionId,
                mission.ConditionTarget,
                now);

            var listing = await ListAsync(protocol, prefix, session);
            var listedMission = FindMission(listing, missionId);
            Assert.Equal("2", RequiredString(listedMission, "status"));
            Assert.Equal(
                mission.ConditionTarget.ToString(CultureInfo.InvariantCulture),
                RequiredString(listedMission, "progress"));

            const string operationId = "launch-mission-endpoint-claim";
            var claim = await ClaimAsync(protocol, prefix, session, [missionId], operationId);
            Assert.Equal(HttpStatusCode.OK, claim.StatusCode);
            var claimBody = protocol.DecryptResponseBody(claim, session.CryptoKey);
            Assert.NotNull(claimBody["user_items"]);
            Assert.Equal(
                missionId.ToString(CultureInfo.InvariantCulture),
                RequiredString(claimBody["user_missions"]![0]!.AsObject(), "mission_id"));
            Assert.Equal("3", RequiredString(claimBody["user_missions"]![0]!.AsObject(), "status"));
            foreach (var expected in mission.Rewards)
                Assert.Contains(claimBody["rewards"]!.AsArray(), reward =>
                    RequiredString(reward!.AsObject(), "any_type") == expected.AnyType.ToString(CultureInfo.InvariantCulture) &&
                    RequiredString(reward.AsObject(), "any_id") == expected.AnyId.ToString(CultureInfo.InvariantCulture) &&
                    RequiredString(reward.AsObject(), "any_num") == expected.Amount.ToString(CultureInfo.InvariantCulture));

            var replay = await ClaimAsync(protocol, prefix, session, [missionId], operationId);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.Equal(
                claimBody.ToJsonString(),
                protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());

            Assert.Equal(1, await CountClaimsAsync(
                scope.ConnectionString,
                userId,
                missionId));
        }

        using (var rebuiltFactory = CreateLaunchFactory(scope, releases, group))
        using (var rebuiltClient = rebuiltFactory.CreateClient())
        {
            var protocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await PostgresNormalShopEndpointIntegrationTests
                .ReauthenticateAsync(protocol, prefix, session.DeviceUuid);

            var listing = await ListAsync(protocol, prefix, reauthenticated);
            Assert.Equal("3", RequiredString(FindMission(listing, missionId), "status"));
        }

        Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, userId, missionId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LegacyMixedBulkSkipsPaidAndUnfinishedAndPaysLaterProgressOnce(
        string prefix)
    {
        const int eventGroupId = 1;
        int[] missionIds = [500110101, 500110104, 500110105];
        int[] candidates = [90020018, .. missionIds];
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            Path.Combine(ServerContentRoot, "Content"));
        var group = Assert.Single(
            closure.Groups,
            candidate => candidate.EventGroupId == eventGroupId);
        var releases = new InMemoryContentReleaseStore();

        await using var scope = await EventStageBattlePostgresIntegrationTests
            .PostgresEventStageBattleScope.CreateAsync();

        long userId;
        ProtocolTestClient protocol;
        PostgresNormalShopEndpointIntegrationTests.SessionCredentials session;
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        using (var factory = CreateLaunchFactory(scope, releases, group, clock).WithWebHostBuilder(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRuin", "true");
            builder.UseSetting("Ruin:EnableExploration", "true");
            var windowStart = clock.Now.AddDays(-1);
            builder.UseSetting("GameplayPublication:StartsAtUtc", windowStart.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", windowStart.AddMonths(1).ToString("O"));
        }))
        {
            var now = factory.Services.GetRequiredService<TimeProvider>().GetUtcNow();
            var deployment = await PublishEventAsync(
                factory.Services.GetRequiredService<IEventReleaseStore>(),
                scope.ConnectionString,
                group.EventGroupId,
                group.Stages.Select(stage => stage.StageId).ToArray(),
                now);
            await releases.PublishContentReleaseAsync(
                $"launch-mission-bulk-{Guid.NewGuid():N}",
                deployment.RevisionId.ToString("D"),
                now.AddMinutes(-10),
                CancellationToken.None,
                missionRevision: LaunchEventMissionCatalog.ReleaseRevision);

            using var client = factory.CreateClient();
            protocol = new ProtocolTestClient(client);
            session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(
                protocol,
                prefix);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await SeedCompletedStageAsync(
                scope.ConnectionString,
                userId,
                5001107,
                3,
                now);

            var prior = await ClaimAsync(protocol, prefix, session, [90020018, missionIds[0]]);
            Assert.Equal(HttpStatusCode.OK, prior.StatusCode);
            var priorAssets = await factory.Services.GetRequiredService<IPlayerAssetReader>()
                .GetAssetsAsync(userId, CancellationToken.None);
            Assert.True(JsonNode.DeepEquals(PlayerProtocolProjection.BuildUserDepositAmount(priorAssets),
                protocol.DecryptResponseBody(prior, session.CryptoKey)["user_deposit_amount"]));
            var claim = await ClaimAsync(protocol, prefix, session, candidates);
            Assert.True(claim.StatusCode == HttpStatusCode.OK, claim.Envelope.ToJsonString());
            var claimBody = protocol.DecryptResponseBody(claim, session.CryptoKey);
            var grantedAssets = await factory.Services.GetRequiredService<IPlayerAssetReader>()
                .GetAssetsAsync(userId, CancellationToken.None);
            Assert.True(JsonNode.DeepEquals(PlayerProtocolProjection.BuildUserDepositAmount(grantedAssets),
                claimBody["user_deposit_amount"]));
            Assert.Equal(
                new[] { missionIds[1].ToString(CultureInfo.InvariantCulture) },
                claimBody["user_missions"]!.AsArray().Select(row =>
                    RequiredString(row!.AsObject(), "mission_id")));
            Assert.All(
                claimBody["user_missions"]!.AsArray(),
                row => Assert.Equal("3", RequiredString(row!.AsObject(), "status")));

            var replay = await ClaimAsync(protocol, prefix, session, candidates);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            Assert.True(JsonNode.DeepEquals(
                claimBody,
                protocol.DecryptResponseBody(replay, session.CryptoKey)));

            await SeedCompletedStageAsync(scope.ConnectionString, userId, 5001107, 8, now);
            var later = await ClaimAsync(protocol, prefix, session, candidates);
            Assert.Equal(HttpStatusCode.OK, later.StatusCode);
            var laterBody = protocol.DecryptResponseBody(later, session.CryptoKey);
            Assert.Equal(missionIds[2].ToString(CultureInfo.InvariantCulture),
                RequiredString(Assert.Single(laterBody["user_missions"]!.AsArray())!.AsObject(), "mission_id"));
            var laterReplay = await ClaimAsync(protocol, prefix, session, candidates);
            Assert.Equal(HttpStatusCode.OK, laterReplay.StatusCode);
            Assert.True(JsonNode.DeepEquals(laterBody,
                protocol.DecryptResponseBody(laterReplay, session.CryptoKey)));

            // The specialized category can advance while the launch category
            // replays. Its old item snapshot must not replace the new balance.
            await using (var connection = new NpgsqlConnection(scope.ConnectionString))
            {
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at)
                    VALUES(gen_random_uuid(),@user,1,gen_random_uuid(),1,NULL);
                    """, connection);
                command.Parameters.AddWithValue("user", userId);
                await command.ExecuteNonQueryAsync();
            }
            var specialized = await ClaimAsync(protocol, prefix, session, candidates);
            Assert.Equal(HttpStatusCode.OK, specialized.StatusCode);
            var specializedBody = protocol.DecryptResponseBody(specialized, session.CryptoKey);
            Assert.Contains(specializedBody["user_missions"]!.AsArray(), row =>
                row!["mission_id"]!.GetValue<string>() == "90020018");
            var assets = await factory.Services.GetRequiredService<IPlayerAssetReader>()
                .GetAssetsAsync(userId, CancellationToken.None);
            Assert.True(JsonNode.DeepEquals(PlayerProtocolProjection.BuildUserItems(assets),
                specializedBody["user_items"]));
            Assert.True(JsonNode.DeepEquals(PlayerProtocolProjection.BuildUserDepositAmount(assets),
                specializedBody["user_deposit_amount"]));
        }

        foreach (var missionId in missionIds)
        {
            Assert.Equal(1, await CountClaimsAsync(
                scope.ConnectionString,
                userId,
                missionId));
        }
    }

    [Fact]
    public async Task PostgresExpiredScheduleRejectsNewClaimInsideDeploymentAndReplaysCompletedClaim()
    {
        const int eventGroupId = 1;
        const int completedMissionId = 500110101;
        const int expiredMissionId = 500110104;
        const string completedOperationId = "launch-mission-before-cutover";
        const string expiredOperationId = "launch-mission-after-cutover";
        var now = new DateTimeOffset(2026, 9, 30, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(
            Path.Combine(ServerContentRoot, "Content"));
        var group = Assert.Single(
            closure.Groups,
            candidate => candidate.EventGroupId == eventGroupId);
        var releases = new InMemoryContentReleaseStore();

        await using var scope = await EventStageBattlePostgresIntegrationTests
            .PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group, clock);
        var deployment = await PublishEventAsync(
            factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString,
            group.EventGroupId,
            group.Stages.Select(stage => stage.StageId).ToArray(),
            now);
        var oldRelease = await releases.PublishContentReleaseAsync(
            $"launch-mission-cutover-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"),
            now.AddMinutes(-10),
            CancellationToken.None,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision,
            rewardRevision: RewardReleaseCatalog.LaunchRevision);

        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(
            protocol,
            "/api");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SeedCompletedStageAsync(
            scope.ConnectionString,
            userId,
            stageId: 5001107,
            clearCount: 3,
            completedAtUtc: now);

        var snapshots = factory.Services.GetRequiredService<ContentReleaseRequestSnapshotAccessor>();
        var missions = factory.Services.GetRequiredService<LaunchEventMissionService>();
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        snapshots.Current = new ContentReleaseRequestSnapshot(
            oldRelease,
            RequiresPublishedRelease: true,
            ResolvedAtUtc: now);
        try
        {
            var completed = await missions.ClaimAsync(
                MissionClaimRequest(completedMissionId, completedOperationId),
                userId,
                CancellationToken.None);
            var balancesAfterCompletedClaim = await assets.GetAssetsAsync(
                userId,
                CancellationToken.None);
            Assert.Equal(1, await CountClaimsAsync(
                scope.ConnectionString,
                userId,
                completedMissionId));
            Assert.Equal(1, await CountCompletedOperationsAsync(
                scope.ConnectionString,
                userId,
                completedOperationId));

            clock.Now = now.AddMinutes(30);
            snapshots.Current = new ContentReleaseRequestSnapshot(
                oldRelease,
                RequiresPublishedRelease: true,
                ResolvedAtUtc: clock.Now,
                ActivityExpired: true);

            var rejected = await Assert.ThrowsAsync<ProtocolException>(() =>
                missions.ClaimAsync(
                    MissionClaimRequest(expiredMissionId, expiredOperationId),
                    userId,
                    CancellationToken.None));
            Assert.Equal("event_mission_unavailable", rejected.Code);
            AssertAssetsEqual(
                balancesAfterCompletedClaim,
                await assets.GetAssetsAsync(userId, CancellationToken.None));
            Assert.Equal(0, await CountClaimsAsync(
                scope.ConnectionString,
                userId,
                expiredMissionId));
            Assert.Equal(0, await CountCompletedOperationsAsync(
                scope.ConnectionString,
                userId,
                expiredOperationId));

            var replay = await missions.ClaimAsync(
                MissionClaimRequest(completedMissionId, completedOperationId),
                userId,
                CancellationToken.None);
            Assert.True(JsonNode.DeepEquals(completed, replay));
            AssertAssetsEqual(
                balancesAfterCompletedClaim,
                await assets.GetAssetsAsync(userId, CancellationToken.None));
            Assert.Equal(1, await CountClaimsAsync(
                scope.ConnectionString,
                userId,
                completedMissionId));
            Assert.Equal(1, await CountCompletedOperationsAsync(
                scope.ConnectionString,
                userId,
                completedOperationId));

            var eventPointRelease = await releases.PublishContentReleaseAsync(
                $"event-point-cutover-{Guid.NewGuid():N}",
                deployment.RevisionId.ToString("D"),
                now.AddMinutes(-5),
                CancellationToken.None,
                missionRevision: MissionReleaseCatalog.Revision);
            snapshots.Current = new ContentReleaseRequestSnapshot(
                eventPointRelease,
                RequiresPublishedRelease: true,
                ResolvedAtUtc: clock.Now,
                ActivityExpired: true);
            var player = await factory.Services.GetRequiredService<IPlayerStore>()
                .GetByUserIdAsync(userId, CancellationToken.None);
            Assert.NotNull(player);
            var expiredList = await factory.Services.GetRequiredService<MissionFlowService>()
                .ListAsync(
                    new ProtocolRequest(
                        new ProtocolHeader
                        {
                            UserId = session.UserId,
                            AccessToken = session.AccessToken,
                            SessionId = session.SessionId,
                            CryptoKey = session.CryptoKey
                        },
                        new JsonObject(),
                        IsEncrypted: true,
                        EncryptionKey: session.CryptoKey,
                        Player: player),
                    CancellationToken.None);
            Assert.Empty(expiredList.Body["missions"]!["event_missions"]!.AsArray());
        }
        finally
        {
            snapshots.Current = null;
        }
    }

    private static WebApplicationFactory<Program> CreateLaunchFactory(
        EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope scope,
        InMemoryContentReleaseStore releases,
        LaunchEventStageGroup group,
        TimeProvider? timeProvider = null) =>
        scope.CreateLaunchFactory(
                group.EventGroupId,
                group.EventTopGroupId,
                group.Stages.Select(stage => stage.StageId).ToArray())
            .WithWebHostBuilder(builder =>
            {
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<IContentReleaseStore>();
                    services.AddSingleton<IContentReleaseStore>(releases);
                    if (timeProvider is not null)
                    {
                        services.RemoveAll<TimeProvider>();
                        services.AddSingleton(timeProvider);
                    }
                });
            });

    [Theory]
    [InlineData("current")]
    [InlineData("legacy")]
    [InlineData("mixed")]
    public async Task LegacyBulkExternalPrerequisiteUnlocksCandidatesAndReceiptSurvivesExpiry(string receiptKind)
    {
        var now = new DateTimeOffset(2026, 9, 30, 8, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var closure = LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(ServerContentRoot, "Content"));
        var group = Assert.Single(closure.Groups, candidate => candidate.EventGroupId == 1);
        var releases = new InMemoryContentReleaseStore();
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var factory = CreateLaunchFactory(scope, releases, group, clock);
        var deployment = await PublishEventAsync(factory.Services.GetRequiredService<IEventReleaseStore>(),
            scope.ConnectionString, group.EventGroupId, group.Stages.Select(stage => stage.StageId).ToArray(), now);
        var release = await releases.PublishContentReleaseAsync($"launch-mission-receipt-{Guid.NewGuid():N}",
            deployment.RevisionId.ToString("D"), now.AddMinutes(-10), CancellationToken.None,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await PostgresNormalShopEndpointIntegrationTests.EstablishSessionAsync(protocol, "/api0000");
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await SeedCompletedStageAsync(scope.ConnectionString, userId, 5001107, 25, now);
        var snapshots = factory.Services.GetRequiredService<ContentReleaseRequestSnapshotAccessor>();
        var service = factory.Services.GetRequiredService<LaunchEventMissionService>();
        var request = MissionClaimRequest(500110105, "unused") with { OperationId = null };
        request.Body["mission_ids"]!.AsArray().Add(500110106);
        snapshots.Current = new ContentReleaseRequestSnapshot(release, RequiresPublishedRelease: true, ResolvedAtUtc: now);
        try
        {
            var blocked = await service.ClaimAsync(request, userId, CancellationToken.None);
            Assert.Empty(blocked["user_missions"]!.AsArray());
            Assert.Empty(blocked["rewards"]!.AsArray());
            await service.ClaimAsync(MissionClaimRequest(500110104, "external-prerequisite"), userId, CancellationToken.None);
            var completed = await service.ClaimAsync(request, userId, CancellationToken.None);
            Assert.Equal(new[] { "500110105", "500110106" }, completed["user_missions"]!.AsArray()
                .Select(row => RequiredString(row!.AsObject(), "mission_id")));
            Assert.True(JsonNode.DeepEquals(completed, await service.ClaimAsync(request, userId, CancellationToken.None)));
            var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
            var balances = await assets.GetAssetsAsync(userId, CancellationToken.None);

            string? legacyMixed = null;
            if (receiptKind != "current")
            {
                var catalog = factory.Services.GetRequiredService<LaunchEventMissionCatalog>();
                var oldKey = PostgresLaunchEventMissionStore.BuildOperationId(
                    catalog.Missions.Where(m => m.MissionId is 500110105 or 500110106).ToArray(), null, now);
                if (receiptKind == "mixed") oldKey = legacyMixed = "mixed-preupgrade:launch";
                await using var connection = new NpgsqlConnection(scope.ConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand("""
                    UPDATE player_operations SET operation_id=@old
                    WHERE user_id=@user AND operation_id LIKE 'candidate-batch:%'
                      AND jsonb_array_length(response_json::jsonb->'user_missions')=2;
                    """, connection);
                command.Parameters.AddWithValue("old", oldKey);
                command.Parameters.AddWithValue("user", userId);
                Assert.Equal(1, await command.ExecuteNonQueryAsync());
            }

            clock.Now = now.AddHours(2);
            snapshots.Current = new ContentReleaseRequestSnapshot(release, RequiresPublishedRelease: true,
                ResolvedAtUtc: clock.Now, ActivityExpired: true);
            Assert.True(JsonNode.DeepEquals(completed, await service.ClaimAsync(request, userId,
                CancellationToken.None, legacyReceiptOperation: legacyMixed)));
            var unavailableRequest = MissionClaimRequest(500110101, "unused") with { OperationId = null };
            unavailableRequest.Body["mission_ids"]!.AsArray().Add(500110105);
            var unavailable = await Assert.ThrowsAsync<ProtocolException>(() =>
                service.ClaimAsync(unavailableRequest, userId, CancellationToken.None));
            Assert.Equal("event_mission_unavailable", unavailable.Code);
            Assert.Equal(0, await CountClaimsAsync(scope.ConnectionString, userId, 500110101));
            Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, userId, 500110105));
            Assert.Equal(1, await CountClaimsAsync(scope.ConnectionString, userId, 500110106));
            AssertAssetsEqual(balances, await assets.GetAssetsAsync(userId, CancellationToken.None));
        }
        finally
        {
            snapshots.Current = null;
        }
    }

    private static async Task<EventReleaseDeployment> PublishEventAsync(
        IEventReleaseStore events,
        string connectionString,
        int eventGroupId,
        IReadOnlyCollection<int> publishedStageIds,
        DateTimeOffset now)
    {
        var initialStageIds = eventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId
            ? publishedStageIds.Where(stageId => stageId is >= 5001101 and <= 5001105).ToArray()
            : publishedStageIds;
        var revision = await events.CreateProtocolVerifiedRevisionAsync(
            eventGroupId,
            now.AddMinutes(-5),
            CancellationToken.None,
            publishedStageIds: initialStageIds);
        if (eventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId)
        {
            // The existing lifecycle guard accepts its five-stage Event 1 native slice;
            // seed the closed fifteen-stage launch snapshot before publication.
            await ReplacePublishedStageIdsAsync(
                connectionString,
                revision.RevisionId,
                publishedStageIds);
        }

        return await events.PublishAsync(
            revision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-4),
            CancellationToken.None);
    }

    private static async Task ReplacePublishedStageIdsAsync(
        string connectionString,
        Guid revisionId,
        IReadOnlyCollection<int> publishedStageIds)
    {
        const string sql =
            "UPDATE event_release_revisions SET published_stage_ids = @stage_ids WHERE revision_id = @revision_id;";
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("revision_id", revisionId);
        command.Parameters.AddWithValue("stage_ids", publishedStageIds.ToArray());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task SeedCompletedStageAsync(
        string connectionString,
        long userId,
        int stageId,
        long clearCount,
        DateTimeOffset completedAtUtc)
    {
        const string sql =
            """
            INSERT INTO player_stage_progress
                (user_id, stage_id, clear_count, is_cleared, mission_mask,
                 first_cleared_at, last_cleared_at, updated_at)
            VALUES
                (@user_id, @stage_id, @clear_count, TRUE, 0,
                 @completed_at, @completed_at, @completed_at)
            ON CONFLICT (user_id, stage_id) DO UPDATE SET
                clear_count = EXCLUDED.clear_count,
                is_cleared = TRUE,
                mission_mask = EXCLUDED.mission_mask,
                first_cleared_at = EXCLUDED.first_cleared_at,
                last_cleared_at = EXCLUDED.last_cleared_at,
                updated_at = EXCLUDED.updated_at;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("stage_id", stageId);
        command.Parameters.AddWithValue("clear_count", checked((int)clearCount));
        command.Parameters.AddWithValue("completed_at", completedAtUtc.ToUniversalTime());
        Assert.Equal(1, await command.ExecuteNonQueryAsync());
    }

    private static async Task<JsonObject> ListAsync(
        ProtocolTestClient protocol,
        string prefix,
        PostgresNormalShopEndpointIntegrationTests.SessionCredentials session)
    {
        var response = await protocol.PostEncryptedAsync(
            $"{prefix}/mission/list",
            session.CryptoKey,
            new JsonObject(),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static Task<ProtocolHttpResponse> ClaimAsync(
        ProtocolTestClient protocol,
        string prefix,
        PostgresNormalShopEndpointIntegrationTests.SessionCredentials session,
        IReadOnlyList<int> missionIds,
        string? operationId = null)
    {
        var missionIdArray = new JsonArray();
        foreach (var missionId in missionIds)
        {
            missionIdArray.Add(missionId);
        }

        return protocol.PostEncryptedAsync(
            $"{prefix}/mission/reward_gain",
            session.CryptoKey,
            new JsonObject
            {
                ["mission_ids"] = missionIdArray
            },
            session.UserId,
            session.AccessToken,
            session.SessionId,
            operationId: operationId);
    }

    private static ProtocolRequest MissionClaimRequest(int missionId, string operationId)
    {
        var missionIds = new JsonArray();
        missionIds.Add(missionId);
        return new ProtocolRequest(
            new ProtocolHeader(),
            new JsonObject
            {
                ["mission_ids"] = missionIds
            },
            IsEncrypted: false,
            EncryptionKey: string.Empty,
            Player: null)
        {
            OperationId = operationId
        };
    }

    private static JsonObject FindMission(JsonObject body, int missionId)
    {
        var missions = body["missions"]?.AsObject()
            ?? throw new InvalidOperationException("Expected mission sections.");
        foreach (var section in new[] { "daily_missions", "normal_missions", "campaign_missions", "event_missions" })
        {
            var row = missions[section]?.AsArray().SingleOrDefault(candidate =>
                RequiredString(candidate!.AsObject(), "mission_id") ==
                missionId.ToString(CultureInfo.InvariantCulture));
            if (row is not null)
            {
                return row.AsObject();
            }
        }

        throw new InvalidOperationException($"Expected launch mission {missionId}.");
    }

    private static async Task<long> CountClaimsAsync(
        string connectionString,
        long userId,
        int missionId)
    {
        const string sql =
            """
            SELECT COUNT(*)
            FROM launch_event_mission_claims
            WHERE user_id = @user_id AND mission_id = @mission_id;
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("mission_id", missionId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<long> CountCompletedOperationsAsync(
        string connectionString,
        long userId,
        string operationId)
    {
        const string sql =
            """
            SELECT COUNT(*)
            FROM player_operations
            WHERE user_id = @user_id
              AND route = 'launch_mission/reward_gain'
              AND operation_id = @operation_id
              AND state = 'completed';
            """;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("user_id", userId);
        command.Parameters.AddWithValue("operation_id", operationId);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static void AssertAssetsEqual(PlayerAssetBalances expected, PlayerAssetBalances actual) =>
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(expected),
            System.Text.Json.JsonSerializer.Serialize(actual));

    private static string RequiredString(JsonObject value, string propertyName) =>
        value[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");

    private static string FindProjectRoot()
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(Path.Combine(configured, "LostFlag.sln")))
            return configured;
        for (var current = new DirectoryInfo(AppContext.BaseDirectory);
             current is not null;
             current = current.Parent)
        {
            if (File.Exists(Path.Combine(current.FullName, "LostFlag.sln")))
            {
                return current.FullName;
            }
        }

        throw new DirectoryNotFoundException("Lost Flag project root was not found.");
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
