using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;
using Scope = LostFlag.Server.Tests.EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventLoginBonusEndpointTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task Retrospective28DayBonusesStopAndClosingMirrorsClaimOnceAcrossRebuild(string prefix)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var start = clock.Now;
        var group = Group(93);
        await using var scope = await Scope.CreateAsync();
        SessionCredentials session;
        long user;
        using (var factory = App(scope, group, clock))
        {
            await ScheduleRetrospective(factory, group, clock, start.AddDays(42));
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol,prefix);
            user = long.Parse(session.UserId,CultureInfo.InvariantCulture);
            for (var day = 0; day < 28; day++)
            {
                clock.Now = start.AddDays(day);
                await RefreshConcurrently(protocol,session,prefix);
            }
            var rows = await Deliveries(scope,user);
            Assert.Equal(112,rows.Count);
            foreach(var id in new[] {93001,93002})
            {
                var bonusRows = rows.Where(row=>row.BonusId==id).ToArray();
                Assert.Equal(56,bonusRows.Length);
                Assert.Equal(Enumerable.Range(1,28),bonusRows.Select(row=>row.Step).Distinct());
            }
            clock.Now = start.AddDays(41);
            await RefreshConcurrently(protocol,session,prefix);
            Assert.Equal(112,(await Deliveries(scope,user)).Count);
            clock.Now = start.AddDays(42);
            await RefreshConcurrently(protocol,session,prefix);
            Assert.Equal(114,(await Deliveries(scope,user)).Count);
        }
        using var rebuilt = App(scope,group,clock);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        await RefreshConcurrently(replay,session,prefix);
        var closingRows = (await Deliveries(scope,user)).Where(row=>row.BonusId==93003).ToArray();
        Assert.Equal(2,closingRows.Length);
        Assert.Equal(new long[] {31383,31384},closingRows.Select(row=>row.Reward.AnyId));
        var before = await rebuilt.Services.GetRequiredService<IPlayerEquipmentReader>().GetEquipmentsAsync(user,CancellationToken.None);
        var inbox = await Post(replay,session,prefix,"/presentbox/get_inbox_list",new JsonObject {["offset"]=0,["is_asc"]=0});
        var slots = closingRows.Select(row=>row.Slot).ToHashSet();
        var presents = replay.DecryptResponseBody(inbox,session.CryptoKey)["user_presents"]!.AsArray()
            .Where(node=>slots.Contains(int.Parse(node!["slot_id"]!.GetValue<string>(),CultureInfo.InvariantCulture))).ToArray();
        var claim = new JsonObject {["slots"]=new JsonArray(closingRows.Select(row=>(JsonNode)JsonValue.Create(row.Slot)!).ToArray()),
            ["posted_time_latest"]=presents.Select(node=>node!["posted_time"]!.GetValue<string>()).Order(StringComparer.Ordinal).Last()};
        var received = await Post(replay,session,prefix,"/presentbox/receive",claim,"retrospective-closing-claim");
        Assert.True(received.StatusCode==HttpStatusCode.OK,received.Envelope.ToJsonString());
        var after = await rebuilt.Services.GetRequiredService<IPlayerEquipmentReader>().GetEquipmentsAsync(user,CancellationToken.None);
        Assert.Equal(2,after.Count-before.Count);
        Assert.Equal(new[] {31383,31384},after.Where(item=>before.All(old=>old.AuthId!=item.AuthId)).Select(item=>item.EquipmentId).Order());
        var equipmentResponse = replay.DecryptResponseBody(received,session.CryptoKey)["user_equipments"]!.AsArray();
        Assert.Equal(2,equipmentResponse.Count);
        var balances = await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user,CancellationToken.None);
        Assert.DoesNotContain(balances.GrowthEquipments, item=>item.EquipmentId is 31383 or 31384);
        var again = await Post(replay,session,prefix,"/presentbox/receive",claim,"retrospective-closing-claim");
        Assert.Equal(HttpStatusCode.OK,again.StatusCode);
        Assert.Equal(replay.DecryptResponseBody(received,session.CryptoKey).ToJsonString(),replay.DecryptResponseBody(again,session.CryptoKey).ToJsonString());
        clock.Now = start.AddDays(53);
        await RefreshConcurrently(replay,session,prefix);
        Assert.Equal(114,(await Deliveries(scope,user)).Count);
    }

    [Theory]
    [InlineData("/api", "missed")]
    [InlineData("/api0000", "missed")]
    [InlineData("/api", "cancelled")]
    [InlineData("/api0000", "cancelled")]
    [InlineData("/api", "retired-deployment")]
    [InlineData("/api0000", "retired-deployment")]
    [InlineData("/api", "early-retirement")]
    [InlineData("/api0000", "early-retirement")]
    [InlineData("/api", "explicit-retirement")]
    [InlineData("/api0000", "explicit-retirement")]
    [InlineData("/api", "window-mismatch")]
    [InlineData("/api0000", "window-mismatch")]
    public async Task RetrospectiveClosingRequiresItsCompletedAuthorizedSchedule(string prefix,string problem)
    {
        var clock=new MutableClock(DateTimeOffset.UtcNow);
        var start=clock.Now;
        var group=Group(93);
        await using var scope=await Scope.CreateAsync();
        using var factory=App(scope,group,clock);
        var (deployment,content)=await ScheduleRetrospective(factory,group,clock,start.AddDays(7),problem);
        var contents=factory.Services.GetRequiredService<IContentReleaseStore>();
        if(problem=="retired-deployment")
            await factory.Services.GetRequiredService<IEventReleaseStore>().RetireAsync(
                deployment.DeploymentId,start.AddDays(1),CancellationToken.None);
        if(problem is "early-retirement" or "explicit-retirement")
            await contents.RetireAsync(content.RevisionId,"test-manual-retirement",
                start.AddDays(problem=="early-retirement"?1:7),CancellationToken.None);
        clock.Now=start.AddDays(7);
        using var client=factory.CreateClient();
        var protocol=new ProtocolTestClient(client);
        var session=await EstablishSessionAsync(protocol,prefix);
        await RefreshConcurrently(protocol,session,prefix);
        Assert.DoesNotContain(await Deliveries(scope,long.Parse(session.UserId,CultureInfo.InvariantCulture)),row=>row.BonusId==93003);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RetrospectiveClosingSurvivesNextScheduledActivityWithoutReopeningBattle(string prefix)
    {
        var clock=new MutableClock(DateTimeOffset.UtcNow);
        var start=clock.Now;
        var group=Group(93);
        await using var scope=await Scope.CreateAsync();
        using var factory=App(scope,group,clock);
        var (deployment,content)=await ScheduleRetrospective(factory,group,clock,start.AddDays(7));
        var contents=factory.Services.GetRequiredService<IContentReleaseStore>();
        var events=factory.Services.GetRequiredService<IEventReleaseStore>();
        var nextGroup=Group(65);
        var next=await events.CreateProtocolVerifiedRevisionAsync(65,start,CancellationToken.None,publishedStageIds:nextGroup.StageIds);
        await events.PublishAsync(next.RevisionId,deployment.EndsAtUtc,deployment.EndsAtUtc.AddDays(7),deployment.EndsAtUtc,CancellationToken.None);
        var source=content.Snapshot;
        var draft=await contents.CreateDraftAsync(new ContentReleaseSnapshot("after-retrospective",
            source.ClientRevision,source.MasterRevision,source.ResourceRevision,source.TranslationRevision,
            source.MainlineRevision,next.RevisionId.ToString("D"),source.GachaRevision,source.ShopRevision,
            source.MissionRevision,source.RewardRevision,source.TrainingRevision,source.PlayerGrowthRevision),
            "test-schedule",start,CancellationToken.None);
        await PrepareSchedule(contents,draft,deployment.EndsAtUtc,deployment.EndsAtUtc.AddDays(7),start);
        clock.Now=deployment.EndsAtUtc;
        await ((IContentReleaseScheduleStore)contents).ResolveScheduledAsync(()=>clock.Now,(_,_,_)=>Task.CompletedTask,CancellationToken.None);
        Assert.Equal(ContentReleaseState.Retired,(await contents.GetAsync(content.RevisionId,CancellationToken.None))!.State);
        Assert.Equal(65,(await events.GetCurrentAsync(clock.Now,CancellationToken.None))!.EventGroupId);
        await using(var connection=new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var transaction=await connection.BeginTransactionAsync();
            Assert.Null(await PostgresEventRewardExecution.AuthorizeAsync(connection,transaction,
                deployment.DeploymentId,deployment.RevisionId,93,content.RevisionId,clock,CancellationToken.None));
        }
        using var client=factory.CreateClient();
        var protocol=new ProtocolTestClient(client);
        var session=await EstablishSessionAsync(protocol,prefix);
        await RefreshConcurrently(protocol,session,prefix);
        var user=long.Parse(session.UserId,CultureInfo.InvariantCulture);
        Assert.Equal(2,(await Deliveries(scope,user)).Count(row=>row.BonusId==93003));
        clock.Now=deployment.EndsAtUtc.AddDays(11);
        var laterSession=await EstablishSessionAsync(protocol,prefix);
        Assert.DoesNotContain(await Deliveries(scope,long.Parse(laterSession.UserId,CultureInfo.InvariantCulture)),row=>row.BonusId==93003);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FollowupTreasureAndMultiRewardLoginDaysClaimAtomicallyAndReplayAcrossRebuild(string prefix)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var group = Group(65);
        await using var scope = await Scope.CreateAsync();
        SessionCredentials session;
        long user;
        JsonObject claim;
        string receipt;
        PlayerAssetBalances committed;
        using (var factory = App(scope, group, clock))
        {
            await Publish(factory, group, clock.Now, clock.Now);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await RefreshConcurrently(protocol, session, prefix);
            var bundle = (await Deliveries(scope, user)).Where(row => row.BonusId == 65002).ToArray();
            Assert.Equal(2, bundle.Length);
            Assert.All(bundle, row => { Assert.Equal(1, row.Step); Assert.Equal(1, row.Count); });
            Assert.Equal(2, bundle.Select(row => row.Slot).Distinct().Count());
            clock.Now = clock.Now.AddDays(1);
            await RefreshConcurrently(protocol, session, prefix);
            clock.Now = clock.Now.AddDays(1);
            await RefreshConcurrently(protocol, session, prefix);
            var rows = await Deliveries(scope, user);
            Assert.Equal(5, rows.Count);
            Assert.Equal(2, rows.Count(row => row.BonusId == 65002));
            var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
            var before = await assets.GetAssetsAsync(user, CancellationToken.None);
            var inbox = await Post(protocol, session, prefix, "/presentbox/get_inbox_list",
                new JsonObject { ["offset"] = 0, ["is_asc"] = 0 });
            Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
            var slots = rows.Select(row => row.Slot).ToHashSet();
            var presents = protocol.DecryptResponseBody(inbox, session.CryptoKey)["user_presents"]!.AsArray()
                .Where(item => slots.Contains(int.Parse(item!["slot_id"]!.GetValue<string>(), CultureInfo.InvariantCulture))).ToArray();
            Assert.Equal(5, presents.Length);
            claim = new JsonObject { ["slots"] = new JsonArray(rows.Select(row => (JsonNode)JsonValue.Create(row.Slot)!).ToArray()),
                ["posted_time_latest"] = presents.Select(item => item!["posted_time"]!.GetValue<string>()).Order(StringComparer.Ordinal).Last() };
            var received = await Post(protocol, session, prefix, "/presentbox/receive", claim, "followup-login-claim");
            Assert.True(received.StatusCode == HttpStatusCode.OK, received.Envelope.ToJsonString());
            var body = protocol.DecryptResponseBody(received, session.CryptoKey);
            Assert.NotEmpty(body["user_treasures"]!.AsArray());
            receipt = body.ToJsonString();
            committed = await assets.GetAssetsAsync(user, CancellationToken.None);
            foreach (var rewards in rows.GroupBy(row => (row.Reward.AnyType, row.Reward.AnyId)))
                Assert.Equal(Balance(before, rewards.Key.AnyType, rewards.Key.AnyId) + rewards.Sum(row => row.Reward.Amount),
                    Balance(committed, rewards.Key.AnyType, rewards.Key.AnyId));
        }
        using var rebuilt = App(scope, group, clock);
        using var rebuiltClient = rebuilt.CreateClient();
        var replayProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Post(replayProtocol, session, prefix, "/presentbox/receive", claim, "followup-login-claim");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(receipt, replayProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        await RefreshConcurrently(replayProtocol, session, prefix);
        Assert.Equal(5, (await Deliveries(scope, user)).Count);
        AssertAssetsEqual(committed, await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FollowupNativeSevenSecondHalfContinuesOnceBonusWithoutRedWhiteBonus(string prefix)
    {
        var clock = new MutableClock(DateTimeOffset.UtcNow);
        var first = Group(7);
        var second = Group(8);
        await using var scope = await Scope.CreateAsync();
        using var factory = App(scope, first, clock);
        var events = factory.Services.GetRequiredService<IEventReleaseStore>();
        var firstRevision = await events.CreateProtocolVerifiedRevisionAsync(7, clock.Now.AddMinutes(-10), CancellationToken.None,
            publishedStageIds: first.StageIds);
        var deployment = await events.PublishAsync(firstRevision.RevisionId, clock.Now, clock.Now.AddDays(7), clock.Now, CancellationToken.None);
        var contents = factory.Services.GetRequiredService<IContentReleaseStore>();
        await contents.PublishContentReleaseAsync("login-native-seven-first", firstRevision.RevisionId.ToString("D"), clock.Now,
            CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        for (var day = 1; day < 7; day++)
        {
            clock.Now = deployment.StartsAtUtc.AddDays(day);
            await RefreshConcurrently(protocol, session, prefix);
        }
        var before = await Deliveries(scope, user);
        Assert.Equal(7, before.Count(row => row.BonusId == 7002));
        Assert.DoesNotContain(before, row => row.BonusId is 7003 or 8001);
        clock.Now = deployment.EndsAtUtc;
        var revision = await events.CreateProtocolVerifiedRevisionAsync(8, clock.Now.AddMinutes(-1), CancellationToken.None,
            publishedStageIds: second.StageIds);
        await events.PublishAsync(revision.RevisionId, clock.Now, clock.Now.AddDays(7), clock.Now, CancellationToken.None);
        await contents.PublishContentReleaseAsync("login-native-seven-second", revision.RevisionId.ToString("D"), clock.Now,
            CancellationToken.None, rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        await RefreshConcurrently(protocol, session, prefix);
        var after = await Deliveries(scope, user);
        Assert.Equal(7, after.Count(row => row.BonusId == 7002));
        Assert.Equal(7, after.Count(row => row.BonusId == 7001));
        Assert.Single(after, row => row.BonusId == 7003);
        Assert.DoesNotContain(after, row => row.BonusId == 8001);
        await RefreshConcurrently(protocol, session, prefix);
        Assert.Equal(after.Count, (await Deliveries(scope, user)).Count);
    }
    public static IEnumerable<object[]> Cases => new[] { "/api", "/api0000" }
        .SelectMany(prefix => new[] { 1, 2, 3, 4, 5 }.Select(group => new object[] { prefix, group }));

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task PostgresPublishedLoginBonusesCrossFiveJstOnceLoopAndReachInboxAcrossRebuild(string prefix, int groupId)
    {
        // 04:59:59 JST; event login bonuses use the original 05:00 boundary.
        var start = new DateTimeOffset(2026, 9, 7, 19, 59, 59, TimeSpan.Zero);
        var clock = new MutableClock(start);
        var group = Group(groupId);
        await using var scope = await Scope.CreateAsync();
        SessionCredentials session;
        long user;
        JsonObject receiptBody;
        string receiptJson;
        PlayerAssetBalances claimedAssets;
        EventReleaseDeployment deployment;
        const string receiptOperation = "launch-login-receive";
        using (var factory = App(scope, group, clock))
        {
            deployment = await Publish(factory, group, start.AddDays(-20), start);
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
            Assert.Equal(groupId == 5 ? 2 : 1, (await Deliveries(scope, user)).Count);
            await RefreshConcurrently(protocol, session, prefix);
            // The first preload lazily creates the unrelated flower-card account and
            // grants its defaults. Capture the stable baseline after that bootstrap,
            // before checking that later refreshes do not auto-claim event mail.
            var initialAssets = await assets.GetAssetsAsync(user, CancellationToken.None);
            Assert.Equal(groupId == 5 ? 2 : 1, (await Deliveries(scope, user)).Count);

            clock.Now = start.AddSeconds(1);
            await RefreshConcurrently(protocol, session, prefix);
            Assert.Equal(groupId == 5 ? 4 : 2, (await Deliveries(scope, user)).Count);
            for (var day = 2; day < 8; day++)
            {
                clock.Now = start.AddSeconds(1).AddDays(day - 1);
                session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
            }
            var rows = await Deliveries(scope, user);
            var normal = rows.Where(r => r.BonusId == groupId * 1000 + 1).ToArray();
            Assert.Equal(new[] { 1, 2, 3, 4, 5, 6, 7, 1 }, normal.Select(r => r.Step));
            Assert.Equal(Enumerable.Range(1, 8), normal.Select(r => r.Count));
            Assert.Equal(new DateOnly(2026, 9, 7), normal[0].Day);
            Assert.Equal(new DateOnly(2026, 9, 8), normal[1].Day);
            var catalog = LaunchEventLoginBonusCatalog.Load();
            foreach (var row in rows)
                Assert.Equal(catalog.Bonuses.Single(b => b.Id == row.BonusId).Rewards[row.Step - 1], row.Reward);
            if (groupId == 5)
            {
                var special = rows.Where(r => r.BonusId == 5004).ToArray();
                Assert.Equal(new[] { 1, 2, 3, 4, 5 }, special.Select(r => r.Step));
                Assert.All(special, row => Assert.Equal(new LaunchMissionReward(2201, 2006501, 10), row.Reward));
            }
            AssertAssetsEqual(initialAssets, await assets.GetAssetsAsync(user, CancellationToken.None));

            var inbox = await Post(protocol, session, prefix, "/presentbox/get_inbox_list",
                new JsonObject { ["offset"] = 0, ["is_asc"] = 0 });
            Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);
            var allPresents = protocol.DecryptResponseBody(inbox, session.CryptoKey)["user_presents"]!.AsArray();
            var slots = rows.Select(r => r.Slot).ToHashSet();
            var presents = allPresents.Where(p => slots.Contains(int.Parse(p!["slot_id"]!.GetValue<string>(), CultureInfo.InvariantCulture))).ToArray();
            Assert.Equal(rows.Count, presents.Length);
            receiptBody = new JsonObject
            {
                ["slots"] = new JsonArray(rows.Select(r => (JsonNode)JsonValue.Create(r.Slot)!).ToArray()),
                ["posted_time_latest"] = presents.Select(p => p!["posted_time"]!.GetValue<string>()).Order(StringComparer.Ordinal).Last()
            };
            var receipt = await Post(protocol, session, prefix, "/presentbox/receive", receiptBody, receiptOperation);
            Assert.True(receipt.StatusCode == HttpStatusCode.OK, receipt.Envelope.ToJsonString());
            receiptJson = protocol.DecryptResponseBody(receipt, session.CryptoKey).ToJsonString();
            claimedAssets = await assets.GetAssetsAsync(user, CancellationToken.None);
            foreach (var reward in rows.GroupBy(r => (r.Reward.AnyType, r.Reward.AnyId)))
                Assert.Equal(Balance(initialAssets, reward.Key.AnyType, reward.Key.AnyId) + reward.Sum(r => r.Reward.Amount),
                    Balance(claimedAssets, reward.Key.AnyType, reward.Key.AnyId));
        }
        using var rebuilt = App(scope, group, clock);
        using var rebuiltClient = rebuilt.CreateClient();
        var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
        var replay = await Post(rebuiltProtocol, session, prefix, "/presentbox/receive", receiptBody.DeepClone().AsObject(), receiptOperation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(receiptJson, rebuiltProtocol.DecryptResponseBody(replay, session.CryptoKey).ToJsonString());
        var fresh = await ReauthenticateAsync(rebuiltProtocol, prefix, session.DeviceUuid);
        await RefreshConcurrently(rebuiltProtocol, fresh, prefix);
        Assert.Equal(groupId == 5 ? 13 : 8, (await Deliveries(scope, user)).Count);
        AssertAssetsEqual(claimedAssets, await rebuilt.Services.GetRequiredService<IPlayerAssetReader>().GetAssetsAsync(user, CancellationToken.None));
        await rebuilt.Services.GetRequiredService<IEventReleaseStore>().RetireAsync(deployment.DeploymentId, clock.Now, CancellationToken.None);
        clock.Now = clock.Now.AddDays(1);
        await ReauthenticateAsync(rebuiltProtocol, prefix, fresh.DeviceUuid);
        // Even a stale in-flight deployment object cannot grant after retirement.
        Assert.Equal(0, await rebuilt.Services.GetRequiredService<PostgresLaunchEventLoginBonusStore>()
            .DeliverAsync(user, deployment, clock.Now, LaunchEventMissionCatalog.BusinessDate(clock.Now), CancellationToken.None));
        Assert.Equal(groupId == 5 ? 13 : 8, (await Deliveries(scope, user)).Count);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PostgresLoginBonusRequiresMatchingReleaseAndStopsAtExpiredSchedule(string prefix)
    {
        var now = new DateTimeOffset(2026, 9, 7, 12, 0, 0, TimeSpan.Zero);
        var clock = new MutableClock(now);
        var group = Group(5);
        await using var scope = await Scope.CreateAsync();
        using var factory = App(scope, group, clock);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var user = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        Assert.Empty(await Deliveries(scope, user));
        var deployment = await Publish(factory, group, now.AddDays(-20).AddSeconds(1), now, includeReward: false);
        await RefreshConcurrently(protocol, session, prefix);
        Assert.Empty(await Deliveries(scope, user));
        var releases = factory.Services.GetRequiredService<IContentReleaseStore>();
        var oldRelease = await releases.PublishContentReleaseAsync(
            "login-matching-release", deployment.RevisionId.ToString("D"), now, CancellationToken.None,
            rewardRevision: RewardReleaseCatalog.LaunchRevision, missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        await RefreshConcurrently(protocol, session, prefix);
        Assert.Equal(5001, Assert.Single(await Deliveries(scope, user)).BonusId);
        clock.Now = now.AddSeconds(1);
        await RefreshConcurrently(protocol, session, prefix);
        Assert.Equal(new[] { 5001, 5004 }, (await Deliveries(scope, user)).Select(r => r.BonusId));
        // A missed week advances one login step, never backfills missed-day mail.
        clock.Now = clock.Now.AddDays(7);
        session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        var rows = await Deliveries(scope, user);
        Assert.Equal(4, rows.Count);
        Assert.All(rows.GroupBy(r => r.BonusId), bonus => Assert.Equal(new[] { 1, 2 }, bonus.Select(r => r.Step)));
        var assets = factory.Services.GetRequiredService<IPlayerAssetReader>();
        var balancesBeforeExpiry = await assets.GetAssetsAsync(user, CancellationToken.None);
        var scheduled = await releases.CreateRollbackDraftAsync(
            oldRelease.RevisionId, "login-scheduled-release", "login-expiry-test", clock.Now, CancellationToken.None);
        await releases.AdvanceAsync(scheduled.RevisionId, ContentReleaseState.Imported,
            "login-expiry-test", clock.Now, null, null, CancellationToken.None);
        await releases.AdvanceAsync(scheduled.RevisionId, ContentReleaseState.ResourceComplete,
            "login-expiry-test", clock.Now, new ContentReleaseEvidence("login-expiry/resources", clock.Now),
            null, CancellationToken.None);
        await releases.AdvanceAsync(scheduled.RevisionId, ContentReleaseState.ProtocolVerified,
            "login-expiry-test", clock.Now, null, new ContentReleaseEvidence("login-expiry/protocol", clock.Now),
            CancellationToken.None);
        var schedules = (IContentReleaseScheduleStore)releases;
        // Deliberately retain a longer activity deployment than the content window.
        // Store-level fixture setup bypasses the normal exact-window publication gate.
        await schedules.ScheduleAsync(new ContentReleaseSchedule(
            scheduled.RevisionId, clock.Now.AddSeconds(1), now.AddDays(8), clock.Now, "login-expiry-test"),
            (_, _) => Task.CompletedTask, CancellationToken.None);
        clock.Now = clock.Now.AddSeconds(1);
        var activated = await schedules.ResolveScheduledAsync(
            () => clock.Now, (_, _, _) => Task.CompletedTask, CancellationToken.None);
        Assert.Equal(scheduled.RevisionId, activated.Revision!.RevisionId);
        Assert.False(activated.ActivityExpired);
        var snapshots = factory.Services.GetRequiredService<ContentReleaseRequestSnapshotAccessor>();
        // The content schedule has expired even though the activity deployment was
        // accidentally left active for another twenty-two days.
        clock.Now = now.AddDays(8);
        var expired = await factory.Services.GetRequiredService<ContentReleaseRequestSnapshotResolver>()
            .ResolveAsync(CancellationToken.None);
        Assert.True(expired.ActivityExpired);
        Assert.Equal(scheduled.RevisionId, expired.Revision!.RevisionId);
        Assert.Equal(deployment.DeploymentId, (await factory.Services.GetRequiredService<IEventReleaseStore>()
            .GetCurrentAsync(clock.Now, CancellationToken.None))!.DeploymentId);
        snapshots.Current = expired;
        try
        {
            await factory.Services.GetRequiredService<LaunchEventLoginBonusService>()
                .DeliverAsync(user, CancellationToken.None);
        }
        finally
        {
            snapshots.Current = null;
        }
        Assert.Equal(4, (await Deliveries(scope, user)).Count);
        AssertAssetsEqual(
            balancesBeforeExpiry,
            await assets.GetAssetsAsync(user, CancellationToken.None));
        await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        Assert.Equal(4, (await Deliveries(scope, user)).Count);
    }

    private static WebApplicationFactory<Program> App(Scope scope, LaunchEventStageGroup group, TimeProvider clock) =>
        scope.CreateLaunchFactory(group.EventGroupId, group.EventTopGroupId, group.Stages.Select(s => s.StageId).ToArray())
            .WithWebHostBuilder(builder =>
            {
                if (group.EventGroupId > 5)
                {
                    builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-followup-events-740.json");
                    builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-followup-v1.json");
                }
                builder.UseSetting("Events:EnableStaticDefinitionFallback", "false");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<TimeProvider>();
                    services.AddSingleton(clock);
                });
            });

    private static async Task<EventReleaseDeployment> Publish(WebApplicationFactory<Program> factory,
        LaunchEventStageGroup group, DateTimeOffset startsAt, DateTimeOffset now, bool includeReward = true)
    {
        var events = factory.Services.GetRequiredService<IEventReleaseStore>();
        var revision = await events.CreateProtocolVerifiedRevisionAsync(group.EventGroupId, now.AddMinutes(-10), CancellationToken.None,
            publishedStageIds: group.Stages.Select(s => s.StageId).ToArray());
        var publishedAt = now.AddMinutes(-5) < startsAt ? startsAt : now.AddMinutes(-5);
        var deployment = await events.PublishAsync(revision.RevisionId, startsAt, now.AddDays(30), publishedAt, CancellationToken.None);
        await factory.Services.GetRequiredService<IContentReleaseStore>().PublishContentReleaseAsync(
            $"login-{group.EventGroupId}", revision.RevisionId.ToString("D"), now.AddMinutes(-1), CancellationToken.None,
            rewardRevision: includeReward ? RewardReleaseCatalog.LaunchRevision : RewardReleaseCatalog.Revision,
            missionRevision: LaunchEventMissionCatalog.ReleaseRevision);
        return deployment;
    }

    private static async Task<(EventReleaseDeployment Deployment,ContentReleaseRevision Content)> ScheduleRetrospective(
        WebApplicationFactory<Program> factory,LaunchEventStageGroup group,MutableClock clock,DateTimeOffset end,string? problem=null)
    {
        var start=clock.Now;
        var events=factory.Services.GetRequiredService<IEventReleaseStore>();
        var revision=await events.CreateProtocolVerifiedRevisionAsync(93,start.AddMinutes(-20),CancellationToken.None,publishedStageIds:group.StageIds);
        var deployment=await events.PublishAsync(revision.RevisionId,start,end,start,CancellationToken.None);
        var contents=factory.Services.GetRequiredService<IContentReleaseStore>();
        var baseline=await contents.PublishContentReleaseAsync("retrospective-baseline",revision.RevisionId.ToString("D"),
            start.AddMinutes(-20),CancellationToken.None,rewardRevision:RewardReleaseCatalog.LaunchRevision,
            missionRevision:LaunchEventMissionCatalog.ReleaseRevision);
        var draft=await contents.CreateRollbackDraftAsync(baseline.RevisionId,"retrospective-scheduled",
            "test-schedule",start.AddMinutes(-10),CancellationToken.None);
        var schedule=await PrepareSchedule(contents,draft,start,problem=="window-mismatch"?end.AddDays(1):end,start.AddMinutes(-10));
        var scheduling=(IContentReleaseScheduleStore)contents;
        if(problem=="cancelled") await scheduling.CancelScheduleAsync(schedule.RevisionId,"test-cancel",start.AddMinutes(-1),CancellationToken.None);
        if(problem is "missed" or "cancelled") return (deployment,draft);
        var activated=await scheduling.ResolveScheduledAsync(()=>clock.Now,(_,_,_)=>Task.CompletedTask,CancellationToken.None);
        return (deployment,activated.Revision!);
    }

    private static async Task<ContentReleaseSchedule> PrepareSchedule(IContentReleaseStore contents,ContentReleaseRevision draft,
        DateTimeOffset start,DateTimeOffset end,DateTimeOffset at)
    {
        await contents.AdvanceAsync(draft.RevisionId,ContentReleaseState.Imported,"test-schedule",at,null,null,CancellationToken.None);
        await contents.AdvanceAsync(draft.RevisionId,ContentReleaseState.ResourceComplete,"test-schedule",at,
            new ContentReleaseEvidence("test-schedule/resources",at),null,CancellationToken.None);
        await contents.AdvanceAsync(draft.RevisionId,ContentReleaseState.ProtocolVerified,"test-schedule",at,null,
            new ContentReleaseEvidence("test-schedule/protocol",at),CancellationToken.None);
        return await ((IContentReleaseScheduleStore)contents).ScheduleAsync(new ContentReleaseSchedule(draft.RevisionId,start,end,at,"test-schedule"),
            (_,_)=>Task.CompletedTask,CancellationToken.None);
    }

    private static async Task RefreshConcurrently(ProtocolTestClient protocol, SessionCredentials session, string prefix)
    {
        var responses = await Task.WhenAll(new[] { "/user/home", "/user/preload", "/user/home" }
            .Select(route => Post(protocol, session, prefix, route, new JsonObject())));
        Assert.All(responses, response => Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString()));
    }

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SessionCredentials session, string prefix,
        string route, JsonObject body, string? operation = null) => protocol.PostEncryptedAsync(prefix + route, session.CryptoKey,
            body, session.UserId, session.AccessToken, session.SessionId, operationId: operation);

    private static async Task<List<Delivery>> Deliveries(Scope scope, long user)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            SELECT d.login_bonus_id,d.business_date,d.step,d.delivery_count,d.slot_id,
                   p.assortment_type,p.asset_id,p.amount
            FROM launch_event_login_deliveries d JOIN player_present_inbox p ON p.slot_id=d.slot_id
            WHERE d.user_id=@user ORDER BY d.login_bonus_id,d.delivery_count,d.reward_index;
            """, connection);
        command.Parameters.AddWithValue("user", user);
        await using var reader = await command.ExecuteReaderAsync();
        var result = new List<Delivery>();
        while (await reader.ReadAsync())
            result.Add(new(reader.GetInt32(0), reader.GetFieldValue<DateOnly>(1), reader.GetInt32(2), reader.GetInt32(3),
                reader.GetInt32(4), new(reader.GetInt32(5), reader.GetInt64(6), reader.GetInt64(7))));
        return result;
    }

    private static long Balance(PlayerAssetBalances assets, int type, long id) => type switch
    {
        1002 => assets.FreeCoin,
        1101 => assets.OrdinaryCoin,
        1030 => assets.SkillPoints,
        2201 or 2202 => assets.Items.Where(i => i.ItemId == id).Sum(i => i.Amount),
        2501 => assets.GrowthEquipments.Where(e => e.EquipmentId == id).Sum(e => e.Amount),
        10201 => assets.RuinAssets.Where(asset => asset.AssortmentType == type && asset.AssetId == id).Sum(asset => asset.Amount),
        _ => throw new InvalidOperationException($"Unexpected login reward {type}/{id}")
    };

    private static void AssertAssetsEqual(PlayerAssetBalances expected, PlayerAssetBalances actual) =>
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(expected), System.Text.Json.JsonSerializer.Serialize(actual));

    private static LaunchEventStageGroup Group(int groupId)
    {
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrEmpty(configured) && File.Exists(Path.Combine(configured, "LostFlag.sln")))
            return LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(configured, "src", "LostFlag.Server", "Content"),
                groupId > 5 ? "launch-event-stage-closure-followup-v1.json" : LaunchEventStageCatalog.FileName)
                .Groups.Single(g => g.EventGroupId == groupId);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "LostFlag.sln")))
                return LaunchEventStageCatalog.LoadFromContentRoot(Path.Combine(dir.FullName, "src", "LostFlag.Server", "Content"),
                    groupId > 5 ? "launch-event-stage-closure-followup-v1.json" : LaunchEventStageCatalog.FileName)
                    .Groups.Single(g => g.EventGroupId == groupId);
        throw new DirectoryNotFoundException();
    }

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed record Delivery(int BonusId, DateOnly Day, int Step, int Count, int Slot, LaunchMissionReward Reward);
}
