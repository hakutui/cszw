using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventStageContinuationRegressionTests(LostFlagFactory factory) :
    IClassFixture<LostFlagFactory>
{
    private const string Prefix = "/api0000";
    private const int EventGroupId = 1;
    private const int EventTopGroupId = 101;
    private const int FirstStageId = 5001101;
    private const int SecondStageId = 5001102;
    private const int FirstEpisodeId = 30010001;
    private const int FirstExhibitionEpisodeId = 30010002;
    private const int FourthEpisodeId = 30010004;

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task FirstBattleAloneOpensSecondStageAcrossNavigationAndRelogin(
        string prefix, bool hasLaterStoryProgress)
    {
        using var eventFactory = CreateEventFactory();
        using var client = eventFactory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var group = eventFactory.Services.GetRequiredService<RecoveredEventCatalog>()
            .Groups.Single(candidate => candidate.EventGroupId == EventGroupId);
        var firstStage = group.Stages.Single(stage => stage.StageId == FirstStageId);
        var secondStage = group.Stages.Single(stage => stage.StageId == SecondStageId);
        await PublishEventAsync(eventFactory, group);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        Assert.NotNull(await eventFactory.Services.GetRequiredService<IPlayerStore>()
            .AdvanceIntroductionCheckpointAsync(userId, session.AccessToken,
                TutorialProgression.CompatibilityInitialCheckpoint, CancellationToken.None));
        var stories = eventFactory.Services.GetRequiredService<IStoryStore>();
        if (hasLaterStoryProgress)
        {
            // Reproduce the reported account: later stories read, episode four absent.
            foreach (var episodeId in new[] { 30010008, 30010016 })
                await stories.SaveProgressAsync(userId, episodeId, 1, true, CancellationToken.None);
        }
        var beforeStories = await stories.ListProgressAsync(userId, CancellationToken.None);
        Assert.DoesNotContain(beforeStories, entry => entry.EpisodeId == FourthEpisodeId);
        AssertStageProjection(await ReadEventTopAsync(protocol, session), (FirstStageId, false));
        var stillLocked = await PostAsync(protocol, session, "/quest/battle_start",
            EventBattleStartBody(session, secondStage));
        Assert.Equal(HttpStatusCode.BadRequest, stillLocked.StatusCode);
        Assert.Equal("battle_start_stage_locked", stillLocked.Envelope["error"]!["code"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.OK, (await PostAsync(protocol, session,
            "/quest/battle_start", EventBattleStartBody(session, firstStage))).StatusCode);
        var finish = await PostAsync(protocol, session,
            "/quest/battle_finish", EventBattleFinishBody(session, firstStage));
        Assert.Equal(HttpStatusCode.OK, finish.StatusCode);
        var finishBody = protocol.DecryptResponseBody(finish, session.CryptoKey);
        Assert.Equal(["5001102"], finishBody["released_stage_ids"]!.AsArray()
            .Select(id => id!.GetValue<string>()));
        var replay = await PostAsync(protocol, session,
            "/quest/battle_finish", EventBattleFinishBody(session, firstStage));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(finishBody.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        AssertStageProjection(await ReadEventTopAsync(protocol, session),
            (FirstStageId, true), (SecondStageId, false));

        var relogged = await ReloginAsync(protocol, session);
        Assert.Equal(session.UserId, relogged.UserId);
        AssertStageProjection(await ReadEventTopAsync(protocol, relogged),
            (FirstStageId, true), (SecondStageId, false));
        foreach (var route in new[] { "/user/preload", "/user/home" })
        {
            var response = await PostAsync(protocol, relogged, route, new JsonObject());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            AssertStageProjection(await ReadEventTopAsync(protocol, relogged),
                (FirstStageId, true), (SecondStageId, false));
        }
        Assert.Equal(beforeStories, await stories.ListProgressAsync(userId, CancellationToken.None));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(protocol, relogged,
            "/quest/battle_start", EventBattleStartBody(relogged, secondStage))).StatusCode);
    }

    private WebApplicationFactory<Program> CreateEventFactory() =>
        factory.WithWebHostBuilder(
            builder =>
            {
                builder.UseSetting("Runtime:Tier", "PublicBeta");
                builder.UseSetting("PublicBeta:Enabled", "true");
                builder.UseSetting("PublicBeta:RequirePublishedContentRelease", "true");
                builder.UseSetting("Resources:RequireNativeCombatClosure", "false");
                builder.UseSetting("Quest:EnablePublishedStages", "true");
                builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
                builder.UseSetting("Quest:EnableBattleStartBridge", "true");
                builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
                builder.UseSetting("Quest:EnableBattleSettlement", "true");
                builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
                builder.UseSetting("Story:EnableEventStoryArchive", "true");
                builder.UseSetting("Story:EnableDirectEventStoryArchiveViewing", "true");
                builder.UseSetting("Story:EnableEventStoryArchiveBattles", "false");
                builder.UseSetting("Events:EnablePublishedEvents", "true");
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
                builder.UseSetting("Events:EnableEventStageBattles", "true");
                builder.UseSetting(
                    "Events:RecoveredCatalogFileName",
                    "recovered-events-740-master-candidate-v2.json");
                builder.UseSetting(
                    "Events:LaunchStageClosureFileName",
                    "launch-event-stage-closure-v1.json");
                builder.ConfigureTestServices(services =>
                {
                    // This protocol test does not exercise account-registration gifts.
                    // Avoid the baseline identity/presentbox singleton construction cycle.

                });
            });

    private static async Task PublishEventAsync(
        WebApplicationFactory<Program> eventFactory,
        RecoveredEventGroup group)
    {
        var now = DateTimeOffset.UtcNow;
        var releases = eventFactory.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await releases.CreateProtocolVerifiedRevisionAsync(
            group.EventGroupId,
            now.AddMinutes(-10),
            CancellationToken.None,
            publishedStageIds: group.Stages.Select(stage => stage.StageId).ToArray(),
            publishedExhibitionStageIds: [],
            publishedEpisodeIds: group.Episodes.Select(episode => episode.EpisodeId).ToArray());
        await releases.PublishAsync(
            revision.RevisionId,
            now.AddHours(-1),
            now.AddHours(1),
            now.AddMinutes(-5),
            CancellationToken.None);
        await eventFactory.Services.GetRequiredService<IContentReleaseStore>()
            .PublishContentReleaseAsync(
                "event-stage-continuation-regression",
                revision.RevisionId.ToString("D"),
                now.AddMinutes(-20),
                CancellationToken.None);
    }

    private static async Task<JsonObject> ReadEventTopAsync(
        ProtocolTestClient protocol,
        Session session)
    {
        var response = await PostAsync(
            protocol,
            session,
            "/event/top",
            new JsonObject
            {
                ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                ["uuid"] = session.DeviceUuid,
                ["event_top_group_id"] = EventTopGroupId
            });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return protocol.DecryptResponseBody(response, session.CryptoKey);
    }

    private static void AssertStageProjection(
        JsonObject top,
        params (int StageId, bool IsCleared)[] expected)
    {
        var stages = top["user_stages"]!.AsArray()
            .Select(stage => stage!.AsObject())
            .ToArray();
        Assert.Equal(
            expected.Select(item => item.StageId.ToString(CultureInfo.InvariantCulture)),
            stages.Select(stage => stage["stage_id"]!.GetValue<string>()));
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.Equal("1", stages[index]["is_opened"]!.GetValue<string>());
            Assert.Equal(
                expected[index].IsCleared ? "1" : "0",
                stages[index]["is_cleared"]!.GetValue<string>());
        }
    }

    private static JsonObject EventBattleStartBody(
        Session session,
        RecoveredEventStage stage) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = stage.StageId,
            ["deck"] = new JsonArray(
                DeckPosition(1, 101),
                DeckPosition(3, 201)),
            ["prologue_unit_id"] = 101
        };

    private static JsonObject EventBattleFinishBody(
        Session session,
        RecoveredEventStage stage) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 288, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 201, ["pos"] = 3, ["hp"] = 336, ["life"] = 0 }),
            ["enemies"] = new JsonArray(
                stage.EnemyDeck.Slots
                    .Where(slot => slot.EnemyId > 0)
                    .Select(slot => (JsonNode)new JsonObject { ["pos"] = slot.Slot, ["hp"] = 0 })
                    .ToArray()),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject ExhibitionBattleStartBody(
        Session session,
        RecoveredExhibitionStage battle) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["stage_id"] = battle.ExhibitionStageId,
            ["prologue_unit_id"] = battle.PrologueUnitId,
            ["deck"] = new JsonArray(
                battle.FixedRoster.Select(
                    unit => (JsonNode)new JsonObject
                    {
                        ["pos"] = unit.Position,
                        ["unit_id"] = unit.UnitId,
                        ["mercenary"] = null,
                        ["equipments"] = EmptyEquipmentSlots()
                    }).ToArray())
        };

    private static JsonObject ExhibitionBattleFinishBody(
        Session session,
        RecoveredExhibitionStage battle) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["uuid"] = session.DeviceUuid,
            ["battle_result_type"] = 1,
            ["elapsed_time"] = 1,
            ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(
                battle.FixedRoster.Select(
                    unit => (JsonNode)new JsonObject
                    {
                        ["unit_id"] = unit.UnitId,
                        ["pos"] = unit.Position,
                        ["hp"] = 1,
                        ["life"] = 0
                    }).ToArray()),
            ["enemies"] = new JsonArray(
                battle.EnemyPositions.Select(
                    position => (JsonNode)new JsonObject { ["pos"] = position, ["hp"] = 0 })
                    .ToArray()),
            ["summoned_units"] = new JsonArray()
        };

    private static JsonObject DeckPosition(int position, int unitId) =>
        new()
        {
            ["pos"] = position,
            ["unit_id"] = unitId,
            ["equipments"] = EmptyEquipmentSlots(),
            ["mercenary"] = null
        };

    private static JsonArray EmptyEquipmentSlots() =>
        new(
            Enumerable.Range(1, 4)
                .Select(slot => (JsonNode)new JsonObject { ["slot"] = slot, ["auth_id"] = 0 })
                .ToArray());

    private static Task<ProtocolHttpResponse> FinishEpisodeAsync(
        ProtocolTestClient protocol,
        Session session,
        int episodeId) =>
        PostAsync(
            protocol,
            session,
            "/story/episode_finish",
            new JsonObject { ["episode_id"] = episodeId });

    private static Task<ProtocolHttpResponse> PostAsync(
        ProtocolTestClient protocol,
        Session session,
        string route,
        JsonObject body) =>
        protocol.PostEncryptedAsync(
            session.Prefix + route,
            session.CryptoKey,
            body,
            session.UserId,
            session.AccessToken,
            session.SessionId);

    private static async Task<Session> EstablishSessionAsync(ProtocolTestClient protocol, string prefix)
    {
        var uuid = $"event-continuation-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            prefix + "/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = authBody["user_id"]!.GetValue<string>();
        var cryptoKey = authBody["crypto_key"]!.GetValue<string>();
        var accessToken = auth.Envelope["header"]!["access_token"]!.GetValue<string>();

        Assert.Equal(
            HttpStatusCode.OK,
            (await protocol.PostEncryptedAsync(
                prefix + "/user/create",
                ProtocolCrypto.FixedKey,
                new JsonObject { ["uuid"] = uuid },
                userId,
                accessToken)).StatusCode);
        return await LoginAsync(protocol, userId, cryptoKey, accessToken, uuid, prefix);
    }

    private static async Task<Session> ReloginAsync(
        ProtocolTestClient protocol,
        Session current)
    {
        var auth = await protocol.PostEncryptedAsync(
            current.Prefix + "/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = current.DeviceUuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var body = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        Assert.Equal(current.UserId, body["user_id"]!.GetValue<string>());
        return await LoginAsync(
            protocol,
            current.UserId,
            body["crypto_key"]!.GetValue<string>(),
            auth.Envelope["header"]!["access_token"]!.GetValue<string>(),
            current.DeviceUuid, current.Prefix);
    }

    private static async Task<Session> LoginAsync(
        ProtocolTestClient protocol,
        string userId,
        string cryptoKey,
        string accessToken,
        string uuid,
        string prefix)
    {
        var login = await protocol.PostEncryptedAsync(
            prefix + "/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new Session(
            userId,
            cryptoKey,
            login.Envelope["header"]!["access_token"]!.GetValue<string>(),
            loginBody["user_login"]!["session_id"]!.GetValue<string>(),
            uuid, prefix);
    }

    private sealed record Session(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid,
        string Prefix);
}
