using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresTotalWarMonthlyCalendarTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 6, 13, 9, 24, TimeSpan.Zero);
    private static readonly DateTimeOffset CompatibilityOrigin = new(2026, 4, 23, 13, 59, 59, TimeSpan.FromHours(9));
    private static readonly string[] TotalWarEventIds = ["701", "731", "761", "791", "821"];

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task MonthlyBoundaryKeepsOldExchangeAndNewCombatSeparateAndAssessmentPersists(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var resources = new CalendarResources();
        var clock = new TestClock();
        using var factory = scope.Factory(builder => Configure(builder, clock, resources));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, "7400");
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        AssertCalendarLoaded(factory.Services, "10001");
        foreach (var invalidId in new[] { 0, 6 })
            await Rejected("totalwar/top", War(invalidId), "invalid_totalwar_id");
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var missions = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var shops = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>();

        AssertOpened(await Ok("user/preload"), "701");
        clock.Now = Start.AddMonths(1).AddTicks(-1);
        AssertSelected(await Ok("totalwar/top", War(1)), 1, 3);
        var beforeEarlyAssessment = await Economy();
        await Rejected("totalwar/assess_kaleidoscope", War(1), "totalwar_assessment_not_open", "before-combat-end");
        Assert.Equal(beforeEarlyAssessment, await Economy());
        Assert.Equal(0, await ReceiptCount());

        clock.Now = Start.AddMonths(1);
        var resourceResponse = await protocol.PostEncryptedAsync(prefix + "/general/resource_packages", ProtocolCrypto.FixedKey,
            new JsonObject { ["package_type_ids"] = new JsonArray(new JsonObject { ["type"] = "1" }),
                ["package_versions"] = new JsonObject() }, session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, resourceResponse.StatusCode);
        var resourceBody = protocol.DecryptResponseBody(resourceResponse, ProtocolCrypto.FixedKey);
        Assert.Equal("740002", resourceBody["resource_version"]!.ToString());
        Assert.Equal("740002", resourceResponse.Envelope["header"]!["res_version"]!.ToString());
        Assert.Equal(3, resourceBody["packages"]!.AsArray().Count);
        Assert.All(resourceBody["packages"]!.AsArray(), p => Assert.Equal("10002", p!["package_version"]!.ToString()));
        foreach (var route in new[] { "user/preload", "user/home" })
        {
            var body = await Ok(route);
            AssertOpened(body, "701", "731");
            Assert.Equal("2", body["user_totalwar_status"]!["totalwar_id"]!.ToString());
        }
        AssertSelected(await EventTop(1), 1, 3);
        var newTop = await EventTop(2);
        AssertSelected(newTop, 2, 1);
        Assert.Equal(ProtocolTime.Format(CompatibilityOrigin + (clock.Now - Start)),
            newTop["totalwar_info"]!["current_event_phase_condition"]!["condition_time"]!.ToString());
        AssertSelected(await Ok("totalwar/top", War(1)), 1, 3);
        AssertSelected(await Ok("totalwar/top", War(2)), 2, 1);
        AssertSelected(await Ok("totalwar/top"), 2, 1);

        var listed = (await Ok("mission/list"))["missions"]!.AsObject()
            .SelectMany(pair => pair.Value!.AsArray()).Select(row => int.Parse(row!["mission_id"]!.ToString(), CultureInfo.InvariantCulture))
            .Where(id => missions.Missions.Any(m => m.MissionId == id && m.Mode == GameplayMode.TotalWar)).Order().ToArray();
        var periodTwo = catalog.TotalWar(2);
        var expectedRoots = missions.Missions.Where(m => m.Mode == GameplayMode.TotalWar &&
            m.PrerequisiteMissionId is null && SpecializedGameplayMissionCatalog.IsForTotalWar(m, periodTwo) &&
            SpecializedGameplayMissionCatalog.IsAvailable(m, Options(), clock.Now)).Select(m => m.MissionId).Order().ToArray();
        Assert.NotEmpty(expectedRoots);
        Assert.Equal(expectedRoots, listed);
        Assert.All(listed, id =>
        {
            var mission = missions.Missions.Single(m => m.MissionId == id);
            Assert.True(SpecializedGameplayMissionCatalog.IsForTotalWar(mission, periodTwo));
            Assert.False(SpecializedGameplayMissionCatalog.IsForTotalWar(mission, catalog.TotalWar(1)));
        });

        var oldStage = catalog.Phases(1).Single(p => p.EventPhase == 3).StageIds[0];
        var beforeBlockedCombat = await Economy();
        await Rejected("totalwar/battle_start", new JsonObject
            {
                ["totalwar_id"] = 1, ["event_phase"] = 3, ["stage_id"] = oldStage,
                ["deck"] = new JsonObject { ["deck_id"] = 1, ["positions"] = new JsonArray() }
            }, "specialized_event_unpublished", "old-start");
        await Rejected("totalwar/commit_score_skip", new JsonObject
            { ["totalwar_id"] = 1, ["event_phase"] = 3, ["skip_num"] = 1 }, "specialized_event_unpublished", "old-skip");
        await Rejected("totalwar/assess_kaleidoscope", War(2), "totalwar_assessment_not_open", "new-assess-too-early");
        Assert.Equal(beforeBlockedCombat, await Economy());
        Assert.NotEmpty((await Ok("totalwar/shop_list", War(1)))["shop"]!["items"]!.AsArray());

        // An empty board is intentional: the separate settlement suite covers
        // positive currency, while this checks the real persisted period receipt.
        var assessment = await Ok("totalwar/assess_kaleidoscope", War(1), "calendar-assess-1");
        Assert.Equal("1", assessment["user_totalwar_status"]!["totalwar_id"]!.ToString());
        Assert.Equal("50", assessment["user_totalwar_status"]!["status"]!.ToString());
        Assert.Equal(1, await ReceiptCount());
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id
                AND mode='totalwar' AND event_id=1 AND operation_id='calendar-assess-1'
                AND assessment_score=0 AND reward_amount=0 AND disposal_reward=0 AND disposed_count=0;
            """, session.Id));
        var settled = await Economy();
        Assert.True(JsonNode.DeepEquals(assessment, await Ok("totalwar/assess_kaleidoscope", War(1), "calendar-assess-1")));
        await Rejected("totalwar/assess_kaleidoscope", War(1), "kaleidoscope_already_assessed", "second-assessment");
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.True(JsonNode.DeepEquals(assessment, await Ok("totalwar/assess_kaleidoscope", War(1), "calendar-assess-1")));
        await Rejected("totalwar/assess_kaleidoscope", War(1), "kaleidoscope_already_assessed", "after-login-assessment");
        Assert.Equal(settled, await Economy());
        Assert.Equal(1, await ReceiptCount());
        Assert.NotEmpty((await Ok("totalwar/shop_list", War(1)))["shop"]!["items"]!.AsArray());

        clock.Now = Start.AddMonths(1).AddDays(7).AddTicks(-1);
        AssertSelected(await EventTop(1), 1, 3);
        await Ok("totalwar/shop_list", War(1));
        clock.Now = Start.AddMonths(1).AddDays(7);
        var expiredEconomy = await Economy();
        await Rejected("event/top", NativeEvent(1), "event_top_group_not_active");
        await Rejected("totalwar/top", War(1), "specialized_event_unpublished");
        await Rejected("totalwar/shop_list", War(1), "specialized_shop_not_published");
        await Rejected("totalwar/shop_buy_item", new JsonObject
        {
            ["totalwar_id"] = 1, ["totalwar_shop_item_id"] = shops.ForTotalWar(1).First().ShopItemId,
            ["purchase_num"] = 1
        }, "specialized_shop_not_published", "expired-shop");
        await Rejected("totalwar/assess_kaleidoscope", War(1), "specialized_event_unpublished", "expired-assessment");
        Assert.Equal(expiredEconomy, await Economy());
        Assert.Equal(1, await ReceiptCount());
        AssertSelected(await EventTop(2), 2, 2);
        await Ok("totalwar/shop_list", War(2));
        AssertOpened(await Ok("user/home"), "731");

        JsonObject NativeEvent(int period) => new()
        {
            ["user_id"] = session.Id, ["uuid"] = session.Uuid,
            ["event_top_group_id"] = catalog.TotalWar(period).EventGroupId * 100 + 1
        };
        Task<JsonObject> EventTop(int period) => Ok("event/top", NativeEvent(period));
        Task<long> ReceiptCount() => scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='totalwar';", session.Id);

        async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var response = await Send(route, body, operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, route + ": " + response.Envelope["error"]?.ToJsonString());
            AssertClock(response, clock);
            return protocol.DecryptResponseBody(response, session.Key);
        }
        Task<ProtocolHttpResponse> Send(string route, JsonObject? body, string? operation) => protocol.PostEncryptedAsync(
            prefix + "/" + route, session.Key, body ?? new JsonObject(), session.UserId, session.Token, session.SessionId, operationId: operation);
        async Task Rejected(string route, JsonObject body, string code, string? operation = null)
        {
            var response = await Send(route, body, operation);
            if (code == "totalwar_assessment_not_open")
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var error = response.Envelope["error"]!;
                Assert.Equal("4200", error["code"]!.ToString());
                Assert.Equal(code, error["reason"]!.ToString());
                Assert.Equal("50", Assert.Single(error["btns"]!.AsArray())!["type"]!.ToString());
                var window = TotalWarCalendar.Window(Options(), int.Parse(body["totalwar_id"]!.ToString(), CultureInfo.InvariantCulture));
                Assert.Contains(window.BattleEnd.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture), error["mes"]!.ToString());
                Assert.Contains("北京时间", error["mes"]!.ToString());
                Assert.Contains("本次未消耗跡形或改变神镜", error["mes"]!.ToString());
                Assert.Equal(code, protocol.DecryptResponseBody(response, session.Key)["lostflag_error_reason"]!.ToString());
                return;
            }
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(code, response.Envelope["error"]!["code"]!.ToString());
        }
        async Task<string> Economy()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT jsonb_build_object(
                    'assets',COALESCE((SELECT jsonb_agg(jsonb_build_array(assortment_type,asset_id,amount) ORDER BY assortment_type,asset_id) FROM player_asset_balances WHERE user_id=@user),'[]'),
                    'events',COALESCE((SELECT jsonb_agg(jsonb_build_array(event_group_id,event_point,total_event_point) ORDER BY event_group_id) FROM player_event_progress WHERE user_id=@user),'[]'),
                    'statuses',COALESCE((SELECT jsonb_agg(jsonb_build_array(totalwar_id,status,totalwar_point,total_totalwar_point,another_point,total_another_point) ORDER BY totalwar_id) FROM player_totalwar_statuses WHERE user_id=@user),'[]'),
                    'pieces',COALESCE((SELECT jsonb_agg(jsonb_build_array(auth_id,totalwar_id,status,is_locked,is_in_kaleidoscope,disposed_at) ORDER BY auth_id) FROM player_totalwar_pieces WHERE user_id=@user),'[]'),
                    'ledger',COALESCE((SELECT jsonb_agg(jsonb_build_array(source_key,assortment_type,asset_id,delta) ORDER BY source_key,assortment_type,asset_id) FROM player_asset_ledger WHERE user_id=@user),'[]'),
                    'receipts',COALESCE((SELECT jsonb_agg(jsonb_build_array(mode,event_id,operation_id,reward_amount,disposal_reward) ORDER BY mode,event_id) FROM player_kaleidoscope_assessments WHERE user_id=@user),'[]'))::text;
                """, connection);
            command.Parameters.AddWithValue("user", session.Id);
            return (string)(await command.ExecuteScalarAsync())!;
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FiveFullCalendarMonthsEndAfterFinalGraceAndNeverRepeat(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var resources = new CalendarResources();
        var clock = new TestClock();
        using var factory = scope.Factory(builder => Configure(builder, clock, resources));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client, "7400");
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();

        for (var period = 1; period <= 5; period++)
        {
            clock.Now = Start.AddMonths(period - 1);
            AssertSelected(await Ok("totalwar/top"), period, 1);
            var home = await Ok("user/home");
            AssertOpened(home, period == 1 ? [TotalWarEventIds[0]] : [TotalWarEventIds[period - 2], TotalWarEventIds[period - 1]]);
            AssertSelected(await EventTop(period), period, 1);
            clock.Now = Start.AddMonths(period).AddTicks(-1);
            AssertSelected(await EventTop(period), period, 3);
            clock.Now = Start.AddMonths(period);
            AssertSelected(await EventTop(period), period, 3);
            await Ok("totalwar/shop_list", War(period));
            var assessment = await Ok("totalwar/assess_kaleidoscope", War(period), "end-period-" + period);
            Assert.Equal(period.ToString(CultureInfo.InvariantCulture), assessment["user_totalwar_status"]!["totalwar_id"]!.ToString());
            Assert.Equal(1, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='totalwar' AND event_id={period};", session.Id));
        }

        clock.Now = Start.AddMonths(5).AddDays(7).AddTicks(-1);
        AssertOpened(await Ok("user/home"), "821");
        AssertSelected(await EventTop(5), 5, 3);
        foreach (var after in new[] { Start.AddMonths(5).AddDays(7), Start.AddMonths(12) })
        {
            clock.Now = after;
            foreach (var route in new[] { "user/home", "user/preload" })
            {
                var body = await Ok(route);
                AssertOpened(body);
                Assert.Null(body["totalwar_info"]);
                Assert.Null(body["user_totalwar_status"]);
            }
            var response = await protocol.PostEncryptedAsync(prefix + "/totalwar/top", session.Key,
                new JsonObject(), session.UserId, session.Token, session.SessionId);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("specialized_event_unpublished", response.Envelope["error"]!["code"]!.ToString());
        }
        Assert.Equal(5, await scope.ScalarAsync("SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='totalwar';", session.Id));

        Task<JsonObject> EventTop(int period) => Ok("event/top", new JsonObject
        {
            ["user_id"] = session.Id, ["uuid"] = session.Uuid,
            ["event_top_group_id"] = catalog.TotalWar(period).EventGroupId * 100 + 1
        });
        async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key,
                body ?? new JsonObject(), session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, route + ": " + response.Envelope["error"]?.ToJsonString());
            AssertClock(response, clock);
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private static GameplayPublicationOptions Options() => new()
    {
        EnforceWindow = true, EnableTotalWar = true, EnableTotalWarMonthlyCalendar = true,
        StartsAtUtc = Start, EndsAtUtc = Start.AddMonths(1), SequenceStartAtUtc = Start
    };

    [Fact]
    public async Task HalfMonthStocksResetWithoutErasingPurchasesAndQueuedExchangeCannotOutliveGrace()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var resources = new CalendarResources();
        var clock = new TestClock();
        using var factory = scope.Factory(builder => Configure(builder, clock, resources));
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client, "7400"), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        var offers = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>().ForTotalWar(1);
        var reset = offers.Single(o => o.ResetInSecondHalf && o.Limit == 1);
        var addition = offers.Single(o => o.SecondHalfOnly);
        await scope.ExecuteAsync("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user_id,70,20000,20000,NOW());", session.Id);
        var before = await List();
        Assert.DoesNotContain(before["shop"]!["items"]!.AsArray(), n => n!["id"]!.ToString() == addition.ShopItemId.ToString());
        await Buy(reset, "half-before");
        var half = Start + TimeSpan.FromTicks((Start.AddMonths(1) - Start).Ticks / 2);
        clock.Now = half.AddTicks(-1);
        Assert.Equal("1", Counter(await List(), reset));
        Assert.Equal("shop_purchase_limit", (await Assert.ThrowsAsync<ProtocolException>(() => Buy(reset, "half-exhausted"))).Code);
        clock.Now = half;
        var second = await List();
        Assert.Equal("0", Counter(second, reset));
        Assert.Contains(second["shop"]!["items"]!.AsArray(), n => n!["id"]!.ToString() == addition.ShopItemId.ToString());
        await Buy(reset, "half-after");
        Assert.Equal("1", Counter(await List(), reset));
        Assert.Equal(2, await scope.ScalarAsync($"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={reset.RewardType} AND asset_id={reset.EquipmentId};", session.Id));

        var expiry = Start.AddMonths(1).AddDays(7);
        clock.Now = expiry.AddTicks(-1);
        var points = await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id);
        await using var blocked = new NpgsqlConnection(scope.ConnectionString);
        await blocked.OpenAsync();
        await using var transaction = await blocked.BeginTransactionAsync();
        await PostgresPlayerAssetLock.AcquireAsync(blocked, transaction, session.Id, CancellationToken.None);
        var queued = Buy(addition, "expired-while-waiting");
        var waiting = false;
        try
        {
            for (var attempt = 0; attempt < 100; attempt++)
            {
                waiting = await scope.ScalarAsync("SELECT COUNT(*) FROM pg_stat_activity WHERE datname=current_database() AND wait_event_type='Lock' AND wait_event='advisory';", session.Id) > 0;
                if (waiting) break;
                await Task.Delay(20);
            }
            clock.Now = expiry;
        }
        finally { await transaction.RollbackAsync(); }
        Assert.Equal("specialized_shop_not_published", (await Assert.ThrowsAsync<ProtocolException>(() => queued)).Code);
        Assert.True(waiting, "The purchase must actually wait on the player lock before the boundary advances.");
        Assert.Equal(points, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id));

        Task<JsonObject> List() => flow.ExecuteAsync(session.StoreSession, "totalwar_shop_list", War(1), null, clock.Now, CancellationToken.None);
        Task<JsonObject> Buy(SpecializedGameplayShopOffer offer, string operation) => flow.ExecuteAsync(session.StoreSession,
            "totalwar_shop_buy_item", new JsonObject { ["totalwar_id"] = 1, ["totalwar_shop_item_id"] = offer.ShopItemId,
                ["purchase_num"] = 1 }, operation, clock.Now, CancellationToken.None);
        static string Counter(JsonObject response, SpecializedGameplayShopOffer offer) => response["shop"]!["user_limit_items"]!.AsArray()
            .Single(n => n!["totalwar_shop_item_id"]!.ToString() == offer.ShopItemId.ToString())!["count"]!.ToString();
    }

    private static void Configure(IWebHostBuilder builder, TestClock clock, CalendarResources resources)
    {
        builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
        builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
        builder.UseSetting("GameplayPublication:EnableTotalWarMonthlyCalendar", "true");
        builder.UseSetting("GameplayPublication:StartsAtUtc", Start.ToString("O"));
        builder.UseSetting("GameplayPublication:EndsAtUtc", Start.AddMonths(1).ToString("O"));
        builder.UseSetting("GameplayPublication:SequenceStartAtUtc", Start.ToString("O"));
        builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("LostFlag:CompatibilityServerTime", CompatibilityOrigin.ToString("O"));
        builder.UseSetting("LostFlag:ResourceVersion", "7400");
        builder.UseSetting("PublicBeta:ResourceVersion", "7400");
        builder.UseSetting("Resources:SnapshotPath", resources.Snapshot);
        builder.UseSetting("Resources:ContentRoot", resources.Root);
        builder.UseSetting("Resources:RequireSnapshot", "true");
        builder.UseSetting("Resources:ExpectedAvailablePackages", "3");
        builder.UseSetting("Resources:TotalWarCalendarManifestPath", resources.Manifest);
        builder.UseSetting("Resources:TotalWarCalendarManifestSha256", resources.Digest);
        builder.ConfigureServices(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
    }

    private static JsonObject War(int period) => new() { ["totalwar_id"] = period };
    private static void AssertSelected(JsonObject body, int period, int phase)
    {
        Assert.Equal(period.ToString(CultureInfo.InvariantCulture), body["user_totalwar_status"]!["totalwar_id"]!.ToString());
        Assert.Equal(phase.ToString(CultureInfo.InvariantCulture), body["totalwar_info"]!["event_phase"]!.ToString());
    }
    private static void AssertOpened(JsonObject body, params string[] expected) => Assert.Equal(expected.Order().ToArray(),
        body["opened_event_ids"]!.AsArray().Select(node => node!.ToString()).Where(TotalWarEventIds.Contains).Order().ToArray());
    private static void AssertClock(ProtocolHttpResponse response, TestClock clock)
    {
        Assert.Equal(ProtocolTime.Format(CompatibilityOrigin + (clock.Now - Start)), response.Envelope["header"]!["server_time"]!.ToString());
        Assert.Equal((740000 + TotalWarCalendar.ResourceEpoch(Options(), clock.Now)).ToString(CultureInfo.InvariantCulture),
            response.Envelope["header"]!["res_version"]!.ToString());
    }
    private static void AssertCalendarLoaded(IServiceProvider services, string version)
    {
        var catalog = services.GetRequiredService<ResourceCatalog>();
        Assert.True(catalog.SnapshotLoaded);
        var packages = catalog.GetDownloadPackages(false);
        Assert.Equal(new[] { "event_groups", "events", "totalwars" }, packages.Select(p => p.FileName).Order().ToArray());
        Assert.All(packages, p => Assert.Equal(version, p.PackageVersion));
    }
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class CalendarResources : IDisposable
    {
        private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "CalendarTests", Guid.NewGuid().ToString("N"));
        public string Root { get; } = Path.Combine(TempRoot, "totalwar-calendar-test-" + Guid.NewGuid().ToString("N"));
        public string Manifest => Path.Combine(Root, "calendar-manifest.json");
        public string Snapshot => Path.Combine(Root, "resource-snapshot.json");
        public string Digest { get; }

        public CalendarResources()
        {
            Directory.CreateDirectory(Root);
            var states = new JsonArray();
            for (var epoch = 0; epoch < 12; epoch++)
            {
                var packages = new JsonArray();
                var table = 0;
                foreach (var name in new[] { "events", "event_groups", "totalwars" })
                {
                    byte[] raw = [(byte)epoch, (byte)++table, 3];
                    var storage = $"packs/{epoch}/{name}.pack";
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(Root, storage))!);
                    File.WriteAllBytes(Path.Combine(Root, storage), raw);
                    packages.Add(JsonSerializer.SerializeToNode(new ResourcePackage
                    {
                        FileName = name, PackageVersion = (10000 + epoch).ToString(CultureInfo.InvariantCulture),
                        FilePath = "Master", PackageType = "1", PackageId = "0",
                        RemotePath = $"Master/{name}_{10000 + epoch}.pack", StoragePath = storage,
                        ArchiveMember = "fixture/files/dl/" + storage, FileSize = raw.Length,
                        FileHash = Convert.ToHexString(SHA512.HashData(raw)).ToLowerInvariant()
                    }));
                }
                states.Add(new JsonObject { ["epoch"] = epoch, ["resources"] = packages });
            }
            File.WriteAllText(Manifest, new JsonObject
            {
                ["scope"] = "totalwar-monthly-calendar/v1", ["format_version"] = 1,
                ["anchor_utc"] = Start, ["source_packages"] = states[0]!["resources"]!.DeepClone(), ["states"] = states
            }.ToJsonString());
            Digest = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Manifest))).ToLowerInvariant();
            File.WriteAllText(Snapshot, new JsonObject
            {
                ["format_version"] = 1, ["archive_sha256"] = new string('0', 64),
                ["counts"] = new JsonObject
                {
                    ["manifest_entries"] = 3, ["archive_pack_entries"] = 3,
                    ["verified_packages"] = 3, ["missing_packages"] = 0, ["unmatched_packages"] = 0
                },
                ["packages"] = states[0]!["resources"]!.DeepClone()
            }.ToJsonString());
        }
        public void Dispose()
        {
            var path = Path.GetFullPath(Root);
            if (!path.StartsWith(TempRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                    StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Calendar test resources escaped their temporary directory.");
            Directory.Delete(path, recursive: true);
        }
    }
}
