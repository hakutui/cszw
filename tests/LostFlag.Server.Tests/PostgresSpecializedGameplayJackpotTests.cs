using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSpecializedGameplayJackpotTests
{
    [Theory]
    [InlineData("/api", 1, "1")]
    [InlineData("/api0000", 1, "1")]
    [InlineData("/api", 2, "0")]
    [InlineData("/api0000", 2, "0")]
    public async Task RaidWithoutJackpotDoesNotPublishAnActiveMissingRewardsBanner(
        string prefix, int raidId, string completed)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:RaidId", raidId.ToString());
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:EnableRaidMonthlyCalendar", "false");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            var start = DateTimeOffset.UtcNow.AddDays(-1);
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            builder.UseSetting("Events:EnablePublishedEvents", "true");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ledgerBefore = await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        foreach (var route in new[] { "raid/top", "event/top" })
        {
            var body = new JsonObject { ["user_id"] = session.Id, ["uuid"] = session.Uuid };
            if (route == "event/top") body["event_top_group_id"] = raidId == 1 ? 1601 : 2001;
            var response = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key,
                body, session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK, response.Envelope.ToJsonString());
            var top = protocol.DecryptResponseBody(response, session.Key);
            if (raidId == 1 && route == "event/top")
                Assert.Equal("Background/600000160/bg_600000160.png",
                    top["event_top_switching"]!["bg_image_path"]!.GetValue<string>());
            var info = top["raid_jackpot_info"]!.AsObject();
            Assert.Equal(completed, info["is_final_lottery_completed"]!.GetValue<string>());
            Assert.Equal("0", info["is_applied_next_lottery"]!.GetValue<string>());
            Assert.Equal("0", info["next_lottery_count"]!.GetValue<string>());
            Assert.Empty(info["achieved_step_infos"]!.AsArray());
            Assert.Empty(top["unchecked_user_raid_jackpot_results"]!.AsArray());
        }
        Assert.Equal(ledgerBefore, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        if (raidId == 1)
            Assert.Equal(0, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM specialized_jackpot_global_status WHERE mode='raid' AND event_id=1;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task StartupPublishesNativeEventIdsAndRemovesThemWhenTheMonthCloses(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PublicationClock { Now = DateTimeOffset.UtcNow };
        var start = clock.Now;
        using var factory = scope.Factory(builder =>
        {
            SelectEvents(builder);
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            builder.UseSetting("Events:EnablePublishedEvents", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var initial = await Read("user/preload");
        Assert.Single(initial["game_settings"]!.AsArray(), setting =>
            setting!["key_category"]!.GetValue<string>() == "max_view_digits_totalwar_score"
            && setting["key_id"]!.GetValue<string>() == "0"
            && setting["value"]!.GetValue<string>() == "4");
        Assert.Equal("0", initial["achieved_max_level"]!.GetValue<string>());
        Assert.Equal(new[] { "1", "10", "50" }, initial["game_settings"]!.AsArray()
            .Where(setting => setting!["key_category"]!.GetValue<string>() == "raid_battle_possible_level")
            .OrderBy(setting => int.Parse(setting!["key_id"]!.GetValue<string>()))
            .Select(setting => setting!["value"]!.GetValue<string>()));
        Assert.Single(initial["game_settings"]!.AsArray(), setting =>
            setting!["key_category"]!.GetValue<string>() == "max_num_raid_battle_ticket"
            && setting["value"]!.GetValue<string>() == "9999");
        var raidEvent = await protocol.PostEncryptedAsync($"{prefix}/event/top", session.Key,
            new JsonObject { ["user_id"] = session.Id, ["uuid"] = session.Uuid,
                ["event_top_group_id"] = 9401 }, session.UserId, session.Token, session.SessionId);
        Assert.True(raidEvent.StatusCode == System.Net.HttpStatusCode.OK, raidEvent.Envelope.ToJsonString());
        Assert.Equal("0", protocol.DecryptResponseBody(raidEvent, session.Key)["achieved_max_level"]!.GetValue<string>());
        // Monthly publication starts at the first chronological Total War;
        // Raid keeps its explicit selection. Home banners own ordinary events.
        Assert.Equal(new[] { "941", "701" }, initial["opened_event_ids"]!.AsArray()
            .Select(id => id!.GetValue<string>()));
        Assert.True(JsonNode.DeepEquals(initial["opened_event_ids"], (await Read("user/home"))["opened_event_ids"]));
        // The native common-response constructor initializes omitted IDs to [].
        // Every successful response replaces the cached list used by the bottom tab.
        var nativeCachedIds = initial["opened_event_ids"]!.DeepClone();
        foreach (var route in new[] { "raid/top", "totalwar/top", "treasure/list", "user/home", "raid/top" })
        {
            var body = await Read(route);
            nativeCachedIds = body["opened_event_ids"]?.DeepClone() ?? new JsonArray();
            Assert.True(JsonNode.DeepEquals(initial["opened_event_ids"], nativeCachedIds));
            if (route == "totalwar/top") Assert.NotNull(body["totalwar_info"]);
            if (route is "raid/top" or "user/home") Assert.Equal("0", body["achieved_max_level"]!.GetValue<string>());
        }
        clock.Now = start.AddMonths(1);
        foreach (var route in new[] { "user/preload", "user/home", "treasure/list" })
            Assert.Empty((await Read(route))["opened_event_ids"]!.AsArray());

        async Task<JsonObject> Read(string route)
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key,
                new JsonObject(), session.UserId, session.Token, session.SessionId);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData(0, "1", "/api0000")]
    [InlineData(7, "2", "/api")]
    [InlineData(14, "3", "/api0000")]
    public async Task PublicationCalendarControlsDisplayedAndAuthorizedTotalWarPhase(int elapsedDays, string phase, string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var start = DateTimeOffset.UtcNow.AddDays(-elapsedDays).AddMinutes(-1);
        using var factory = scope.Factory(builder =>
        {
            SelectEvents(builder);
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            builder.UseSetting("Events:EnablePublishedEvents", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var top = await flow.ExecuteAsync(session.StoreSession, "totalwar_top", new JsonObject(), null,
            DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal(phase, top["totalwar_info"]!["event_phase"]!.GetValue<string>());
        Assert.Equal(ProtocolTime.Format(start.AddDays(elapsedDays)),
            top["totalwar_info"]!["current_event_phase_condition"]!["condition_time"]!.GetValue<string>());
        var nextPhase = Math.Min(3, int.Parse(phase) + 1);
        var nextTime = top["totalwar_info"]!["next_event_phase_condition"]!["condition_time"]!.GetValue<string>();
        Assert.Equal(ProtocolTime.Format(start.AddDays((nextPhase - 1) * 7)), nextTime);
        _ = DateTime.ParseExact(nextTime, ProtocolCodec.ServerTimeFormat,
            System.Globalization.CultureInfo.InvariantCulture);
        var eventTopResponse = await protocol.PostEncryptedAsync($"{prefix}/event/top", session.Key,
            new JsonObject { ["user_id"] = session.Id, ["uuid"] = session.Uuid,
                ["event_top_group_id"] = 8201 }, session.UserId, session.Token, session.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK, eventTopResponse.StatusCode);
        Assert.True(JsonNode.DeepEquals(top["totalwar_info"],
            protocol.DecryptResponseBody(eventTopResponse, session.Key)["totalwar_info"]));
        var blocked = await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(session.StoreSession,
            "totalwar_battle_start", new JsonObject { ["totalwar_id"] = 5,
                ["event_phase"] = phase == "1" ? 2 : 1, ["stage_id"] = phase == "1" ? 44 : 42 },
            "prior-phase", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal("totalwar_phase_not_open", blocked.Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task JackpotAcknowledgementsRequireStoredResultsAndSurviveRestartWithoutGrantingRewards()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        var now = DateTimeOffset.UtcNow;
        var raidBody = new JsonObject { ["raid_id"] = 17, ["steps"] = new JsonArray(1) };
        JsonObject receipt;
        long ledgerCount;
        using (var factory = scope.Factory(SelectEvents))
        {
            using var client = factory.CreateClient();
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            await scope.ExecuteAsync("""
                INSERT INTO player_raid_jackpots(user_id,raid_id,step,result_type,achieved_at)
                VALUES(@user_id,17,1,1,NOW()),(@user_id,17,2,2,NOW());
                INSERT INTO player_totalwar_jackpots(user_id,totalwar_id,step,result_type,achieved_at)
                VALUES(@user_id,5,1,1,NOW());
                """, session.Id);
            ledgerCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var missing = await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(session.StoreSession,
                "raid_jackpot_result_checked", new JsonObject { ["raid_id"] = 17, ["steps"] = new JsonArray(1, 99) },
                "invalid-jackpot", now, CancellationToken.None));
            Assert.Equal("specialized_jackpot_result_missing", missing.Code);
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_jackpots WHERE user_id=@user_id AND checked_at IS NOT NULL;", session.Id));
            receipt = await flow.ExecuteAsync(session.StoreSession, "raid_jackpot_result_checked", raidBody,
                "raid-check", now, CancellationToken.None);
            Assert.Equal("2", Assert.Single(receipt["unchecked_user_raid_jackpot_results"]!.AsArray())!["step"]!.GetValue<string>());
            var totalWar = await flow.ExecuteAsync(session.StoreSession, "totalwar_jackpot_result_checked",
                new JsonObject { ["totalwar_id"] = 5, ["steps"] = new JsonArray(1) }, "totalwar-check", now, CancellationToken.None);
            Assert.Empty(totalWar["unchecked_user_totalwar_jackpot_results"]!.AsArray());
        }
        using (var factory = scope.Factory(SelectEvents))
        {
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var replay = await flow.ExecuteAsync(session.StoreSession, "raid_jackpot_result_checked", raidBody,
                "raid-check", now.AddMinutes(1), CancellationToken.None);
            Assert.Equal(receipt.ToJsonString(), replay.ToJsonString());
            var top = await flow.ExecuteAsync(session.StoreSession, "raid_top", new JsonObject(), null,
                now.AddMinutes(1), CancellationToken.None);
            Assert.Single(top["unchecked_user_raid_jackpot_results"]!.AsArray());
            Assert.Equal("14", top["raid_jackpot_info"]!["lottery_time_o_clock"]!.GetValue<string>());
            Assert.Equal("0", top["raid_jackpot_info"]!["is_final_lottery_completed"]!.GetValue<string>());
        }
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_jackpots WHERE user_id=@user_id AND checked_at IS NOT NULL;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_jackpots WHERE user_id=@user_id AND checked_at IS NOT NULL;", session.Id));
        Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task TotalWarReadsStoredAllianceScoreAndRejectsStagesOutsideTheOpenPhase()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,total_score_36_25,total_score_24_13,
                total_score_12_1,created_at,updated_at)
            VALUES(@user_id,5,1,2,3,NOW(),NOW());
            """, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var top = await flow.ExecuteAsync(session.StoreSession, "totalwar_top", new JsonObject(), null,
            DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("1", top["totalwar_info"]!["event_phase"]!.GetValue<string>());
        var score = top["totalwar_info"]!["jackpot_info"]!["alliance_score"]!;
        Assert.Equal("1", score["chunk_36_25"]!.GetValue<string>());
        Assert.Equal("2", score["chunk_24_13"]!.GetValue<string>());
        Assert.Equal("3", score["chunk_12_1"]!.GetValue<string>());
        var blocked = await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(session.StoreSession,
            "totalwar_battle_start", new JsonObject { ["totalwar_id"] = 5, ["event_phase"] = 2, ["stage_id"] = 44 },
            "unopened-phase", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal("totalwar_phase_not_open", blocked.Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", session.Id));
    }

    private static void SelectEvents(IWebHostBuilder builder)
    {
        builder.UseSetting("GameplayPublication:RaidId", "17");
        builder.UseSetting("GameplayPublication:TotalWarId", "5");
    }

    private sealed class PublicationClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
