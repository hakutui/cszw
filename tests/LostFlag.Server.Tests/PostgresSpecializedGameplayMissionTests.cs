using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSpecializedGameplayMissionTests
{
    [Theory]
    [InlineData("/api", "explicit")]
    [InlineData("/api0000", "explicit")]
    [InlineData("/api", "native")]
    [InlineData("/api0000", "native")]
    [InlineData("/api", "legacy")]
    [InlineData("/api0000", "legacy")]
    [InlineData("/api", "mixed")]
    [InlineData("/api0000", "mixed")]
    public async Task SpentEventMissionTreasureIsClearedByListAndClaimReplayWithoutRegranting(
        string prefix, string receiptKind)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 16, 6, 30, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var identity = new FriendSession(session.Id, session.Token, session.SessionId, session.Uuid);
        await WinRuin(factory.Services.GetRequiredService<PostgresRuinExplorationStore>(),
            identity, 114, 5, clock.Now);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var request = Request("event-box-claim", 507810136, 507810137) with
        { OperationId = receiptKind == "explicit" ? "event-box-claim" : null };
        var claimed = await service.ClaimAsync(request, session.Id, CancellationToken.None);
        Assert.Equal(10, claimed["rewards"]!.AsArray().Where(row =>
            row!["any_type"]!.ToString() == "10201" && row["any_id"]!.ToString() == "278101")
            .Sum(row => int.Parse(row!["any_num"]!.ToString(), CultureInfo.InvariantCulture)));
        var stock = Stock(claimed);
        Assert.True(stock >= 10);
        string? legacyOperation = null;
        if (receiptKind is "legacy" or "mixed")
        {
            var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
            var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue;
            var oldKey = SpecializedGameplayMissionService.BuildLegacyOperationId(
                catalog.Missions.Where(m => m.MissionId is 507810136 or 507810137).ToArray(), options, clock.Now);
            if (receiptKind == "mixed") oldKey = legacyOperation = "box-legacy-mixed:specialized";
            await using var c = new NpgsqlConnection(scope.ConnectionString);
            await c.OpenAsync();
            await using var command = new NpgsqlCommand("UPDATE player_operations SET operation_id=@key WHERE user_id=@user AND route='specialized_mission/reward_gain';", c);
            command.Parameters.AddWithValue("key", oldKey);
            command.Parameters.AddWithValue("user", session.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        Assert.Equal(stock, Stock(await Post("/treasure/list", new())));
        var opened = await Post("/treasure/open", new() { ["open_treasure_id"] = 278101, ["open_num"] = stock }, "event-box-open-all");
        Assert.Equal(0, Stock(opened));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var before = await Receipt();
        var replay = await service.ClaimAsync(request, session.Id, CancellationToken.None, legacyReceiptOperation: legacyOperation);
        Assert.Equal(0, Stock(replay));
        Assert.Equal(0, Stock(await Post("/treasure/list", new())));
        Assert.Equal(before, await Receipt());
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10201 AND asset_id=278101;", session.Id));
        var expected = (JsonObject)claimed.DeepClone();
        expected["user_treasures"] = replay["user_treasures"]!.DeepClone();
        Assert.True(JsonNode.DeepEquals(expected, replay));

        async Task<JsonObject> Post(string route, JsonObject body, string? operation = null)
        {
            var result = await protocol.PostEncryptedAsync(prefix + route, session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.True(result.StatusCode == System.Net.HttpStatusCode.OK, result.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(result, session.Key);
        }
        async Task<string> Receipt()
        {
            await using var c = new NpgsqlConnection(scope.ConnectionString);
            await c.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT response_json FROM player_operations WHERE user_id=@user AND route='specialized_mission/reward_gain';", c);
            command.Parameters.AddWithValue("user", session.Id);
            return (string)(await command.ExecuteScalarAsync())!;
        }
        static int Stock(JsonObject body) => int.Parse(Assert.Single(body["user_treasures"]!.AsArray(),
            row => row!["treasure_id"]!.ToString() == "278101")!["item_num"]!.ToString(), CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task All22ArchivedRuinVictoryMissionChainsPayNativeRewardsAndActivateDepthModules(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var ruins = factory.Services.GetRequiredService<PostgresRuinExplorationStore>();
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var ruinCatalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
        var identity = new FriendSession(session.Id, session.Token, session.SessionId, session.Uuid);
        var won = 0;
        foreach (var id in Enumerable.Range(101, 22))
        {
            var level = ruinCatalog.MaximumLevel(id);
            await WinRuin(ruins, identity, id, level, clock.Now);
            var missions = catalog.Missions.Where(m => m.ConditionId == id && m.ConditionType == 1401 && m.SubCondition <= level).ToArray();
            won += missions.Length;
            var body = new JsonObject { ["mission_ids"] = new JsonArray(missions.Select(m => (JsonNode?)JsonValue.Create(m.MissionId)).ToArray()) };
            var result = await protocol.PostEncryptedAsync(prefix + "/mission/reward_gain", session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: "ruin-missions-" + id);
            Assert.True(result.StatusCode == System.Net.HttpStatusCode.OK, result.Envelope.ToJsonString());
            var response = protocol.DecryptResponseBody(result, session.Key);
            Assert.Equal(missions.Length, response["user_missions"]!.AsArray().Count);
            Assert.NotEmpty(response["rewards"]!.AsArray());
            if (id >= 107)
            {
                var module = Assert.Single(response["user_artifact_modules"]!.AsArray(), row =>
                    row!["artifact_module_id"]!.ToString() == (71701101 + id - 107).ToString(CultureInfo.InvariantCulture))!;
                Assert.Equal("1", module["current_level"]!.GetValue<string>());
                Assert.Equal("0", module["stock_num"]!.GetValue<string>());
            }
            var replay = await protocol.PostEncryptedAsync(prefix + "/mission/reward_gain", session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: "ruin-missions-" + id);
            Assert.Equal(result.StatusCode, replay.StatusCode);
            Assert.True(JsonNode.DeepEquals(response, protocol.DecryptResponseBody(replay, session.Key)));
        }
        Assert.Equal(490, won);
        Assert.Equal(490, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task DeepRuinCycleMissionsExcludeLowAndUnknownLevelsAndCountKeysAtTheFrozenLevel(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.SeedAsync(session.Id);
        var ruins = factory.Services.GetRequiredService<PostgresRuinExplorationStore>();
        var missions = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var identity = new FriendSession(session.Id, session.Token, session.SessionId, session.Uuid);
        const int ruin = 107, deepMission = 506610061;
        await WinRuin(ruins, identity, ruin, 50, clock.Now);
        var first = catalog.Missions.Where(m => m.ConditionId == ruin && m.ConditionType == 1401 && m.SubCondition <= 50)
            .Select(m => m.MissionId).ToArray();
        await missions.ClaimAsync(Request("level-fifty", first), session.Id, CancellationToken.None);
        await ruins.ExecuteAsync(identity, "exploration_start", new JsonObject { ["is_update"] = false }, "run-50",
            clock.Now.ToOffset(TimeSpan.FromHours(9)), CancellationToken.None);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,2201,40020001,4); " +
            "INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at) " +
            "VALUES(gen_random_uuid(),@user_id,107,gen_random_uuid(),100,NULL);", session.Id);
        JsonObject Keys() => new() { ["ruin_id"] = ruin, ["item_infos"] = new JsonArray(new JsonObject { ["item_id"] = 40020001, ["use_num"] = 2 }) };
        await ruins.ExecuteAsync(identity, "use_item", Keys(), "low-keys", clock.Now.ToOffset(TimeSpan.FromHours(9)), CancellationToken.None);
        Assert.Equal("0", FindMission(await ListAsync(missions, session.Id), deepMission)["progress"]!.GetValue<string>());
        Assert.Equal("mission_not_completed", (await Assert.ThrowsAsync<ProtocolException>(() =>
            missions.ClaimAsync(Request("deep-too-soon", deepMission), session.Id, CancellationToken.None))).Code);
        await WinRuin(ruins, identity, ruin, 51, clock.Now);
        await ruins.ExecuteAsync(identity, "exploration_start", new JsonObject { ["is_update"] = true }, "run-51",
            clock.Now.ToOffset(TimeSpan.FromHours(9)), CancellationToken.None);
        await ruins.ExecuteAsync(identity, "use_item", Keys(), "deep-keys", clock.Now.ToOffset(TimeSpan.FromHours(9)), CancellationToken.None);
        Assert.Equal("2", FindMission(await ListAsync(missions, session.Id), deepMission)["progress"]!.GetValue<string>());
        Assert.Equal(2, await scope.ScalarAsync("SELECT SUM(cycles) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id AND ruin_level=50;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT SUM(cycles) FROM player_ruin_reward_cycle_history WHERE user_id=@user_id AND ruin_level=51;", session.Id));
        var copiesBeforeClaim = await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10101 AND asset_id=71701101;", session.Id);
        var claimed = await missions.ClaimAsync(Request("deep-too-soon", deepMission), session.Id, CancellationToken.None);
        var module = Assert.Single(claimed["user_artifact_modules"]!.AsArray(), row => row!["artifact_module_id"]!.ToString() == "71701101")!;
        Assert.Equal("1", module["current_level"]!.GetValue<string>());
        Assert.Equal((copiesBeforeClaim + 1).ToString(CultureInfo.InvariantCulture), module["stock_num"]!.GetValue<string>());
        var upgraded = await protocol.PostEncryptedAsync(prefix + "/artifact/module_upgrade", session.Key,
            new JsonObject { ["artifact_module_id"] = 71701101, ["level"] = 2 }, session.UserId, session.Token, session.SessionId,
            operationId: "deeper-with-copy");
        Assert.True(upgraded.StatusCode == System.Net.HttpStatusCode.OK, upgraded.Envelope.ToJsonString());
        var upgradedBody = protocol.DecryptResponseBody(upgraded, session.Key);
        var upgradedModule = Assert.Single(upgradedBody["user_artifact_modules"]!.AsArray(), row => row!["artifact_module_id"]!.ToString() == "71701101")!;
        Assert.Equal("2", upgradedModule["current_level"]!.GetValue<string>());
        Assert.Equal(copiesBeforeClaim.ToString(CultureInfo.InvariantCulture), upgradedModule["stock_num"]!.GetValue<string>());
        Assert.Equal(claimed["user_ruin_status"]!["ruin_point"]!.ToString(), upgradedBody["user_ruin_status"]!["ruin_point"]!.ToString());
    }

    private static async Task WinRuin(PostgresRuinExplorationStore store, FriendSession identity, int ruin, int level, DateTimeOffset now)
    {
        var time = now.ToOffset(TimeSpan.FromHours(9));
        await store.ExecuteAsync(identity, "battle_start", new JsonObject
        {
            ["ruin_id"] = ruin, ["ruin_level"] = level, ["prologue_unit_id"] = 201,
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 201, ["equipments"] = new JsonArray(), ["mercenary"] = null })
        }, $"win-start-{ruin}-{level}", time, CancellationToken.None);
        await store.ExecuteAsync(identity, "battle_finish", new JsonObject { ["battle_result_type"] = 1 },
            $"win-finish-{ruin}-{level}", time, CancellationToken.None);
    }

    [Fact]
    public async Task EventRuinActualVictoryCompletesGeneralRuinMissionWithoutSyntheticProgress()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, "/api0000");
        await scope.SeedAsync(session.Id);
        var missions = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        Assert.Equal("1", FindMission(await ListAsync(missions, session.Id), 90020010)["status"]!.GetValue<string>());
        var ruin = factory.Services.GetRequiredService<PostgresRuinExplorationStore>();
        var identity = new FriendSession(session.Id, session.Token, session.SessionId, session.Uuid);
        var now = clock.Now.ToOffset(TimeSpan.FromHours(9));
        var top = await ruin.ExecuteAsync(identity, "top", new(), null, now, CancellationToken.None);
        Assert.Equal(28, top["ruins"]!.AsArray().Count);
        Assert.Empty(top["max_user_ruin_levels"]!.AsArray());
        Assert.Equal("1", FindMission(await ListAsync(missions, session.Id), 90020010)["status"]!.GetValue<string>());
        await ruin.ExecuteAsync(identity, "battle_start", new JsonObject
        {
            ["ruin_id"] = 122, ["ruin_level"] = 100, ["prologue_unit_id"] = 201,
            ["deck"] = new JsonArray(new JsonObject
            {
                ["pos"] = 1, ["unit_id"] = 201, ["equipments"] = new JsonArray(), ["mercenary"] = null
            })
        }, "event-ruin", now, CancellationToken.None);
        await ruin.ExecuteAsync(identity, "battle_finish", new JsonObject { ["battle_result_type"] = 1 },
            "event-ruin-win", now, CancellationToken.None);
        Assert.Equal("2", FindMission(await ListAsync(missions, session.Id), 90020010)["status"]!.GetValue<string>());
        var claimed = await missions.ClaimAsync(Request("event-ruin-mission", 90020010), session.Id, CancellationToken.None);
        Assert.Equal("3", claimed["user_missions"]![0]!["status"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(claimed,
            await missions.ClaimAsync(Request("event-ruin-mission", 90020010), session.Id, CancellationToken.None)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FirstTotalWarBattleCommitRewardsAndNativeMissionsPersistAcrossRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var originalFactory = Factory(scope, clock);
        using var factory = originalFactory.WithWebHostBuilder(builder =>
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z"));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3) ON CONFLICT DO NOTHING;
            """, session.Id);
        var top = await Ok("totalwar/top");
        Assert.Equal("1", top["user_totalwar_status"]!["totalwar_id"]!.GetValue<string>());
        var listed = await Ok("mission/list");
        Assert.Equal("0", FindMission(listed, 807010102)["progress"]!.GetValue<string>());
        Assert.DoesNotContain(listed["missions"]!.AsObject().SelectMany(r => r.Value!.AsArray()),
            r => r?["mission_id"]?.ToString() == "808210101");
        for (var win = 1; win <= 3; win++)
        {
            for (var stage = 1; stage <= 2; stage++)
            {
                var unit = stage == 1 ? 101 : 201;
                var deck = ExpeditionDeckPolicyTests.Deck(1, unit); deck.Remove("ruin_id");
                await Ok("totalwar/battle_start", new JsonObject
                {
                    ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage, ["deck"] = deck
                }, $"first-war-{win}-start-{stage}");
                var finishBody = new JsonObject
                {
                    ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage, ["boss_level"] = 1,
                    ["score"] = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = 15000000 },
                    ["in_battle_detail"] = new JsonObject { ["remaining_time_limit"] = 0, ["mvp_unit_id"] = unit }
                };
                var finish = await Ok("totalwar/battle_finish", finishBody, $"first-war-{win}-finish-{stage}");
                Assert.Equal(finish.ToJsonString(), (await Ok("totalwar/battle_finish", finishBody, $"first-war-{win}-finish-{stage}")).ToJsonString());
            }
            var commitBody = new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = 1 };
            var commit = await Ok("totalwar/commit_score", commitBody, $"first-war-{win}-commit");
            Assert.Equal(commit.ToJsonString(), (await Ok("totalwar/commit_score", commitBody, $"first-war-{win}-commit")).ToJsonString());
        }
        Assert.Equal("2", FindMission(await Ok("mission/list"), 807010102)["status"]!.GetValue<string>());
        var claimBody = new JsonObject { ["mission_ids"] = new JsonArray(807010102, 807010103, 807010117, 607010101) };
        var claimed = await Ok("mission/reward_gain", claimBody, "first-war-missions");
        Assert.Equal("3000", claimed["user_totalwar_status"]!["another_point"]!.GetValue<string>());
        Assert.Equal("70", claimed["user_events"]![0]!["event_group_id"]!.GetValue<string>());
        Assert.Equal(500, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id));
        var contributionMission = FindMission(await Ok("mission/list"), 807010128);
        Assert.Equal("500", contributionMission["progress"]!.GetValue<string>());
        Assert.Equal("2", contributionMission["status"]!.GetValue<string>());
        await Ok("mission/reward_gain", new JsonObject { ["mission_ids"] = new JsonArray(807010128) }, "first-war-contribution");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_mission_commits WHERE user_id=@user_id AND totalwar_id=1;", session.Id));
        Assert.Equal(6, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished';", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.Equal("3", FindMission(await Ok("mission/list"), 807010102)["status"]!.GetValue<string>());
        Assert.Equal(claimed.ToJsonString(), (await Ok("mission/reward_gain", claimBody, "first-war-missions")).ToJsonString());
        var late = await protocol.PostEncryptedAsync($"{prefix}/mission/reward_gain", session.Key,
            new JsonObject { ["mission_ids"] = new JsonArray(808210101) }, session.UserId, session.Token, session.SessionId, operationId: "wrong-war-mission");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, late.StatusCode);
        Assert.Equal("event_mission_unavailable", late.Envelope["error"]!["code"]!.GetValue<string>());

        // The next month resolves to period 2, but an already started period-1
        // battle must still finish against its frozen identity after the window.
        await Ok("totalwar/battle_start", new JsonObject
        {
            ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = 1,
            ["deck"] = ExpeditionDeckPolicyTests.Deck(1, 101)
        }, "first-war-cross-month-start");
        clock.Now = new(2026, 11, 1, 0, 0, 1, TimeSpan.Zero);
        await Ok("totalwar/battle_finish", new JsonObject
        {
            ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = 1, ["boss_level"] = 1,
            ["score"] = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = 1 },
            ["in_battle_detail"] = new JsonObject { ["remaining_time_limit"] = 0, ["mvp_unit_id"] = 101 }
        }, "first-war-cross-month-finish");
        Assert.Equal(7, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished';", session.Id));

        async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body ?? new JsonObject(),
                session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
                response.Envelope["error"]?.ToJsonString() ?? $"HTTP {response.StatusCode}");
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task NativeRaidBattleCompletionUnlocksMissionAndClaimsRewardOnceAcrossRelogin(string prefix, bool jump = false)
    {
        var level = jump ? 51 : 1;
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var raid = factory.Services.GetRequiredService<RecoveredRaidCatalog>();
        var ticket = raid.Raid(17).BattleTicketItemId;
        Assert.Equal(3, raid.Resolve(17, 1).Zone.MaxPhaseNo);
        // Seed only character ownership prerequisites. Battle, mission progress and rewards
        // must be created through the encrypted native endpoints and unmodified Master data.
        await scope.ExecuteAsync($"""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3),(@user_id,301,4,3),
                (@user_id,401,4,3),(@user_id,501,4,3)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3;
            """, session.Id);
        var loginBody = new JsonObject { ["mission_ids"] = new JsonArray(109310102) };
        var login = FindMission(await Ok("mission/list"), 109310102);
        Assert.Equal("2", login["status"]!.GetValue<string>());
        var loginClaim = await Ok("mission/reward_gain", loginBody, "raid-native-login");
        var loginReward = Assert.Single(loginClaim["rewards"]!.AsArray())!;
        Assert.Equal(ticket.ToString(), loginReward["any_id"]!.GetValue<string>());
        Assert.Equal("3", loginReward["any_num"]!.GetValue<string>());
        Assert.Equal(loginClaim.ToJsonString(), (await Ok("mission/reward_gain", loginBody, "raid-native-login")).ToJsonString());
        var decks = new JsonArray(Enumerable.Range(1, 5)
            .Select(id => (JsonNode)ExpeditionDeckPolicyTests.Deck(id, id * 100 + 1)).ToArray());
        await Ok("deck/save_raid_decks", new JsonObject
            { ["deck_group_id"] = 1, ["decks"] = decks.DeepClone() }, "raid-native-decks");
        foreach (var deck in decks.OfType<JsonObject>())
        {
            deck.Remove("ruin_id");
            for (var pos = 2; pos <= 5; pos++)
                deck["positions"]!.AsArray().Add(new JsonObject
                {
                    ["pos"] = pos, ["unit_id"] = 0, ["equipments"] = new JsonArray()
                });
        }
        Assert.Equal("0", (await Ok("raid/top"))["achieved_max_level"]!.GetValue<string>());
        Assert.Equal("0", FindMission(await Ok("mission/list"), 509410101)["progress"]!.GetValue<string>());
        long gainedExp = 0;
        JsonObject? lastFinish = null;
        for (var win = 1; win <= 3; win++)
        {
            clock.Now = clock.Now.AddSeconds(1);
            for (var phase = 1; phase <= 3; phase++)
            {
                var started = await Ok("raidboss/battle_start", new JsonObject
                {
                    ["raid_id"] = 17, ["raid_level"] = level, ["phase_no"] = phase,
                    ["deck"] = new JsonObject { ["deck_id"] = phase, ["deck_group_id"] = 1 },
                    ["decks"] = decks.DeepClone()
                }, $"raid-win-{win}-start-{phase}");
                Assert.Equal("10", started["user_raid_boss_battle"]!["status"]!.GetValue<string>());
                Assert.Equal(phase.ToString(), started["user_raid_boss_battle"]!["current_phase_no"]!.GetValue<string>());
                var finished = await Ok("raidboss/battle_finish", Finish(phase), $"raid-win-{win}-finish-{phase}");
                Assert.Equal(phase == 3 ? "30" : "20", finished["user_raid_boss_battle"]!["status"]!.GetValue<string>());
                if (phase == 3)
                {
                    lastFinish = finished;
                    var exp = long.Parse(finished["reward"]!["user_exp"]!.GetValue<string>(), CultureInfo.InvariantCulture);
                    Assert.True(exp > 0);
                    gainedExp += exp;
                    Assert.Equal(level.ToString(), finished["achieved_max_level"]!.GetValue<string>());
                    if (jump) Assert.Equal((win == 1 ? 15620 : 120).ToString(),
                        finished["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
                    Assert.Equal(finished.ToJsonString(), (await Ok("raidboss/battle_finish", Finish(phase),
                        $"raid-win-{win}-finish-{phase}")).ToJsonString());
                }
            }
            var mission = FindMission(await Ok("mission/list"), 509410101);
            if (jump)
            {
                var list = await Ok("mission/list");
                foreach (var id in new[] { 509410106, 509410107, 509410108, 509410109, 509410110 })
                    Assert.Equal("2", FindMission(list, id)["status"]!.ToString());
                Assert.Equal("1", FindMission(list, 509410111)["status"]!.ToString());
            }
            Assert.Equal(win.ToString(), mission["progress"]!.GetValue<string>());
            Assert.Equal(win == 3 ? "2" : "1", mission["status"]!.GetValue<string>());
            Assert.Equal(3 - win, await scope.ScalarAsync($"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id={ticket} AND assortment_type=2201;", session.Id));
        }
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND raid_id=17 AND outcome='finished' AND status=30;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Assert.Equal(145000 + gainedExp, await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", session.Id));
        var piecesBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", session.Id);
        var claimBody = new JsonObject { ["mission_ids"] = new JsonArray(509410101) };
        var claimed = await Ok("mission/reward_gain", claimBody, "raid-native-mission");
        var reward = Assert.Single(claimed["rewards"]!.AsArray())!;
        var piece = Assert.Single(claimed["user_raid_pieces"]!.AsArray())!;
        Assert.Equal("7011", reward["any_type"]!.GetValue<string>());
        Assert.Equal("1702032", reward["any_id"]!.GetValue<string>());
        Assert.Equal(piece["auth_id"]!.GetValue<string>(), reward["uq"]!.GetValue<string>());
        Assert.Equal("3", claimed["user_missions"]![0]!["status"]!.GetValue<string>());
        Assert.Equal(piecesBefore + 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.Equal(level.ToString(), (await Ok("user/preload"))["achieved_max_level"]!.GetValue<string>());
        Assert.Equal("3", FindMission(await Ok("mission/list"), 509410101)["status"]!.GetValue<string>());
        Assert.Equal(claimed.ToJsonString(), (await Ok("mission/reward_gain", claimBody, "raid-native-mission")).ToJsonString());
        Assert.Equal(lastFinish!.ToJsonString(), (await Ok("raidboss/battle_finish", Finish(3), "raid-win-3-finish-3")).ToJsonString());
        var duplicate = await Post("mission/reward_gain", claimBody, "raid-native-mission-duplicate");
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal("mission_already_claimed", duplicate.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(piecesBefore + 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id=509410101;", session.Id));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='raid-ticket';", session.Id));

        Task<ProtocolHttpResponse> Post(string route, JsonObject? body = null, string? operation = null) =>
            protocol.PostEncryptedAsync($"{prefix}/{route}", session.Key, body ?? new JsonObject(),
                session.UserId, session.Token, session.SessionId, operationId: operation);
        async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var response = await Post(route, body, operation);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK,
                response.Envelope["error"]?.ToJsonString() ?? $"HTTP {response.StatusCode}");
            return protocol.DecryptResponseBody(response, session.Key);
        }
        JsonObject Finish(int phase) => new()
        {
            ["raid_id"] = 17, ["raid_level"] = level, ["phase_no"] = phase,
            ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0,
                ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
        };
    }

    [Fact]
    public async Task RaidDailyLoginTicketsClaimOnceResetAtBusinessDayAndExpireWithPublication()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 19, 59, 59, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        Assert.Equal("2", FindMission(await ListAsync(service, session.Id), 109310102)["status"]!.GetValue<string>());
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            service.ClaimAsync(Request("raid-login-day1", 109310102), session.Id, CancellationToken.None)));
        Assert.Equal(responses[0].ToJsonString(), responses[1].ToJsonString());
        Assert.Equal(3, await Amount());
        Assert.Equal("mission_already_claimed", (await Assert.ThrowsAsync<ProtocolException>(() =>
            service.ClaimAsync(Request("raid-login-day1-again", 109310102), session.Id, CancellationToken.None))).Code);
        clock.Now = clock.Now.AddSeconds(1);
        Assert.Equal("2", FindMission(await ListAsync(service, session.Id), 109310102)["status"]!.GetValue<string>());
        Assert.Equal(responses[0].ToJsonString(), (await service.ClaimAsync(Request("raid-login-day1", 109310102), session.Id, CancellationToken.None)).ToJsonString());
        Assert.Equal(3, await Amount());
        await service.ClaimAsync(Request("raid-login-day2", 109310102), session.Id, CancellationToken.None);
        Assert.Equal(6, await Amount());
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id=109310102;", session.Id));
        clock.Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal("event_mission_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            service.ClaimAsync(Request("raid-login-expired", 109310102), session.Id, CancellationToken.None))).Code);
        Assert.Equal(6, await Amount());
        Task<long> Amount() => scope.ScalarAsync("SELECT COALESCE(SUM(amount),0)::bigint FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=19000941;", session.Id);
    }

    [Fact]
    public async Task RescueLifetimeEarnedSurvivesSpendingConcurrentReplayRestartAndExpiry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        SupportTestSession session;
        string saved;
        using (var factory = Factory(scope, clock))
        using (var client = factory.CreateClient())
        {
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            await scope.ExecuteAsync("""
                INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount)
                VALUES(@user_id,1040,0,50) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=50;
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                VALUES(@user_id,'rescue-earned','rescue',1,1040,0,250,'2026-10-06T00:00:00Z'),
                    (@user_id,'rescue-spent','rescue-shop',1,1040,0,-200,'2026-10-06T00:00:00Z');
                """, session.Id);
            var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
            var listed = await ListAsync(service, session.Id);
            Assert.Equal("250", FindMission(listed, 90030001)["progress"]!.GetValue<string>());
            Assert.Equal("2", FindMission(listed, 90030002)["status"]!.GetValue<string>());
            var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                service.ClaimAsync(Request("rescue-mission-once", 90030001), session.Id, CancellationToken.None)));
            saved = responses[0].ToJsonString();
            Assert.Equal(saved, responses[1].ToJsonString());
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission';", session.Id));
            Assert.Equal("invalid_mission_reward_gain_body", (await Assert.ThrowsAsync<ProtocolException>(() =>
                service.ClaimAsync(Request("mixed-mission", 90030002, 1), session.Id, CancellationToken.None))).Code);
        }
        clock.Now = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        using var rebuilt = Factory(scope, clock);
        using var restarted = rebuilt.CreateClient();
        var afterRestart = rebuilt.Services.GetRequiredService<SpecializedGameplayMissionService>();
        Assert.Equal(saved, (await afterRestart.ClaimAsync(Request("rescue-mission-once", 90030001), session.Id, CancellationToken.None)).ToJsonString());
        Assert.Empty((await ListAsync(afterRestart, session.Id))["missions"]!["normal_missions"]!.AsArray());
        Assert.Equal("event_mission_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            afterRestart.ClaimAsync(Request("expired-rescue-mission", 90030002), session.Id, CancellationToken.None))).Code);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task RuinOwnedSeriesBulkPrerequisitesAndCycleWeekArePersistedSeparately()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var ids = catalog.SynonymSeries.Where(row => row.Value == 31).Select(row => row.Key).Take(8).ToArray();
        Assert.Equal(8, ids.Length);
        foreach (var id in ids)
            await scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,2602,{id},1);", session.Id);
        await scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,2601,{ids[0]},1);", session.Id);
        await scope.ExecuteAsync("""
            INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at)
            VALUES('00000000-0000-0000-0000-000000000001',@user_id,1,'00000000-0000-0000-0000-000000000001',42,NULL),
                ('00000000-0000-0000-0000-000000000002',@user_id,1,'00000000-0000-0000-0000-000000000002',10,'2026-10-06T00:00:00Z');
            """, session.Id);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var listed = await ListAsync(service, session.Id);
        Assert.Equal("8", FindMission(listed, 90020022)["progress"]!.GetValue<string>());
        Assert.Equal("10", FindMission(listed, 70000101)["progress"]!.GetValue<string>());
        Assert.Equal("52", FindMission(listed, 90020018)["progress"]!.GetValue<string>());
        Assert.DoesNotContain(listed["missions"]!["normal_missions"]!.AsArray(), node => node!["mission_id"]!.GetValue<string>() == "90020019");
        Assert.Equal("mission_not_completed", (await Assert.ThrowsAsync<ProtocolException>(() =>
            service.ClaimAsync(Request("ruin-missing-prior", 90020019), session.Id, CancellationToken.None))).Code);
        var claimed = await service.ClaimAsync(Request("ruin-chain", 90020021, 90020020, 90020019, 90020018, 90020022, 70000101), session.Id, CancellationToken.None);
        Assert.Equal(6, claimed["user_missions"]!.AsArray().Count);
        Assert.Equal("300", claimed["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        Assert.NotEmpty(claimed["user_artifact_modules"]!.AsArray());
        clock.Now = new(2026, 10, 11, 20, 0, 0, TimeSpan.Zero);
        listed = await ListAsync(service, session.Id);
        Assert.Equal("0", FindMission(listed, 70000101)["progress"]!.GetValue<string>());
        Assert.Equal("1", FindMission(listed, 70000101)["status"]!.GetValue<string>());
        Assert.Equal("3", FindMission(listed, 90020018)["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task TotalWarHugeSingleCommitAndDailyCountUseCurrentBusinessDay()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,commit_count,single_score,committed_at)
            VALUES(@user_id,'commit-current-day',5,3,123456789012345678901234567890,'2026-10-06T00:00:00Z'),
                (@user_id,'commit-prior-day',5,5,1,'2026-10-05T00:00:00Z');
            """, session.Id);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var listed = await ListAsync(service, session.Id);
        Assert.Equal("3", FindMission(listed, 608210101)["progress"]!.GetValue<string>());
        var huge = FindMission(listed, 808210116)["chunked_huge_int_progress"]!;
        Assert.Equal("123456", huge["progress_36_25"]!.GetValue<string>());
        Assert.Equal("789012345678", huge["progress_24_13"]!.GetValue<string>());
        Assert.Equal("901234567890", huge["progress_12_1"]!.GetValue<string>());
        var claimed = await service.ClaimAsync(Request("totalwar-huge-mission", 808210116), session.Id, CancellationToken.None);
        Assert.Equal("3000", claimed["user_totalwar_status"]!["another_point"]!.GetValue<string>());
        Assert.Equal("300", claimed["user_deposit_amount"]!["free_coin"]!.GetValue<string>());
        Assert.Equal("0", claimed["user_events"]![0]!["total_event_point"]!.GetValue<string>());
        var daily = await service.ClaimAsync(Request("totalwar-daily-drawing", 608210101), session.Id, CancellationToken.None);
        var drawing = Assert.Single(daily["rewards"]!.AsArray())!.AsObject();
        Assert.Equal("13000003", drawing["any_id"]!.GetValue<string>());
        var auth = int.Parse(drawing["uq"]!.GetValue<string>(), CultureInfo.InvariantCulture);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND auth_id=@auth_id;", session.Id, auth));
        clock.Now = new(2026, 10, 6, 20, 0, 0, TimeSpan.Zero);
        listed = await ListAsync(service, session.Id);
        Assert.Equal("0", FindMission(listed, 608210101)["progress"]!.GetValue<string>());
        Assert.Equal("3", FindMission(listed, 808210116)["status"]!.GetValue<string>());
        Assert.Equal(daily.ToJsonString(), (await service.ClaimAsync(Request("totalwar-daily-drawing", 608210101), session.Id, CancellationToken.None)).ToJsonString());
        Assert.Equal("mission_not_completed", (await Assert.ThrowsAsync<ProtocolException>(() =>
            service.ClaimAsync(Request("totalwar-next-day-drawing", 608210101), session.Id, CancellationToken.None))).Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3000)]
    public async Task PieceCapRaidMissionUsesRewardPeriodAndRetainsFullOldInventory(int currentCount)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var mission = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>().Missions.Single(m => m.MissionId == 509410101);
        await scope.ExecuteAsync($"""
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,
                max_phase_no,status,remaining_boss_hp,revision,started_at,updated_at,completed_at,outcome)
            SELECT ('00000000-0000-0000-0000-' || LPAD(number::text,12,'0'))::uuid,@user_id,17,{Math.Max(1, mission.SubCondition)},1,3,3,30,0,
                'mission-fixture','2026-10-06T00:00:00Z','2026-10-06T00:00:00Z','2026-10-06T00:00:00Z','finished'
            FROM generate_series(1,3) number;
            INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            VALUES(@user_id,'raid-native-points','specialized-event',94,1031,94,100,'2026-10-06T00:00:00Z'),
                (@user_id,'raid-mission-points','specialized-mission',509410113,1031,94,200,'2026-10-06T00:00:00Z'),
                (@user_id,'raid-before-publication','specialized-event',94,1031,94,400,'2026-09-30T00:00:00Z');
            """, session.Id);
        await scope.ExecuteAsync($"""
            INSERT INTO player_raid_pieces(user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,16,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,6756);
            INSERT INTO player_raid_pieces(user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,17,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,{currentCount});
            """, session.Id);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var listed = await ListAsync(service, session.Id);
        Assert.Equal("3", FindMission(listed, mission.MissionId)["progress"]!.GetValue<string>());
        var contribution = listed["missions"]!["event_missions"]!.AsArray().OfType<JsonObject>()
            .First(row => row["mission_id"]!.GetValue<string>() == "509410113");
        Assert.Equal("100", contribution["progress"]!.GetValue<string>());
        if (currentCount == 3000)
        {
            var before = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
            var error = await Assert.ThrowsAsync<ProtocolException>(() => service.ClaimAsync(Request("raid-fixed-piece", mission.MissionId), session.Id, CancellationToken.None));
            Assert.Equal("specialized_piece_capacity_reached", error.Code);
            Assert.Equal(before, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
            await scope.ExecuteAsync("UPDATE player_raid_pieces SET disposed_at=NOW(),status=0 WHERE auth_id=(SELECT MIN(auth_id) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17);", session.Id);
        }
        var claimed = await service.ClaimAsync(Request("raid-fixed-piece", mission.MissionId), session.Id, CancellationToken.None);
        var piece = Assert.Single(claimed["user_raid_pieces"]!.AsArray())!.AsObject();
        var reward = Assert.Single(claimed["rewards"]!.AsArray())!.AsObject();
        Assert.Equal("7011", reward["any_type"]!.GetValue<string>());
        Assert.Equal(mission.Rewards[0].AnyId.ToString(CultureInfo.InvariantCulture), reward["any_id"]!.GetValue<string>());
        Assert.Equal(piece["auth_id"]!.GetValue<string>(), reward["uq"]!.GetValue<string>());
        Assert.Equal(currentCount == 3000 ? 3000 : 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17 AND disposed_at IS NULL;", session.Id));
        Assert.Equal(6756, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=16 AND disposed_at IS NULL;", session.Id));
    }

    [Fact]
    public async Task RewardCapacityFailureRollsBackClaimReceiptOperationAndAssets()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at)
            VALUES('00000000-0000-0000-0000-000000000001',@user_id,1,'00000000-0000-0000-0000-000000000001',1,'2026-10-06T00:00:00Z');
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount)
            VALUES(@user_id,10101,20103101,2147483647) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=2147483647;
            """, session.Id);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        await Assert.ThrowsAsync<ProtocolException>(() => service.ClaimAsync(Request("mission-overflow", 90020018), session.Id, CancellationToken.None));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='mission-overflow';", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission';", session.Id));
        Assert.Equal(2147483647, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10101 AND asset_id=20103101;", session.Id));
    }

    [Fact]
    public async Task LegacyBulkCandidatesSkipPaidAndUnfinishedThenPayNewProgressExactlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 6, 0, 0, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(factory.CreateClient()), "/api0000");
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var missions = new[] { 90020018, 90020019, 90020020, 90020021 }
            .Select(id => Assert.Single(catalog.Missions, m => m.MissionId == id)).ToArray();
        Assert.True(missions[0].Target < missions[1].Target && missions[1].Target < missions[2].Target && missions[2].Target < missions[3].Target);
        await scope.ExecuteAsync($"""
            INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at)
            VALUES('00000000-0000-0000-0000-000000000041',@user_id,1,
                '00000000-0000-0000-0000-000000000041',{missions[1].Target},NULL);
            """, session.Id);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        await service.ClaimAsync(Request("candidate-paid-prior", missions[0].MissionId), session.Id, CancellationToken.None);
        var request = Request("unused", missions.Select(m => m.MissionId).ToArray()) with { OperationId = null };

        var first = await service.ClaimAsync(request, session.Id, CancellationToken.None);
        Assert.Equal(missions[1].MissionId.ToString(CultureInfo.InvariantCulture),
            Assert.Single(first["user_missions"]!.AsArray())!["mission_id"]!.GetValue<string>());
        Assert.Equal(first.ToJsonString(), (await service.ClaimAsync(request, session.Id, CancellationToken.None)).ToJsonString());
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));

        await scope.ExecuteAsync($"UPDATE player_ruin_reward_cycle_history SET cycles={missions[2].Target} WHERE user_id=@user_id;", session.Id);
        var second = await service.ClaimAsync(request, session.Id, CancellationToken.None);
        Assert.Equal(missions[2].MissionId.ToString(CultureInfo.InvariantCulture),
            Assert.Single(second["user_missions"]!.AsArray())!["mission_id"]!.GetValue<string>());
        Assert.Equal(second.ToJsonString(), (await service.ClaimAsync(request, session.Id, CancellationToken.None)).ToJsonString());
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
        foreach (var mission in missions.Take(3))
        foreach (var reward in mission.Rewards)
            Assert.Equal(reward.Amount, await scope.ScalarAsync($"SELECT COALESCE(SUM(delta),0)::bigint FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-mission' AND source_id={mission.MissionId} AND assortment_type={reward.AnyType} AND asset_id={reward.AnyId};", session.Id));
    }

    [Theory]
    [InlineData("current")]
    [InlineData("legacy")]
    [InlineData("mixed")]
    public async Task LegacyBulkExternalPrerequisiteUnlocksCandidatesAndReceiptSurvivesExpiry(string receiptKind)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026, 10, 31, 23, 55, 0, TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(factory.CreateClient()), "/api");
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var target = Assert.Single(catalog.Missions, m => m.MissionId == 90020020).Target;
        await scope.ExecuteAsync($"""
            INSERT INTO player_ruin_reward_cycle_history(cycle_id,user_id,ruin_id,run_id,cycles,claimed_at)
            VALUES(gen_random_uuid(),@user_id,1,gen_random_uuid(),{target},NULL);
            """, session.Id);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var request = Request("unused", 90020019, 90020020) with { OperationId = null };
        var blocked = await service.ClaimAsync(request, session.Id, CancellationToken.None);
        Assert.Empty(blocked["user_missions"]!.AsArray());
        Assert.Empty(blocked["rewards"]!.AsArray());

        await service.ClaimAsync(Request("external-prerequisite", 90020018), session.Id, CancellationToken.None);
        var completed = await service.ClaimAsync(request, session.Id, CancellationToken.None);
        Assert.Equal(new[] { "90020019", "90020020" }, completed["user_missions"]!.AsArray()
            .Select(row => row!["mission_id"]!.GetValue<string>()));
        Assert.Equal(completed.ToJsonString(), (await service.ClaimAsync(request, session.Id, CancellationToken.None)).ToJsonString());
        var ledgerCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);

        string? legacyMixed = null;
        if (receiptKind != "current")
        {
            var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue;
            var oldKey = SpecializedGameplayMissionService.BuildLegacyOperationId(
                catalog.Missions.Where(m => m.MissionId is 90020019 or 90020020).ToArray(), options, clock.Now);
            if (receiptKind == "mixed") oldKey = legacyMixed = "mixed-preupgrade:specialized";
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                UPDATE player_operations SET operation_id=@old
                WHERE user_id=@user AND route='specialized_mission/reward_gain'
                  AND jsonb_array_length(response_json::jsonb->'user_missions')=2;
                """, connection);
            command.Parameters.AddWithValue("old", oldKey);
            command.Parameters.AddWithValue("user", session.Id);
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }

        clock.Now = new(2026, 11, 1, 0, 1, 0, TimeSpan.Zero);
        Assert.Equal(completed.ToJsonString(), (await service.ClaimAsync(request, session.Id,
            CancellationToken.None, legacyReceiptOperation: legacyMixed)).ToJsonString());
        var unavailable = await Assert.ThrowsAsync<ProtocolException>(() => service.ClaimAsync(
            Request("unused", 90020018, 90020019, 90020020, 90020021) with { OperationId = null },
            session.Id, CancellationToken.None));
        Assert.Equal("event_mission_unavailable", unavailable.Code);
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id;", session.Id));
        Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized_mission/reward_gain';", session.Id));
    }

    [Theory]
    [InlineData("old-before-current")]
    [InlineData("candidate")]
    public async Task ExpiredLegacyBulkReceiptRefreshesWithoutRegrantingOrReopening(string kind)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new MutableClock(new(2026,10,16,6,30,0,TimeSpan.Zero));
        using var factory = Factory(scope, clock);
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(factory.CreateClient()), "/api");
        await scope.SeedAsync(session.Id);
        var identity = new FriendSession(session.Id,session.Token,session.SessionId,session.Uuid);
        await WinRuin(factory.Services.GetRequiredService<PostgresRuinExplorationStore>(),identity,114,5,clock.Now);
        var service = factory.Services.GetRequiredService<SpecializedGameplayMissionService>();
        var request = Request("ignored",507810136,507810137) with { OperationId = null };
        var completed = await service.ClaimAsync(request,session.Id,CancellationToken.None);
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var options = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue;
        var oldKey = SpecializedGameplayMissionService.BuildLegacyOperationId(
            catalog.Missions.Where(m=>m.MissionId is 507810136 or 507810137).ToArray(),options,clock.Now);
        await using var c = new NpgsqlConnection(scope.ConnectionString); await c.OpenAsync();
        await using var cmd = new NpgsqlCommand(kind == "candidate" ? """
            UPDATE player_operations SET response_json=@marker
            WHERE user_id=@user AND route='specialized_mission/reward_gain';
            """ : """
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
            SELECT user_id,route,@old,request_fingerprint,state,@marker,created_at,updated_at,completed_at
            FROM player_operations WHERE user_id=@user AND route='specialized_mission/reward_gain';
            """,c);
        cmd.Parameters.AddWithValue("user",session.Id);cmd.Parameters.AddWithValue("old",oldKey);
        cmd.Parameters.AddWithValue("marker",OperationResponseRetentionPolicy.ExpiredResponse);
        Assert.Equal(1,await cmd.ExecuteNonQueryAsync());
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;",session.Id);
        var operations = await Snapshot();
        for(var i=0;i<2;++i){
            var replay = await service.ClaimAsync(request,session.Id,CancellationToken.None);
            if(kind=="candidate") Assert.Empty(replay["rewards"]!.AsArray());
            else Assert.Equal(completed["rewards"]!.ToJsonString(),replay["rewards"]!.ToJsonString());
            Assert.Equal(2,replay["user_missions"]!.AsArray().Count);
            Assert.Equal(ledger,await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;",session.Id));
            Assert.Equal(operations,await Snapshot());
        }
        if(kind=="candidate"){
            await using var q=new NpgsqlCommand("SELECT operation_id FROM player_operations WHERE user_id=@user AND route='specialized_mission/reward_gain';",c);q.Parameters.AddWithValue("user",session.Id);
            var id=(string)(await q.ExecuteScalarAsync())!;
            Assert.Equal("operation_conflict",(await Assert.ThrowsAsync<ProtocolException>(()=>service.ClaimAsync(request with {OperationId=id},session.Id,CancellationToken.None))).Code);
        }
        async Task<string?> Snapshot(){await using var q=new NpgsqlCommand("SELECT jsonb_agg(to_jsonb(o) ORDER BY operation_id)::text FROM player_operations o WHERE user_id=@user;",c);q.Parameters.AddWithValue("user",session.Id);return await q.ExecuteScalarAsync() as string;}
    }

    private static WebApplicationFactory<Program> Factory(MercenarySupportTestScope scope, MutableClock clock) => scope.Factory(builder =>
    {
        builder.UseSetting("Ruin:EnableExploration", "true");
        builder.UseSetting("GameplayPublication:EnforceWindow", "true");
        builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
        builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
        builder.UseSetting("GameplayPublication:EnableRuin", "true");
        builder.UseSetting("GameplayPublication:EnableRaid", "true");
        builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
        builder.UseSetting("GameplayPublication:EnableRescue", "true");
        builder.UseSetting("GameplayPublication:RaidId", "17");
        builder.UseSetting("GameplayPublication:TotalWarId", "5");
        builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-06-01T00:00:00Z");
        builder.ConfigureServices(services => { services.RemoveAll<TimeProvider>(); services.AddSingleton<TimeProvider>(clock); });
    });

    private static ProtocolRequest Request(string operation, params int[] ids) => new(
        new ProtocolHeader(), new JsonObject { ["mission_ids"] = new JsonArray(ids.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray()) },
        false, string.Empty, null) { OperationId = operation };

    private static async Task<JsonObject> ListAsync(SpecializedGameplayMissionService service, long user)
    {
        var response = new JsonObject { ["missions"] = new JsonObject
        {
            ["normal_missions"] = new JsonArray(), ["daily_missions"] = new JsonArray(),
            ["campaign_missions"] = new JsonArray(), ["event_missions"] = new JsonArray()
        } };
        await service.AddListAsync(response, user, CancellationToken.None);
        return response;
    }

    private static JsonObject FindMission(JsonObject response, int id) => response["missions"]!.AsObject()
        .SelectMany(row => row.Value!.AsArray()).OfType<JsonObject>()
        .Single(row => row["mission_id"]!.GetValue<string>() == id.ToString(CultureInfo.InvariantCulture));

    private sealed class MutableClock(DateTimeOffset now) : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
