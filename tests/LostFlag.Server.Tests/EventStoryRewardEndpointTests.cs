using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class EventStoryRewardEndpointTests
{
    [Theory]
    [InlineData("/api", 30150001, 1, 0)]
    [InlineData("/api0000", 30130001, 3, 0)]
    [InlineData("/api", 30610004, 2, 18701)]
    [InlineData("/api0000", 30210025, 2, 10401)]
    [InlineData("/api0000", 30200001, 0, 0)]
    public async Task UnscheduledStoriesGrantNativeRewardsAndRefreshTheClient(
        string prefix, int episodeId, int rewardCount, int unitId)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = ArchiveFactory(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        await Advance(app, user, session.AccessToken);
        var before = await Assets(app, user);
        var response = await Finish(protocol, session, prefix, episodeId);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        Assert.Equal(rewardCount, body["rewards"]!.AsArray().Count);
        var after = await Assets(app, user);
        Assert.Equal(before.FreeCoin + (episodeId is 30150001 or 30210025 or 30610004 ? 50 : 0), after.FreeCoin);
        if (rewardCount > 0)
            Assert.Equal(after.FreeCoin.ToString(), body["user_deposit_amount"]!["free_coin"]!.ToString());
        if (episodeId == 30130001)
        {
            foreach (var id in new[] {4000803, 4000903, 4001003})
            {
                Assert.Equal(before.Items.SingleOrDefault(x => x.ItemId == id)?.Amount + 1 ?? 1,
                    after.Items.Single(x => x.ItemId == id).Amount);
                Assert.Contains(body["user_items"]!.AsArray(), x => x!["item_id"]!.ToString() == id.ToString());
            }
        }
        if (unitId > 0)
        {
            Assert.Contains(body["user_units"]!.AsArray(), x => x!["unit_id"]!.ToString() == unitId.ToString());
            Assert.True(await scope.CountAsync($"SELECT COUNT(*) FROM player_unit_skills WHERE user_id=@user_id AND unit_id={unitId};", user) >= 2);
        }
        var replay = await Finish(protocol, session, prefix, episodeId);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(body.ToJsonString(), protocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        Assert.Equal(after.FreeCoin, (await Assets(app, user)).FreeCoin);
        Assert.True((await app.Services.GetRequiredService<IStoryStore>().GetProgressAsync(user, episodeId, CancellationToken.None))!.IsCompleted);
        Assert.Equal(rewardCount > 0 ? 1 : 0, await Claims(scope, user));
    }

    [Theory]
    [InlineData("/api", "/user/preload")]
    [InlineData("/api0000", "/user/home")]
    public async Task PersistedReadStoriesAreBackfilledOnceWithoutUnreadOrSyntheticBattleRewards(string prefix, string route)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = ArchiveFactory(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId);
        await Advance(app, user, session.AccessToken);
        var stories = app.Services.GetRequiredService<IStoryStore>();
        foreach (var id in new[] {30010001, 30130001, 30610004, 30030002})
            await stories.SaveProgressAsync(user, id, 1, true, CancellationToken.None);
        await stories.SaveProgressAsync(user, 30150001, 1, false, CancellationToken.None);
        var before = await Assets(app, user);
        var response = await Post(route);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        var body = protocol.DecryptResponseBody(response, session.CryptoKey);
        var after = await Assets(app, user);
        Assert.Equal(before.FreeCoin + 100, after.FreeCoin);
        Assert.Contains(body["user_units"]!.AsArray(), x => x!["unit_id"]!.ToString() == "18701");
        Assert.Equal(after.FreeCoin.ToString(), body["user_deposit_amount"]!["free_coin"]!.ToString());
        Assert.Equal(3, await Claims(scope, user));
        Assert.Equal(HttpStatusCode.OK, (await Post(route)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Post(route == "/user/home" ? "/user/preload" : "/user/home")).StatusCode);
        Assert.Equal(after.FreeCoin, (await Assets(app, user)).FreeCoin);
        Assert.Equal(3, await Claims(scope, user));
        Assert.False((await stories.GetProgressAsync(user, 30150001, CancellationToken.None))!.IsCompleted);

        Task<ProtocolHttpResponse> Post(string suffix) => protocol.PostEncryptedAsync(prefix + suffix,
            session.CryptoKey, new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
    }

    [Fact]
    public async Task LegacyFirstEpisodeLedgerIsNotPaidAgainAndConcurrentFinishesPayOnce()
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = ArchiveFactory(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var user = long.Parse(session.UserId);
        await Advance(app, user, session.AccessToken);
        var assets = app.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        await assets.TransactAsync(new(user, "story_episode_reward:30010001:v1", "episode_finish:30010001:v1",
            "story_episode_reward", 30010001, [new(1002, 0, 50)], "[]", DateTimeOffset.UtcNow), CancellationToken.None);
        var before = await Assets(app, user);
        var legacy = await Finish(protocol, session, "/api", 30010001);
        Assert.Equal(HttpStatusCode.OK, legacy.StatusCode);
        Assert.Equal("1", protocol.DecryptResponseBody(legacy, session.CryptoKey)["rewards"]![0]!["is_skipped"]!.ToString());
        Assert.Equal(before.FreeCoin, (await Assets(app, user)).FreeCoin);
        var responses = await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(i => Finish(protocol, session, i % 2 == 0 ? "/api" : "/api0000", 30150001)));
        Assert.All(responses, r => Assert.True(r.StatusCode == HttpStatusCode.OK, r.Envelope.ToJsonString()));
        Assert.Equal(before.FreeCoin + 50, (await Assets(app, user)).FreeCoin);
        Assert.Equal(2, await Claims(scope, user));
        using var rebuilt = ArchiveFactory(scope);
        using var rebuiltClient = rebuilt.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await Finish(new ProtocolTestClient(rebuiltClient), session, "/api0000", 30150001)).StatusCode);
        Assert.Equal(0, await rebuilt.Services.GetRequiredService<PostgresLaunchEventStoryRewardStore>().ReconcileCompletedAsync(user, CancellationToken.None));
        Assert.Equal(before.FreeCoin + 50, (await Assets(rebuilt, user)).FreeCoin);
    }

    [Fact]
    public async Task FailureRollsBackAssetsUnitsProgressAndClaimAndAllowsRetry()
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = ArchiveFactory(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var user = long.Parse(session.UserId);
        await Advance(app, user, session.AccessToken);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("ALTER TABLE story_progress ADD CONSTRAINT test_story_failure CHECK(episode_id<>30610004);", connection);
        await command.ExecuteNonQueryAsync();
        var before = await Assets(app, user);
        await Assert.ThrowsAsync<PostgresException>(() => app.Services
            .GetRequiredService<PostgresLaunchEventStoryRewardStore>()
            .TryCompleteAsync(user, 30610004, true, CancellationToken.None));
        Assert.Equal(before.FreeCoin, (await Assets(app, user)).FreeCoin);
        Assert.Equal(0, await Claims(scope, user));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='story_episode_reward';", user));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=18701;", user));
        Assert.Null(await app.Services.GetRequiredService<IStoryStore>().GetProgressAsync(user, 30610004, CancellationToken.None));
        command.CommandText = "ALTER TABLE story_progress DROP CONSTRAINT test_story_failure;";
        await command.ExecuteNonQueryAsync();
        Assert.Equal(HttpStatusCode.OK, (await Finish(protocol, session, "/api", 30610004)).StatusCode);
        Assert.Equal(before.FreeCoin + 50, (await Assets(app, user)).FreeCoin);
    }

    [Fact]
    public async Task BackfillFailureRollsBackTheWholeBatchAndCanResume()
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = ArchiveFactory(scope);
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api");
        var user = long.Parse(session.UserId);
        await Advance(app, user, session.AccessToken);
        var stories = app.Services.GetRequiredService<IStoryStore>();
        foreach (var id in new[] {30150001, 30610004})
            await stories.SaveProgressAsync(user, id, 1, true, CancellationToken.None);
        await using var c = new NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var command = new NpgsqlCommand("""
            CREATE FUNCTION fail_story_backfill() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.episode_id=30610004 THEN RAISE EXCEPTION 'test failure'; END IF;
                RETURN NEW;
            END $$;
            CREATE TRIGGER test_story_backfill BEFORE INSERT OR UPDATE ON story_progress
                FOR EACH ROW EXECUTE FUNCTION fail_story_backfill();
            """, c);
        await command.ExecuteNonQueryAsync();
        var before = await Assets(app, user);
        var rewards = app.Services.GetRequiredService<PostgresLaunchEventStoryRewardStore>();
        await Assert.ThrowsAsync<PostgresException>(() => rewards.ReconcileCompletedAsync(user, CancellationToken.None));
        Assert.Equal(before.FreeCoin, (await Assets(app, user)).FreeCoin);
        Assert.Equal(0, await Claims(scope, user));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=18701;", user));
        command.CommandText = "DROP TRIGGER test_story_backfill ON story_progress;";
        await command.ExecuteNonQueryAsync();
        Assert.Equal(2, await rewards.ReconcileCompletedAsync(user, CancellationToken.None));
        Assert.Equal(before.FreeCoin + 100, (await Assets(app, user)).FreeCoin);
        Assert.Equal(2, await Claims(scope, user));
    }

    [Fact]
    public async Task ClosedArchiveAndUnknownEpisodesCannotReceiveRewards()
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = ArchiveFactory(scope).WithWebHostBuilder(b => b.UseSetting("Story:EnableEventStoryArchive", "false"));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, "/api0000");
        var user = long.Parse(session.UserId);
        await Advance(app, user, session.AccessToken);
        foreach (var id in new[] {30150001, 39999999})
            Assert.NotEqual(HttpStatusCode.OK, (await Finish(protocol, session, "/api0000", id)).StatusCode);
        Assert.Equal(0, await Claims(scope, user));
    }

    private static WebApplicationFactory<Program> ArchiveFactory(EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope scope) =>
        scope.CreateLaunchFactory(1, 101, []).WithWebHostBuilder(b =>
        {
            b.UseSetting("Events:EnablePublishedEvents", "false");
            b.UseSetting("Events:EnableReadOnlyEventTop", "false");
            b.UseSetting("Events:EnableEventStageBattles", "false");
            b.UseSetting("Events:EnableStaticDefinitionFallback", "false");
            b.UseSetting("Story:EnableEventStoryArchive", "true");
            b.UseSetting("Story:EnableAllEventStoryArchiveViewing", "true");
            b.UseSetting("Story:EnableDirectEventStoryArchiveViewing", "true");
            b.UseSetting("Story:EnableEventStoryArchiveBattles", "false");
        });

    private static Task Advance(WebApplicationFactory<Program> app, long user, string token) =>
        app.Services.GetRequiredService<IPlayerStore>().AdvanceIntroductionCheckpointAsync(user, token,
            TutorialProgression.CompatibilityInitialCheckpoint, CancellationToken.None);
    private static Task<PlayerAssetBalances> Assets(WebApplicationFactory<Program> app, long user) =>
        app.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None);
    private static Task<long> Claims(EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope scope, long user) =>
        scope.CountAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='launch_story/episode_finish';", user);
    private static Task<ProtocolHttpResponse> Finish(ProtocolTestClient protocol, SessionCredentials session, string prefix, int episodeId) =>
        protocol.PostEncryptedAsync(prefix + "/story/episode_finish", session.CryptoKey,
            new JsonObject { ["episode_id"] = episodeId.ToString() }, session.UserId, session.AccessToken, session.SessionId);
}
