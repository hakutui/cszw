using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresRuinKeyExchangeEntryTests
{
    private static readonly int[] Groups = [53, 57, 61, 65, 66, 69, 71, 72, 74, 75, 77, 78, 80, 81, 83, 84, 87, 88, 91, 92];
    private static readonly DateTimeOffset Now = new(2026, 10, 8, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CatalogContainsTheTwentyRecoveredNativeRootEntries()
    {
        var catalog = RuinKeyExchangeEntryCatalog.LoadEmbedded();
        Assert.Equal(Groups, catalog.Entries.Select(entry => entry.EventGroupId));
        Assert.Equal(new RuinKeyShopCatalog().Offers.Select(offer => offer.EventGroupId), Groups);
        foreach (var entry in catalog.Entries)
        {
            Assert.Same(entry, catalog.FindByTopGroup(entry.EventTopGroupId));
            Assert.Equal(entry.EventGroupId * 10 + 1, entry.EventId);
            Assert.Equal(entry.EventGroupId * 100 + 1, entry.EventTopGroupId);
            Assert.False(string.IsNullOrWhiteSpace(entry.BackgroundImagePath));
            Assert.False(string.IsNullOrWhiteSpace(entry.BgmPath));
        }
        Assert.Equal(0, catalog.FindByTopGroup(7401)!.ChapterId);
        Assert.Equal(new RuinKeyExchangeEntry(57, 571, 5701, 305700,
            "Background/900000571/bg_900000571.png", "4001"), catalog.FindByTopGroup(5701));
        Assert.Equal(new RuinKeyExchangeEntry(66, 661, 6601, 0,
            "Background/900000021/bg_900000021.png", "5009"), catalog.FindByTopGroup(6601));
        Assert.Equal(307800, catalog.FindByTopGroup(9201)!.ChapterId);
        Assert.Null(catalog.FindByTopGroup(101));
        Assert.Null(catalog.FindByTopGroup(5302));
        Assert.Null(catalog.FindByTopGroup(0));
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("count")]
    [InlineData("group")]
    [InlineData("root")]
    [InlineData("top")]
    [InlineData("chapter")]
    [InlineData("background")]
    [InlineData("bgm")]
    [InlineData("switching")]
    [InlineData("published")]
    public void CatalogRejectsAnIncompleteOrChangedNativeSchema(string mutation)
    {
        using var stream = typeof(EventTopFlowService).Assembly.GetManifestResourceStream(RuinKeyExchangeEntryCatalog.ResourceName)!;
        using var reader = new StreamReader(stream);
        var root = JsonNode.Parse(reader.ReadToEnd())!.AsObject();
        var entry = root["entries"]![0]!;
        switch (mutation)
        {
            case "revision": root["revision"] = "unverified"; break;
            case "count": root["entries"]!.AsArray().RemoveAt(0); break;
            case "group": entry["eventGroupId"] = 54; break;
            case "root": entry["eventId"] = 532; break;
            case "top": entry["eventTopGroupId"] = 0; break;
            case "chapter": entry["chapterId"] = 0; break;
            case "background": entry["backgroundImagePath"] = ""; break;
            case "bgm": entry["bgmPath"] = ""; break;
            case "switching": entry["eventTopSwitching"]!["chapter_id"] = "1"; break;
            case "published": root["publication"]!["battlesPublished"] = true; break;
        }
        Assert.Throws<InvalidOperationException>(() => RuinKeyExchangeEntryCatalog.Load(System.Text.Encoding.UTF8.GetBytes(root.ToJsonString())));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AllNativeEntriesReturnExactResourcesAndPersistedPointsWithoutPlayerWrites(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => Configure(builder));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        foreach (var group in Groups.Take(Groups.Length - 1))
            await scope.ExecuteAsync($"INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) " +
                $"VALUES(@user_id,{group},{1000 + group},{2000 + group},NOW());", session.Id);
        var decks = await factory.Services.GetRequiredService<PostgresSpecializedDeckStore>().ReadAsync(session.Id, CancellationToken.None);
        var before = await Snapshot(scope, session.Id);
        var catalog = factory.Services.GetRequiredService<RuinKeyExchangeEntryCatalog>();
        foreach (var entry in catalog.Entries)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/event/top", session.Key,
                TopBody(session, entry.EventTopGroupId), session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.Key);
            Assert.Equal("0", body["is_first_time"]!.GetValue<string>());
            Assert.Equal("0", body["is_epilogue_read"]!.GetValue<string>());
            Assert.Equal("0", body["is_view_limit_skill"]!.GetValue<string>());
            Assert.Equal(entry.EventId.ToString(CultureInfo.InvariantCulture), Assert.Single(body["join_event_ids"]!.AsArray())!.GetValue<string>());
            Assert.Empty(body["user_stages"]!.AsArray());
            Assert.Equal(entry.BackgroundImagePath, body["event_top_switching"]!["bg_image_path"]!.GetValue<string>());
            Assert.Equal(entry.BgmPath, body["event_top_switching"]!["bgm_path"]!.GetValue<string>());
            Assert.Equal(entry.ChapterId.ToString(CultureInfo.InvariantCulture), body["event_top_switching"]!["chapter_id"]!.GetValue<string>());
            var progress = Assert.Single(body["user_events"]!.AsArray())!;
            Assert.Equal(entry.EventGroupId.ToString(), progress["event_group_id"]!.GetValue<string>());
            Assert.Equal((entry.EventGroupId == Groups[^1] ? 0 : 1000 + entry.EventGroupId).ToString(), progress["event_point"]!.GetValue<string>());
            Assert.Equal((entry.EventGroupId == Groups[^1] ? 0 : 2000 + entry.EventGroupId).ToString(), progress["total_event_point"]!.GetValue<string>());
            Assert.Null(body["raid_jackpot_info"]);
            Assert.Null(body["raid_ranking_info"]);
            Assert.Null(body["totalwar_info"]);
            Assert.Null(body["user_totalwar_status"]);
            Assert.Null(body["user_totalwar_kaleidoscope"]);
            Assert.Empty(body["user_totalwar_pieces"]!.AsArray());
            Assert.Empty(body["user_totalwar_stages"]!.AsArray());
            Assert.Empty(body["user_totalwar_stage_deck_infos"]!.AsArray());
            Assert.True(JsonNode.DeepEquals(SpecializedDeckFlowService.BuildRaidGroups(decks), body["user_raid_decks"]));
            Assert.True(JsonNode.DeepEquals(SpecializedDeckFlowService.BuildTotalWarDecks(decks), body["user_totalwar_decks"]));
            Assert.True(JsonNode.DeepEquals(SpecializedDeckFlowService.BuildTotalWarSettings(decks), body["user_totalwar_deck_settings"]));
        }
        Assert.Equal(before, await Snapshot(scope, session.Id));
    }

    [Theory]
    [InlineData("disabled", "event_top_disabled")]
    [InlineData("unconfigured", "event_top_unpublished")]
    [InlineData("future", "event_top_unpublished")]
    [InlineData("expired", "event_top_unpublished")]
    [InlineData("flag-off", "event_top_unpublished")]
    [InlineData("storage", "event_top_ruin_storage_unavailable")]
    public async Task ActualPublicationAndPostgresStorageAreRequired(string scenario, string code)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            Configure(builder, readOnly: scenario != "disabled");
            if (scenario == "storage")
                builder.ConfigureTestServices(services => services.RemoveAll<PostgresRuinInventoryStore>());
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var player = (await factory.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(session.Id, CancellationToken.None))!;
        var publication = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        if (scenario == "unconfigured") publication.EnforceWindow = false;
        if (scenario == "flag-off") publication.EnableRuin = false;
        if (scenario == "future") { publication.StartsAtUtc = Now.AddDays(1); publication.EndsAtUtc = publication.StartsAtUtc.AddMonths(1); }
        if (scenario == "expired") { publication.EndsAtUtc = Now; publication.StartsAtUtc = Now.AddMonths(-1); }
        var error = await Assert.ThrowsAsync<ProtocolException>(() => factory.Services.GetRequiredService<EventTopFlowService>()
            .TopAsync(Request(player, session, TopBody(session, 5301)), CancellationToken.None));
        Assert.Equal(code, error.Code);
        var ids = await factory.Services.GetRequiredService<OpenedEventIdsProjectionService>().BuildAsync(CancellationToken.None);
        if (scenario != "disabled") Assert.DoesNotContain("531", ids.Select(node => node!.GetValue<string>()));
    }

    [Fact]
    public async Task UnknownForgedLegacyEventAndStageRequestsRemainRejected()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => Configure(builder, ordinaryEvent: true));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var player = (await factory.Services.GetRequiredService<IPlayerStore>().GetByUserIdAsync(session.Id, CancellationToken.None))!;
        var flow = factory.Services.GetRequiredService<EventTopFlowService>();
        foreach (var id in new[] { 5302, 202 })
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => flow.TopAsync(
                Request(player, session, TopBody(session, id)), CancellationToken.None));
            Assert.Equal("event_top_group_not_active", error.Code);
        }
        var forged = TopBody(session, 5301);
        forged["uuid"] = session.Uuid + "-forged";
        Assert.Equal("invalid_event_top_identity", (await Assert.ThrowsAsync<ProtocolException>(() => flow.TopAsync(
            Request(player, session, forged), CancellationToken.None))).Code);
        var malformed = TopBody(session, 5301);
        malformed["event_group_id"] = 53;
        Assert.Equal("invalid_event_top_body", (await Assert.ThrowsAsync<ProtocolException>(() => flow.TopAsync(
            Request(player, session, malformed), CancellationToken.None))).Code);
        var unauthorized = Request(player, session, TopBody(session, 5301));
        unauthorized = unauthorized with { Header = new ProtocolHeader { AccessToken = session.Token, SessionId = session.SessionId + "-forged" } };
        Assert.Equal("unauthorized", (await Assert.ThrowsAsync<ProtocolException>(() => flow.TopAsync(unauthorized, CancellationToken.None))).Code);
        var stage = new JsonObject
        {
            ["user_id"] = session.Id, ["uuid"] = session.Uuid, ["stage_id"] = 5002101,
            ["deck"] = new JsonArray(), ["prologue_unit_id"] = 101
        };
        var rejected = await protocol.PostEncryptedAsync("/api/quest/battle_start", session.Key,
            stage, session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        Assert.Equal("battle_capture_pending", rejected.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM battle_tickets WHERE user_id=@user_id;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SortieIncludesTheActiveOrdinaryEventAlongsideRaidAndTotalWar(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => Configure(builder, ordinaryEvent: true, ordinaryBattles: true));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var publication = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        publication.EnableRaid = true;
        publication.EnableTotalWar = true;
        publication.EnableRuin = false;
        var flow = factory.Services.GetRequiredService<OpenedEventIdsProjectionService>();
        var before = await flow.BuildAsync(CancellationToken.None);
        var originalIds = before.Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal(new[] { "161", "701", "11" }, originalIds);
        publication.EnableRuin = true;
        var ids = (await flow.BuildAsync(CancellationToken.None)).Select(node => node!.GetValue<string>()).ToArray();
        Assert.Equal(originalIds, ids);

        // The native Home banner sends its own top-group ID. Opening it,
        // visiting an archive shop or receiving any common response must keep
        // the active ordinary event in PlaySelect's cached list.
        foreach (var topId in new[] { 101, 5301, 5701 })
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/event/top", session.Key,
                TopBody(session, topId), session.UserId, session.Token, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = protocol.DecryptResponseBody(response, session.Key);
            Assert.Equal(originalIds, body["opened_event_ids"]!.AsArray().Select(node => node!.ToString()));
            Assert.Equal((topId / 100 * 10 + 1).ToString(), body["join_event_ids"]![0]!.ToString());
        }
        var shop = await protocol.PostEncryptedAsync(prefix + "/shop/list", session.Key,
            new JsonObject { ["shop_categories"] = new JsonArray("5") },
            session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, shop.StatusCode);
        var shopBody = protocol.DecryptResponseBody(shop, session.Key);
        Assert.Equal(originalIds, shopBody["opened_event_ids"]!.AsArray().Select(node => node!.ToString()));
        Assert.Equal(Groups.Length, shopBody["event_shop"]!["items"]!.AsArray().Count(item =>
            int.Parse(item!["id"]!.ToString()) is >= 940400000 and < 940400100));

        publication.EnableRaid = publication.EnableTotalWar = false;
        Assert.Equal(new[] { "11" }, (await flow.BuildAsync(CancellationToken.None))
            .Select(node => node!.GetValue<string>()));
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task ExchangeOnlyPeriodRemainsReachableWithThreeCombatEntries(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => Configure(builder, ordinaryEvent: true, ordinaryBattles: true));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var p = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        p.EnableRaid = true; p.EnableTotalWar = true;
        p.EnableRaidMonthlyCalendar = true; p.EnableTotalWarMonthlyCalendar = true;
        p.RaidSequenceStartAtUtc = Now.AddDays(-15); p.RaidFirstBattleEndAtUtc = null;
        p.SequenceStartAtUtc = Now.AddMonths(-1).AddDays(-1);
        var flow = factory.Services.GetRequiredService<OpenedEventIdsProjectionService>();
        var ids = (await flow.BuildAsync(CancellationToken.None)).Select(n => n!.ToString()).ToArray();
        Assert.Contains("161", ids); Assert.Contains("731", ids); Assert.Contains("11", ids);
        Assert.Contains("701", ids); Assert.Equal(ids.Length, ids.Distinct().Count());
        var response = await protocol.PostEncryptedAsync(prefix + "/user/home", session.Key,
            new JsonObject { ["user_id"] = session.Id, ["uuid"] = session.Uuid },
            session.UserId, session.Token, session.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(protocol.DecryptResponseBody(response, session.Key)["opened_event_ids"]!.AsArray(),
            node => node!.ToString() == "701");
        p.SequenceStartAtUtc = Now.AddMonths(-1).AddDays(-8);
        Assert.DoesNotContain("701", (await flow.BuildAsync(CancellationToken.None)).Select(n => n!.ToString()));
    }

    private static void Configure(IWebHostBuilder builder, bool readOnly = true, bool ordinaryEvent = false,
        bool ordinaryBattles = false)
    {
        builder.UseSetting("Events:EnableReadOnlyEventTop", readOnly.ToString());
        builder.UseSetting("Events:EnablePublishedEvents", "true");
        builder.UseSetting("Events:EnableEventStageBattles", ordinaryBattles.ToString());
        builder.UseSetting("Ruin:EnableExploration", "true");
        builder.UseSetting("GameplayPublication:EnforceWindow", "true");
        builder.UseSetting("GameplayPublication:EnableRuin", "true");
        builder.UseSetting("GameplayPublication:StartsAtUtc", Now.AddDays(-1).ToString("O"));
        builder.UseSetting("GameplayPublication:EndsAtUtc", Now.AddDays(-1).AddMonths(1).ToString("O"));
        builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(new FixedClock()));
        if (!ordinaryEvent) return;
        if (ordinaryBattles)
        {
            builder.UseSetting("Events:RecoveredCatalogFileName", "recovered-events-740-master-candidate-v2.json");
            builder.UseSetting("Events:LaunchStageClosureFileName", "launch-event-stage-closure-v1.json");
            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            for (var index = 0; index < 15; index++)
                builder.UseSetting($"Events:Definitions:0:PublishedStageIds:{index}",
                    (5001101 + index).ToString(CultureInfo.InvariantCulture));
        }
        builder.UseSetting("Events:EnableStaticDefinitionFallback", "true");
        builder.UseSetting("Events:ScheduleTime", Now.ToString("O"));
        builder.UseSetting("Events:Definitions:0:EventGroupId", "1");
        builder.UseSetting("Events:Definitions:0:EventTopGroupId", "101");
        builder.UseSetting("Events:Definitions:0:Key", "ruin-entry-test-ordinary");
        builder.UseSetting("Events:Definitions:0:Template", "StoryEvent");
        builder.UseSetting("Events:Definitions:0:StartsAt", Now.AddDays(-1).ToString("O"));
        builder.UseSetting("Events:Definitions:0:EndsAt", Now.AddDays(-1).AddMonths(1).ToString("O"));
        builder.UseSetting("Events:Definitions:0:Enabled", "true");
    }

    private static JsonObject TopBody(SupportTestSession session, int topId) => new()
    {
        ["user_id"] = session.Id, ["uuid"] = session.Uuid, ["event_top_group_id"] = topId
    };

    private static ProtocolRequest Request(PlayerRecord player, SupportTestSession session, JsonObject body) => new(
        new ProtocolHeader { UserId = session.UserId, AccessToken = session.Token, SessionId = session.SessionId },
        body, true, session.Key, player);

    private static async Task<string[]> Snapshot(MercenarySupportTestScope scope, long userId)
    {
        string[] tables = ["players", "player_asset_balances", "player_asset_transactions", "player_event_progress",
            "player_stage_progress", "player_unit_battle_win_counts", "story_progress", "battle_tickets", "battle_reward_ledger",
            "player_ruin_battles", "player_ruin_progress", "player_ruin_explorations", "player_synonyms", "player_treasures", "player_artifact_modules"];
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        var snapshot = new List<string>();
        foreach (var table in tables)
        {
            await using var command = new NpgsqlCommand($"SELECT COALESCE(jsonb_agg(to_jsonb(t) ORDER BY to_jsonb(t)::text),'[]'::jsonb)::text FROM {table} t WHERE user_id=@user_id;", connection);
            command.Parameters.AddWithValue("user_id", userId);
            snapshot.Add((string)(await command.ExecuteScalarAsync())!);
        }
        return snapshot.ToArray();
    }

    private sealed class FixedClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
