using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidMonthlyCalendarTests
{
    private static readonly DateTimeOffset Start = new(2026, 10, 6, 13, 9, 24, TimeSpan.Zero);

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task AllSeventeenMonthsKeepNativeCombatRewardsAndGraceReceiptsSeparate(string prefix, bool extended)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(Start);
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:RaidId", "1");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", Start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", Start.AddMonths(1).ToString("O"));
            builder.UseSetting("Events:EnableReadOnlyEventTop", "true");
            builder.UseSetting("Events:EnablePublishedEvents", "true");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        // Recovered in-assembly catalogs exercise the encrypted endpoints here;
        // the real ResourceCatalog publication gate has a separate fixture.
        var config = factory.Services.GetRequiredService<IConfiguration>();
        config["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
        config["GameplayPublication:RaidSequenceStartAtUtc"] = Start.ToString("O");
        var options = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        EnableCalendar(options);
        EnableCalendar(factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue);
        if (extended)
        {
            var firstEnd = DateTimeOffset.Parse("2026-11-30T16:00:00Z");
            options.RaidFirstBattleEndAtUtc = firstEnd;
            factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue.RaidFirstBattleEndAtUtc = firstEnd;
            config["GameplayPublication:RaidFirstBattleEndAtUtc"] = firstEnd.ToString("O");
        }
        var catalog = factory.Services.GetRequiredService<RecoveredRaidCatalog>();
        var missions = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var shops = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        Assert.Equal(Enumerable.Range(1, 17), catalog.RaidIds.Order());
        // Only ownership and ordinary skip tickets are synthetic. Every period's
        // three battle tickets are earned through its actual native daily mission.
        await scope.ExecuteAsync("""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3),(@user_id,301,4,3),
                (@user_id,401,4,3),(@user_id,501,4,3)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3;
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,30000006,34,NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=34;
            """, session.Id);
        var decks = new JsonArray(Enumerable.Range(1, 5)
            .Select(id => (JsonNode)ExpeditionDeckPolicyTests.Deck(id, id * 100 + 1)).ToArray());
        await Ok("deck/save_raid_decks", new() { ["deck_group_id"] = 1, ["decks"] = decks.DeepClone() }, "monthly-decks");
        var secondGroup = new JsonArray(Enumerable.Range(1, 5).Select(id => (JsonNode)
            ExpeditionDeckPolicyTests.Deck(id, (id % 5 + 1) * 100 + 1)).ToArray());
        await Ok("deck/save_raid_decks", new() { ["deck_group_id"] = 2, ["decks"] = secondGroup }, "monthly-second-group");
        foreach (var deck in decks.OfType<JsonObject>())
        {
            deck.Remove("ruin_id");
            for (var position = 2; position <= 5; position++)
                deck["positions"]!.AsArray().Add(new JsonObject
                    { ["pos"] = position, ["unit_id"] = 0, ["equipments"] = new JsonArray() });
        }

        foreach (var id in Enumerable.Range(1, 17))
        {
            // Remain monotonic after the preceding month's seven-day grace.
            var window = RaidCalendar.Window(options, id);
            clock.Now = window.Start.AddDays(id == 1 ? 0 : 8);
            var period = catalog.Raid(id);
            if (!extended)
            {
                Assert.Equal(Start.AddMonths(id - 1), window.Start);
                Assert.Equal(Start.AddMonths(id), window.BattleEnd);
            }
            else if (id > 1) Assert.Equal(1, window.Start.ToOffset(TimeSpan.FromHours(8)).Day);
            Assert.Equal(window.BattleEnd.AddDays(id == 17 ? 11 : 7), window.ExchangeEnd);
            AssertRaid(await Ok("raid/top"), id);
            AssertRaid(await Ok("raid/top", Raid(id)), id);
            Assert.Null((await Ok("raid/top", Raid(id)))["user_raid_boss_battle"]);
            await EventTop(id);
            AssertShop(await Ok("raid/shop_list", Raid(id)));
            await Reject("raid/assess_kaleidoscope", Raid(id), "raid_assessment_not_open", $"early-assess-{id}");

            var daily = Assert.Single(missions.Missions, m => m.EventRaidId == id && m.ConditionType == 1);
            var fixedMission = Assert.Single(missions.Missions, m => m.EventRaidId == id &&
                m.ConditionType == 1303 && m.Target == 3 && m.PrerequisiteMissionId is null);
            Assert.Equal("2", FindMission(await Ok("mission/list"), daily.MissionId)["status"]!.ToString());
            var dailyBody = Mission(daily.MissionId);
            var dailyReceipt = await Ok("mission/reward_gain", dailyBody, $"daily-{id}");
            var ticketReward = Assert.Single(dailyReceipt["rewards"]!.AsArray())!;
            Assert.Equal("2201", ticketReward["any_type"]!.ToString());
            Assert.Equal(period.BattleTicketItemId.ToString(CultureInfo.InvariantCulture), ticketReward["any_id"]!.ToString());
            Assert.Equal("3", ticketReward["any_num"]!.ToString());
            AssertReceipt(dailyReceipt, await Ok("mission/reward_gain", dailyBody, $"daily-{id}"));
            Assert.Equal(3, await TicketBalance(period.BattleTicketItemId));

            JsonObject BattleStart(int phase) => new()
            {
                ["raid_id"] = id, ["raid_level"] = 1, ["phase_no"] = phase,
                ["deck"] = new JsonObject { ["deck_id"] = phase, ["deck_group_id"] = 1 },
                ["decks"] = decks.DeepClone(),
                ["mercenary_use_info"] = new JsonObject
                    { ["user_id"] = 0, ["mercenary_id"] = 0, ["auth_id"] = 0, ["pos"] = 0 }
            };
            var phases = catalog.Resolve(id, 1).Zone.MaxPhaseNo;
            Assert.InRange(phases, 1, decks.Count);
            for (var phase = 1; phase <= phases; phase++)
            {
                var started = await Ok("raidboss/battle_start", BattleStart(phase), $"start-{id}-{phase}");
                Assert.Equal("10", started["user_raid_boss_battle"]!["status"]!.ToString());
                Assert.Equal(phase.ToString(CultureInfo.InvariantCulture), started["user_raid_boss_battle"]!["current_phase_no"]!.ToString());
                var finished = await Ok("raidboss/battle_finish", new()
                {
                    ["raid_id"] = id, ["raid_level"] = 1, ["phase_no"] = phase,
                    ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0,
                        ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
                }, $"finish-{id}-{phase}");
                Assert.Equal(phase == phases ? "30" : "20", finished["user_raid_boss_battle"]!["status"]!.ToString());
            }
            Assert.Equal(2, await TicketBalance(period.BattleTicketItemId));
            var skipBody = new JsonObject { ["raid_id"] = id, ["raid_level"] = 1, ["deck_id"] = 1, ["skip_num"] = 2 };
            var skipGroup = prefix == "/api0000" ? 2 : 1;
            if (skipGroup == 2) skipBody["deck_group_id"] = 2;
            var skipped = await Ok("raidboss/battle_skip", skipBody, $"skip-{id}");
            AssertReceipt(skipped, await Ok("raidboss/battle_skip", skipBody, $"skip-{id}"));
            Assert.Equal(2, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND raid_id={id} AND status=30 AND sorted_out_decks_info_json='[]'::jsonb AND (result_json->>'deck_group_id')::int={skipGroup} AND temporary_decks_json->0->'positions'->0->>'unit_id'='{(skipGroup == 2 ? 201 : 101)}';", session.Id));
            Assert.Equal(0, await TicketBalance(period.BattleTicketItemId));
            Assert.Equal(34 - id * 2, await TicketBalance(30000006));
            var fixedRow = FindMission(await Ok("mission/list"), fixedMission.MissionId);
            Assert.Equal("3", fixedRow["progress"]!.ToString());
            Assert.Equal("2", fixedRow["status"]!.ToString());
            var fixedBody = Mission(fixedMission.MissionId);
            var fixedReceipt = await Ok("mission/reward_gain", fixedBody, $"fixed-{id}");
            AssertReceipt(fixedReceipt, await Ok("mission/reward_gain", fixedBody, $"fixed-{id}"));
            foreach (var reward in fixedMission.Rewards)
                Assert.Contains(fixedReceipt["rewards"]!.AsArray(), row =>
                    row?["any_type"]?.ToString() == reward.AnyType.ToString(CultureInfo.InvariantCulture) &&
                    row?["any_id"]?.ToString() == reward.AnyId.ToString(CultureInfo.InvariantCulture) &&
                    row?["any_num"]?.ToString() == reward.Amount.ToString(CultureInfo.InvariantCulture));
            Assert.Equal("3", FindMission(await Ok("mission/list"), fixedMission.MissionId)["status"]!.ToString());

            clock.Now = window.BattleEnd.AddTicks(-1);
            AssertRaid(await Ok("raid/top", Raid(id)), id);
            await Reject("raid/assess_kaleidoscope", Raid(id), "raid_assessment_not_open", $"last-combat-assess-{id}");
            await Ok("raidboss/battle_start", BattleStart(1), $"cross-month-start-{id}");
            clock.Now = window.BattleEnd;
            AssertRaid(await Ok("raid/top", Raid(id)), id);
            if (id < 17)
            {
                var next = await Ok("raid/top");
                AssertRaid(next, id + 1);
                Assert.Null(next["user_raid_boss_battle"]);
            }
            var unfinished = await Ok("raidboss/battle_finish", new()
            {
                ["raid_id"] = id, ["raid_level"] = 1, ["phase_no"] = 1,
                ["boss_info"] = new JsonObject { ["hp"] = 1, ["berserk_level"] = 0,
                    ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
            }, $"cross-month-finish-{id}");
            Assert.Equal("20", unfinished["user_raid_boss_battle"]!["status"]!.ToString());
            await Ok("raidboss/battle_retire", new() { ["raid_id"] = id, ["is_use_ticket"] = 0 }, $"cross-month-retire-{id}");
            Assert.Equal(0, await TicketBalance(period.BattleTicketItemId));
            AssertRaid(await Ok("raid/top", Raid(id)), id);
            await EventTop(id);
            AssertShop(await Ok("raid/shop_list", Raid(id)));
            if (id < 17)
            {
                AssertRaid(await Ok("raid/top"), id + 1);
                await EventTop(id + 1);
                AssertShop(await Ok("raid/shop_list", Raid(id + 1)));
            }
            await Reject("raidboss/battle_start", BattleStart(1), "specialized_event_unpublished", $"closed-start-{id}");
            await Reject("raidboss/battle_skip", skipBody, "specialized_event_unpublished", $"closed-skip-{id}");
            var assessed = await Ok("raid/assess_kaleidoscope", Raid(id), $"assess-{id}");
            Assert.Equal("50", assessed["user_raid_status"]!["status"]!.ToString());
            var offer = shops.ForRaid(id).Where(o => o.ShopCategory == 201 && o.RequiresItemId is null)
                .OrderBy(o => o.Price).First();
            var shopBody = new JsonObject { ["raid_id"] = id, ["raid_shop_item_id"] = offer.ShopItemId, ["purchase_num"] = 1 };
            var pointBefore = await scope.ScalarAsync($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={period.EventGroupId};", session.Id);
            var bought = await Ok("raid/shop_buy_item", shopBody, $"monthly-buy-{id}");
            Assert.Equal(offer.ShopItemId.ToString(CultureInfo.InvariantCulture), bought["shop_item"]!["id"]!.ToString());
            Assert.Equal(pointBefore - offer.Price, await scope.ScalarAsync($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={period.EventGroupId};", session.Id));
            AssertReceipt(bought, await Ok("raid/shop_buy_item", shopBody, $"monthly-buy-{id}"));
            clock.Now = window.ExchangeEnd.AddTicks(-1);
            AssertRaid(await Ok("raid/top", Raid(id)), id);
            AssertShop(await Ok("raid/shop_list", Raid(id)));
            AssertReceipt(assessed, await Ok("raid/assess_kaleidoscope", Raid(id), $"assess-{id}"));

            clock.Now = window.ExchangeEnd;
            var battlesBefore = await BattleCount();
            AssertReceipt(skipped, await Ok("raidboss/battle_skip", skipBody, $"skip-{id}"));
            AssertReceipt(assessed, await Ok("raid/assess_kaleidoscope", Raid(id), $"assess-{id}"));
            await Reject("raid/top", Raid(id), "specialized_event_unpublished");
            AssertReceipt(bought, await Ok("raid/shop_buy_item", shopBody, $"monthly-buy-{id}"));
            await Reject("raid/shop_buy_item", shopBody, id < 17 ? "specialized_shop_not_published" : "gameplay_not_published", $"expired-buy-{id}");
            await Reject("raid/shop_list", Raid(id), id < 17 ? "specialized_shop_not_published" : "gameplay_not_published");
            var combatClosedCode = id < 17 ? "specialized_event_unpublished" : "gameplay_not_published";
            await Reject("raidboss/battle_start", BattleStart(1), combatClosedCode, $"expired-start-{id}");
            await Reject("raidboss/battle_skip", skipBody, combatClosedCode, $"expired-skip-{id}");
            await Reject("raid/assess_kaleidoscope", Raid(id), "specialized_event_unpublished", $"expired-assess-{id}");
            Assert.Equal(battlesBefore, await BattleCount());
            Assert.Equal(0, await TicketBalance(period.BattleTicketItemId));
        }

        clock.Now = RaidCalendar.Window(options, 17).ExchangeEnd.AddMonths(1);
        Assert.Equal(17, SpecializedGameplayPublicationResolver.CurrentRaidId(options, clock.Now, catalog.RaidIds));
        await Reject("raid/top", new(), "specialized_event_unpublished");
        await Reject("raid/top", Raid(1), "specialized_event_unpublished");
        await Reject("raid/top", Raid(18), "invalid_raid_id");
        Assert.Equal(17, await scope.ScalarAsync("SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='raid';", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));

        Task<long> TicketBalance(long ticket) => scope.ScalarAsync($"SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={ticket};", session.Id);
        Task<long> BattleCount() => scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", session.Id);
        Task<JsonObject> EventTop(int id) => Ok("event/top", new()
        {
            ["event_top_group_id"] = catalog.Raid(id).EventGroupId * 100 + 1,
            ["user_id"] = session.Id, ["uuid"] = session.Uuid
        });
        async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var response = await Send(route, body ?? new(), operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {response.Envelope.ToJsonString()}");
            return protocol.DecryptResponseBody(response, session.Key);
        }
        Task<ProtocolHttpResponse> Send(string route, JsonObject body, string? operation) =>
            protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: operation);
        async Task Reject(string route, JsonObject body, string code, string? operation = null)
        {
            var response = await Send(route, body, operation);
            Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(code, response.Envelope["error"]!["code"]!.ToString());
        }
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    public async Task ExpiredPracticeIsRecoveredWithoutRewardsOrTicketCost(string prefix, bool throughTop)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(Start);
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:RaidId", "1");
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableRaid", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", Start.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", Start.AddMonths(1).ToString("O"));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var config = factory.Services.GetRequiredService<IConfiguration>();
        config["GameplayPublication:EnableRaidMonthlyCalendar"] = "true";
        config["GameplayPublication:RaidSequenceStartAtUtc"] = Start.ToString("O");
        var options = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        EnableCalendar(options);
        EnableCalendar(factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,101,4,3)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3;
            """, session.Id);
        var oldStart = new JsonObject
        {
            ["raid_id"] = 1, ["raid_level"] = 11, ["phase_no"] = 1,
            ["deck_id"] = 1,
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 101))
        };
        var oldReceipt = await Send("raidboss/battle_start", oldStart, "old-start");
        var oldBattle = oldReceipt["user_raid_boss_battle"]!["battle_id"]!.ToString();
        var finishBody = new JsonObject
        {
            ["raid_id"] = 1, ["raid_level"] = 11, ["phase_no"] = 1,
            ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0,
                ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
        };
        var finishReceipt = await Send("raidboss/battle_finish", finishBody, "old-finish");
        Assert.Equal("20", finishReceipt["user_raid_boss_battle"]!["status"]!.ToString());
        var ledgerBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var nextStart = oldStart.DeepClone().AsObject();
        nextStart["raid_id"] = 2; nextStart["raid_level"] = 1;
        clock.Now = RaidCalendar.Window(options, 1).ExchangeEnd.AddTicks(-1);
        Assert.Null((await Send("raid/top", Raid(2)))["user_raid_boss_battle"]);
        Assert.Equal(oldBattle, (await Send("raid/top", Raid(1)))["user_raid_boss_battle"]!["battle_id"]!.ToString());
        var blocked = await protocol.PostEncryptedAsync(prefix + "/raidboss/battle_start", session.Key,
            nextStart, session.UserId, session.Token, session.SessionId, operationId: "blocked-start");
        Assert.Equal("raid_battle_running", blocked.Envelope["error"]!["code"]!.ToString());

        clock.Now = RaidCalendar.Window(options, 1).ExchangeEnd;
        if (throughTop) Assert.Null((await Send("raid/top", Raid(2)))["user_raid_boss_battle"]);
        var started = await Send("raidboss/battle_start", nextStart, "new-start");
        Assert.Equal("2", started["user_raid_boss_battle"]!["raid_id"]!.ToString());
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND raid_id=1
              AND status=3 AND outcome='retired' AND completed_at IS NOT NULL
              AND result_json->>'reward_discarded'='true' AND result_json->>'reward_committed'='false';
            """, session.Id));
        Assert.Equal(ledgerBefore, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        AssertReceipt(oldReceipt, await Send("raidboss/battle_start", oldStart, "old-start"));
        AssertReceipt(finishReceipt, await Send("raidboss/battle_finish", finishBody, "old-finish"));
        await Send("raid/top", Raid(2));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL AND raid_id=2;", session.Id));

        async Task<JsonObject> Send(string route, JsonObject body, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key,
                body, session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private static void EnableCalendar(GameplayPublicationOptions options)
    {
        options.EnableRaidMonthlyCalendar = true;
        options.RaidSequenceStartAtUtc = Start;
        options.EnforceWindow = true;
        options.EnableRaid = true;
    }
    private static JsonObject Raid(int id) => new() { ["raid_id"] = id };
    private static JsonObject Mission(int id) => new() { ["mission_ids"] = new JsonArray(id) };
    private static void AssertRaid(JsonObject response, int id)
    {
        Assert.Equal(id.ToString(CultureInfo.InvariantCulture), response["raid_info"]!["id"]!.ToString());
        if (response["user_raid_boss_battle"] is { } battle)
            Assert.Equal(id.ToString(CultureInfo.InvariantCulture), battle["raid_id"]!.ToString());
    }
    private static void AssertShop(JsonObject response) => Assert.NotEmpty(response["shop"]!["items"]!.AsArray());
    private static void AssertReceipt(JsonObject expected, JsonObject actual)
    {
        // Entry IDs reflect the current calendar; economic receipts stay fixed.
        var first = expected.DeepClone().AsObject(); var second = actual.DeepClone().AsObject();
        first.Remove("opened_event_ids"); second.Remove("opened_event_ids");
        Assert.True(JsonNode.DeepEquals(first, second), $"Expected {first}; actual {second}");
    }
    private static JsonObject FindMission(JsonObject response, int id) => response["missions"]!.AsObject()
        .SelectMany(section => section.Value!.AsArray()).OfType<JsonObject>()
        .Single(row => row["mission_id"]!.ToString() == id.ToString(CultureInfo.InvariantCulture));
    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
