using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class DatabaseBackedEventReleaseIntegrationTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    [Fact]
    public async Task RegisteredServicesFailClosedWhenContentAndEventRevisionsDiffer()
    {
        using var eventFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("Events:EnablePublishedEvents", "true"));
        using var client = eventFactory.CreateClient();
        var now = DateTimeOffset.UtcNow;
        var eventReleases = eventFactory.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await eventReleases.CreateProtocolVerifiedRevisionAsync(
            1,
            now.AddMinutes(-5),
            CancellationToken.None,
            publishedStageIds: [5001101, 5001102, 5001103, 5001104, 5001105]);
        await eventReleases.PublishAsync(
            revision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-4),
            CancellationToken.None);
        await eventFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                "mismatched-di-content",
                Guid.NewGuid().ToString("D"),
                now.AddMinutes(-10),
                CancellationToken.None);

        var snapshot = await eventFactory.Services
            .GetRequiredService<EventCompatibilityTimeResolver>()
            .ResolveAsync(CancellationToken.None);
        var active = await eventFactory.Services
            .GetRequiredService<EventReleaseProjectionService>()
            .GetActiveAsync(CancellationToken.None);

        Assert.True(snapshot.RequiresContentRelease);
        Assert.Null(snapshot.Deployment);
        Assert.Null(active);
    }

    [Fact]
    public async Task EventReleaseProjectionFailsClosedForAnOldCurrentRevisionWithUnclosedEventStages()
    {
        var now = DateTimeOffset.UtcNow;
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == 1);
        var revision = new EventReleaseRevision(
            Guid.NewGuid(),
            group.EventGroupId,
            group.EventTopGroupId,
            group.RootEvent.EventId,
            group.RootEvent.ChapterEntry.ChapterId,
            EventContentState.Published,
            EventUnlockPolicy.Prerequisites,
            [5001101, 5001102, 5001103, 5001104, 5001105, 5001106],
            [],
            [],
            now.AddMinutes(-5),
            new EventReleaseEvidence("event-group-1/resources", now.AddMinutes(-5)),
            new EventReleaseEvidence("event-group-1/protocol", now.AddMinutes(-4)));
        var deployment = new EventReleaseDeployment(
            Guid.NewGuid(),
            revision.RevisionId,
            group.EventGroupId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-4),
            null,
            null);
        var projection = new EventReleaseProjectionService(
            new HistoricalEventReleaseStore(revision, deployment),
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog),
            Options.Create(new EventOptions { EnablePublishedEvents = true }),
            Options.Create(new LostFlagOptions()));

        var active = await projection
            .GetActiveAsync(CancellationToken.None);

        Assert.Null(active);
    }

    [Fact]
    public async Task EventReleaseProjectionKeepsAnEventOneStoryOnlyRevisionWithoutPublishedStages()
    {
        var now = DateTimeOffset.UtcNow;
        var catalog = RecoveredEventCatalog.Load(FindCatalogPath());
        var group = catalog.Groups.Single(candidate => candidate.EventGroupId == 1);
        var revision = new EventReleaseRevision(
            Guid.NewGuid(),
            group.EventGroupId,
            group.EventTopGroupId,
            group.RootEvent.EventId,
            group.RootEvent.ChapterEntry.ChapterId,
            EventContentState.Published,
            EventUnlockPolicy.Prerequisites,
            [],
            [],
            [30010001],
            now.AddMinutes(-5),
            new EventReleaseEvidence("event-group-1/resources", now.AddMinutes(-5)),
            new EventReleaseEvidence("event-group-1/protocol", now.AddMinutes(-4)));
        var deployment = new EventReleaseDeployment(
            Guid.NewGuid(),
            revision.RevisionId,
            group.EventGroupId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-4),
            null,
            null);
        var projection = new EventReleaseProjectionService(
            new HistoricalEventReleaseStore(revision, deployment),
            catalog,
            EventNativeCombatDependencyLedgerCatalog.LoadFromContentRoot(
                FindServerContentRoot(),
                catalog),
            Options.Create(new EventOptions { EnablePublishedEvents = true }),
            Options.Create(new LostFlagOptions()));

        var active = await projection.GetActiveAsync(CancellationToken.None);

        Assert.NotNull(active);
        Assert.Empty(active!.PublishedStageIds);
        Assert.Equal([30010001], active.PublishedEpisodeIds);
    }

    [Theory]
    [InlineData(1, 101, 300100, 30010001, 5001101, 15, "2019-12-16 13:59:59")]
    [InlineData(2, 201, 0, 0, 5002101, 22, "2020-01-18 01:59:59")]
    [InlineData(3, 303, 300300, 30030001, 5003101, 26, "2020-02-18 01:59:59")]
    [InlineData(5, 501, 300500, 30050001, 5005101, 26, "2020-04-15 13:59:59")]
    public async Task PublishedReleaseDrivesNativeTopStoryAndUnlockedStageBattles(
        int eventGroupId,
        int eventTopGroupId,
        int chapterId,
        int firstEpisodeId,
        int firstStageId,
        int baseEventPoint,
        string expectedCompatibilityTime)
    {
        using var eventFactory = factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                builder.UseSetting("Story:EnableEventStoryArchive", "true");
                builder.UseSetting("Story:EnableDirectEventStoryArchiveViewing", "true");
                builder.UseSetting("Story:PublishedEventArchiveChapterIds:0", "300100");
                builder.UseSetting("Story:PublishedEventArchiveChapterIds:1", "300300");
                builder.UseSetting("Story:PublishedEventArchiveChapterIds:2", "300500");
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
            });
        using var client = eventFactory.CreateClient();

        var catalog = eventFactory.Services.GetRequiredService<RecoveredEventCatalog>();
        var recoveredGroup = catalog.Groups.Single(group => group.EventGroupId == eventGroupId);
        var eventNativeCombatDependencies = eventFactory.Services
            .GetRequiredService<EventNativeCombatDependencyLedgerCatalog>();
        var publishedStageIds = eventGroupId == EventNativeCombatDependencyLedgerCatalog.EventGroupId
            ? eventNativeCombatDependencies.RuntimePublishedStageIds.ToArray()
            : recoveredGroup.Stages
                .OrderBy(stage => stage.StageNo)
                .ThenBy(stage => stage.StageId)
                .Select(stage => stage.StageId)
                .ToArray();
        var releases = eventFactory.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(
            eventGroupId,
            DateTimeOffset.UtcNow,
            CancellationToken.None,
            publishedStageIds: publishedStageIds);
        await releases.PublishAsync(
            revision.RevisionId,
            DateTimeOffset.UtcNow.AddHours(-1),
            DateTimeOffset.UtcNow.AddHours(1),
            DateTimeOffset.UtcNow,
            CancellationToken.None);
        await eventFactory.Services
            .GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                $"event-{eventGroupId}-content",
                revision.RevisionId.ToString("D"),
                DateTimeOffset.UtcNow.AddMinutes(-10),
                CancellationToken.None);

        var activeDefinition = await eventFactory.Services
            .GetRequiredService<EventReleaseProjectionService>()
            .GetActiveAsync(CancellationToken.None);
        Assert.NotNull(activeDefinition);
        Assert.Equal(
            publishedStageIds,
            activeDefinition!.PublishedStageIds);

        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        var players = eventFactory.Services.GetRequiredService<IPlayerStore>();
        Assert.NotNull(await players.AdvanceIntroductionCheckpointAsync(
            userId,
            session.AccessToken,
            TutorialProgression.CompatibilityInitialCheckpoint,
            CancellationToken.None));

        var top = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            EventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, top.StatusCode);
        Assert.Equal(
            expectedCompatibilityTime,
            top.Envelope["header"]!["server_time"]!.GetValue<string>());
        var topBody = protocol.DecryptResponseBody(top, session.CryptoKey);
        var initialVisibleStageIds = EventStageUnlockPolicy.Resolve(
                recoveredGroup,
                new HashSet<int>(),
                new HashSet<int>())
            .Select(stage => stage.StageId)
            .ToArray();
        var projectedInitialStages = topBody["user_stages"]!.AsArray();
        Assert.Equal(
            initialVisibleStageIds,
            projectedInitialStages.Select(stage => int.Parse(
                stage!["stage_id"]!.GetValue<string>(),
                CultureInfo.InvariantCulture)));
        Assert.Contains(firstStageId, initialVisibleStageIds);
        Assert.All(
            projectedInitialStages,
            stage => Assert.Equal("1", stage!["is_opened"]!.GetValue<string>()));
        Assert.Equal(
            chapterId.ToString(CultureInfo.InvariantCulture),
            topBody["event_top_switching"]!["chapter_id"]!.GetValue<string>());
        var topEvent = Assert.Single(topBody["user_events"]!.AsArray());
        Assert.Equal(eventGroupId.ToString(CultureInfo.InvariantCulture), topEvent!["event_group_id"]!.GetValue<string>());
        Assert.Equal("0", topEvent["event_point"]!.GetValue<string>());

        if (firstEpisodeId > 0)
        {
            var storyFinish = await protocol.PostEncryptedAsync(
                "/api/story/episode_finish",
                session.CryptoKey,
                new JsonObject { ["episode_id"] = firstEpisodeId },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, storyFinish.StatusCode);
            Assert.True((await eventFactory.Services.GetRequiredService<IStoryStore>()
                .GetProgressAsync(userId, firstEpisodeId, CancellationToken.None))?.IsCompleted);
        }

        Assert.True(catalog.TryGetStage(firstStageId, out var recoveredStage));
        Assert.NotNull(recoveredStage);
        var enemyPositions = recoveredStage!.EnemyDeck.Slots
            .Where(slot => slot.EnemyId > 0)
            .Select(slot => slot.Slot)
            .ToArray();

        var start = await protocol.PostEncryptedAsync(
            "/api/quest/battle_start",
            session.CryptoKey,
            StartBody(session, recoveredStage.StageId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);

        var finish = await protocol.PostEncryptedAsync(
            "/api/quest/battle_finish",
            session.CryptoKey,
            FinishBody(session, enemyPositions),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBody = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal("1", finishBody["is_first_clear"]!.GetValue<string>());
        Assert.Equal(
            baseEventPoint.ToString(CultureInfo.InvariantCulture),
            finishBody["extends_rewards"]!["event_point"]!["stage_reward"]!.GetValue<string>());
        Assert.Equal(
            "0",
            finishBody["extends_rewards"]!["event_point"]!["effective_reward"]!.GetValue<string>());
        Assert.Equal(
            baseEventPoint.ToString(CultureInfo.InvariantCulture),
            Assert.Single(finishBody["user_events"]!.AsArray())!["event_point"]!.GetValue<string>());

        var settlement = eventFactory.Services.GetRequiredService<IBattleSettlementStore>();
        Assert.Equal(
            new BattleStageProgressState(recoveredStage.StageId, 1, 1),
            await settlement.GetStageProgressAsync(
                userId,
                recoveredStage.StageId,
                CancellationToken.None));
        Assert.Equal(
            new BattleStaminaState(40, 40 - recoveredStage.Cost, 0),
            await settlement.GetStaminaAsync(userId, CancellationToken.None));
        Assert.Equal(
            new PlayerEventProgressState(eventGroupId, baseEventPoint, baseEventPoint),
            await settlement.GetEventProgressAsync(userId, eventGroupId, CancellationToken.None));

        var topAfterClear = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            EventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, topAfterClear.StatusCode);
        var topAfterClearBody = protocol.DecryptResponseBody(topAfterClear, session.CryptoKey);
        var expectedVisibleStages = EventStageUnlockPolicy.Resolve(
                recoveredGroup,
                new HashSet<int> { firstStageId },
                firstEpisodeId > 0
                    ? new HashSet<int> { firstEpisodeId }
                    : new HashSet<int>())
            .Select(stage => stage.StageId)
            .ToArray();
        Assert.Equal(
            expectedVisibleStages,
            topAfterClearBody["user_stages"]!
                .AsArray()
                .Select(stage => int.Parse(
                    stage!["stage_id"]!.GetValue<string>(),
                    CultureInfo.InvariantCulture)));

        var replay = await protocol.PostEncryptedAsync(
            "/api/quest/battle_finish",
            session.CryptoKey,
            FinishBody(session, enemyPositions),
            session.UserId,
            session.AccessToken,
            session.SessionId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(
            finishBody.ToJsonString(),
            protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(
            new PlayerEventProgressState(eventGroupId, baseEventPoint, baseEventPoint),
            await settlement.GetEventProgressAsync(userId, eventGroupId, CancellationToken.None));

        var rejected = await protocol.PostEncryptedAsync(
            "/api/event/top",
            session.CryptoKey,
            EventTopBody(session, eventTopGroupId),
            session.UserId,
            session.AccessToken,
            session.SessionId,
            suppliedHash: "invalid-hash");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal(
            "invalid_hash",
            rejected.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(
            expectedCompatibilityTime,
            rejected.Envelope["header"]!["server_time"]!.GetValue<string>());

        if (eventGroupId == 2)
        {
            var secondStage = recoveredGroup.Stages
                .OrderBy(stage => stage.StageNo)
                .ThenBy(stage => stage.StageId)
                .Skip(1)
                .First();
            var secondStart = await protocol.PostEncryptedAsync(
                "/api/quest/battle_start",
                session.CryptoKey,
                StartBody(session, secondStage.StageId),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, secondStart.StatusCode);
            var secondEnemyPositions = secondStage.EnemyDeck.Slots
                .Where(slot => slot.EnemyId > 0)
                .Select(slot => slot.Slot)
                .ToArray();
            var secondFinish = await protocol.PostEncryptedAsync(
                "/api/quest/battle_finish",
                session.CryptoKey,
                FinishBody(session, secondEnemyPositions),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, secondFinish.StatusCode);
            Assert.Equal(
                new BattleStageProgressState(secondStage.StageId, 1, 1),
                await settlement.GetStageProgressAsync(
                    userId,
                    secondStage.StageId,
                    CancellationToken.None));
        }
    }

    [Fact]
    public async Task MissingCurrentReleaseKeepsConfiguredCompatibilityTime()
    {
        using var eventFactory = factory.WithWebHostBuilder(
            builder => builder.UseSetting("Events:EnablePublishedEvents", "true"));
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);

        var response = await protocol.PostEncryptedAsync(
            "/api/general/term",
            ProtocolCrypto.FixedKey,
            new JsonObject());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "2026-04-23 13:59:59",
            response.Envelope["header"]!["server_time"]!.GetValue<string>());
    }

    private static JsonObject StartBody(SessionCredentials session, int stageId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = stageId,
            ["deck"] = new JsonArray(
                DeckPosition(1, 101),
                DeckPosition(3, 201)),
            ["prologue_unit_id"] = 101
        };

    private static JsonObject EventTopBody(
        SessionCredentials session,
        int eventTopGroupId) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["event_top_group_id"] = eventTopGroupId
        };

    private static JsonObject FinishBody(
        SessionCredentials session,
        IReadOnlyList<int> enemyPositions) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray
            {
                new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }
            },
            ["enemies"] = new JsonArray(
                enemyPositions.Select(position =>
                    new JsonObject { ["pos"] = position, ["hp"] = 0 }).ToArray()),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject DeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = new JsonArray(
                Equipment(1),
                Equipment(2),
                Equipment(3),
                Equipment(4)),
            ["mercenary"] = null
        };

    private static JsonObject Equipment(int slot) =>
        new() { ["slot"] = slot, ["auth_id"] = 0 };

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol)
    {
        var uuid = $"database-event-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            "/api/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!.AsObject()["access_token"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.OK, (await protocol.PostEncryptedAsync(
            "/api/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken)).StatusCode);
        var login = await protocol.PostEncryptedAsync(
            "/api/user/login",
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

    private sealed class HistoricalEventReleaseStore(
        EventReleaseRevision revision,
        EventReleaseDeployment deployment) : IEventReleaseStore
    {
        public string ProviderName => "Historical";

        public Task InitializeAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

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
            Task.FromResult(revision.RevisionId == revisionId ? revision : null);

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
            Task.FromResult(deployment.IsCurrentAt(nowUtc) ? deployment : null);

        public Task<IReadOnlyList<EventReleaseRevision>> ListRevisionsAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<EventReleaseDeployment>> ListDeploymentHistoryAsync(
            CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static string FindCatalogPath()
    {
        foreach (var startingDirectory in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            for (var directory = new DirectoryInfo(startingDirectory); directory is not null; directory = directory.Parent)
            {
                var sourcePath = Path.Combine(
                    directory.FullName,
                    "src",
                    "LostFlag.Server",
                    "Content",
                    RecoveredEventCatalog.FileName);
                if (File.Exists(sourcePath))
                {
                    return sourcePath;
                }
            }
        }

        throw new FileNotFoundException($"Could not find {RecoveredEventCatalog.FileName}.");
    }

    private static string FindServerContentRoot() =>
        Directory.GetParent(Path.GetDirectoryName(FindCatalogPath())!)!.FullName;
}
