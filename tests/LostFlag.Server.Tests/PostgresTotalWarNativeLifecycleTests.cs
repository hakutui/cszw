using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresTotalWarNativeLifecycleTests
{
    [Theory]
    [InlineData("/api", "totalwar/top")]
    [InlineData("/api0000", "totalwar/top")]
    [InlineData("/api", "user/home")]
    [InlineData("/api0000", "user/home")]
    [InlineData("/api", "totalwar/battle_start")]
    [InlineData("/api0000", "totalwar/battle_start")]
    public async Task AbandonedTimedBattleRecoversWithoutRewardsButLiveBattleRemainsLocked(string prefix, string recoveryRoute)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new TestClock();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var stage = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>()
            .Phases(1).Single(p => p.EventPhase == 1).StageIds[0];
        var start = new JsonObject { ["stage_id"] = stage, ["deck"] = ExpeditionDeckPolicyTests.Deck(1, 101) };
        start["deck"]!.AsObject().Remove("ruin_id");
        await Ok("totalwar/battle_start", start);
        // A battle remains active beyond the old one-hour cutoff.
        clock.Now += TimeSpan.FromSeconds(7199);
        Assert.NotNull((await Ok("totalwar/top"))["user_totalwar_battle"]);
        var blocked = await Post("totalwar/battle_start", start);
        Assert.Equal(HttpStatusCode.OK, blocked.StatusCode);
        Assert.Equal("4200", blocked.Envelope["error"]!["code"]!.ToString());
        Assert.Equal("totalwar_battle_running", blocked.Envelope["error"]!["reason"]!.ToString());
        clock.Now += TimeSpan.FromSeconds(1);
        var result = await Ok(recoveryRoute, recoveryRoute == "totalwar/battle_start" ? start : null);
        var top = recoveryRoute == "totalwar/top" ? result : await Ok("totalwar/top");
        if (recoveryRoute != "totalwar/battle_start") Assert.Null(top["user_totalwar_battle"]);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='retired' AND completed_at IS NOT NULL;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind IN ('totalwar','specialized-event');", session.Id));
        if (recoveryRoute != "totalwar/battle_start") await Ok("totalwar/battle_start", start);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
        Task<ProtocolHttpResponse> Post(string route, JsonObject? body = null) => protocol.PostEncryptedAsync(
            prefix + "/" + route, session.Key, body ?? new JsonObject(), session.UserId, session.Token, session.SessionId);
        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await Post(route, body);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            Assert.True(response.Envelope["error"] is null, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api", 3660)]
    [InlineData("/api0000", 3660)]
    [InlineData("/api", 7199)]
    [InlineData("/api0000", 7199)]
    public async Task LongWallClockTotalWarStillFinishesWithoutPrematureRetirement(string prefix, int elapsedSeconds)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new TestClock();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var stage = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>()
            .Phases(1).Single(p => p.EventPhase == 1).StageIds[0];
        var deck = ExpeditionDeckPolicyTests.Deck(1, 101);
        deck.Remove("ruin_id");
        await Ok("totalwar/battle_start", new JsonObject { ["stage_id"] = stage, ["deck"] = deck });
        clock.Now = clock.Now.AddSeconds(elapsedSeconds);
        var score = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = 0 };
        var finish = new JsonObject
        {
            ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage,
            ["score"] = score.DeepClone(), ["boss_level"] = 1,
            ["in_battle_detail"] = new JsonObject { ["score"] = score, ["boss_level"] = 1,
                ["used_cost"] = 0, ["remaining_time_limit"] = 0, ["mvp_unit_id"] = 101 }
        };
        var result = await Ok("totalwar/battle_finish", finish);
        Assert.NotNull(result["user_totalwar_stage_deck_info"]);
        Assert.True(JsonNode.DeepEquals(result, await Ok("totalwar/battle_finish", finish)));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='retired';", session.Id));
        async Task<JsonObject> Ok(string route, JsonObject body)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body.DeepClone().AsObject(),
                session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK && response.Envelope["error"] is null, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FirstWarFrozenStageDetailsAndAllThreePhasesUseNativeRequests(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new TestClock();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step,level)
            VALUES(@user_id,16004,4,3,40),(@user_id,201,4,3,40),(@user_id,301,4,3,40),
                (@user_id,401,4,3,40),(@user_id,501,4,3,40) ON CONFLICT(user_id,unit_id)
                DO UPDATE SET unit_rank=4,skill_max_step=3,level=40;
            INSERT INTO player_equipments(user_id,auth_id,equipment_id,level,extended_count,got_at,updated_at)
            OVERRIDING SYSTEM VALUE VALUES(@user_id,991001,11001,10,1,NOW(),NOW());
            INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,
                started_at,completed_at,result_type,start_request,start_response,snapshot,finish_response)
            VALUES('fe000000-0000-0000-0000-000000000001',@user_id,'fixture',1,1,'fixture',
                '2026-10-01','2026-10-01',1,'{}','{}','{}','{}');
            INSERT INTO player_ruin_explorations(user_id,ruin_id,run_id,source_ticket_id,ruin_level,zone_id,
                revision,started_at,end_at,reward_at,deck_json,reward_json)
            VALUES(@user_id,1,'fe000000-0000-0000-0000-000000000002','fe000000-0000-0000-0000-000000000001',1,1,
                'fixture','2026-10-01','2026-12-01','2026-10-01',
                '{"units":[{"unit_id":"101","equipments":[{"slot":"1","auth_id":"991001"}]}]}','[]');
            """, session.Id);
        var explorationBefore = await Exploration();
        await using (var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand($"SELECT {PostgresEquipmentUsageGuard.ExistsForAny()};", connection);
            command.Parameters.AddWithValue("user_id", session.Id);
            command.Parameters.AddWithValue("auth_ids", new long[] { 991001 });
            PostgresEquipmentUsageGuard.BindTime(command, clock.Now);
            Assert.Equal(true, await command.ExecuteScalarAsync());
        }
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var frozenByStage = new Dictionary<int, JsonObject>();
        foreach (var phase in catalog.Phases(1))
        {
            clock.Now = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddDays((phase.EventPhase - 1) * 7);
            await scope.ExecuteAsync($"""
                INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
                VALUES(@user_id,100,2000,0,'{clock.Now:O}') ON CONFLICT(user_id) DO UPDATE SET
                current_stamina=2000,reserved_stamina=0,updated_at='{clock.Now:O}';
                """, session.Id);
            Assert.Equal(phase.EventPhase.ToString(), (await Ok("totalwar/top"))["totalwar_info"]!["event_phase"]!.ToString());
            for (var slot = 0; slot < phase.StageIds.Count; slot++)
            {
                var stage = phase.StageIds[slot];
                var unit = slot == 0 ? 16004 : (slot + 1) * 100 + 1;
                var deck = ExpeditionDeckPolicyTests.Deck(slot + 1, unit, slot == 0 ? 991001 : 0);
                await Ok("deck/save_totalwar_decks", new JsonObject { ["decks"] = new JsonArray(deck.DeepClone()) });
                deck.Remove("ruin_id");
                var frozenLevel = await scope.ScalarAsync($"SELECT level FROM player_units WHERE user_id=@user_id AND unit_id={unit};", session.Id);
                var start = new JsonObject { ["stage_id"] = stage, ["deck"] = deck };
                if (phase.EventPhase == 1 && slot == 0)
                {
                    await Ok("totalwar/battle_start", start);
                    var returned = await Ok("totalwar/battle_return", new JsonObject
                        { ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage });
                    Assert.Equal("90", returned["user_totalwar_stage"]!["status"]!.ToString());
                }
                await Ok("totalwar/battle_start", start);
                // Native retry without X-Operation-Id must not create another battle.
                await Ok("totalwar/battle_start", start);
                if (phase.EventPhase == 1 && slot == 0)
                    await scope.ExecuteAsync("UPDATE player_units SET level=41 WHERE user_id=@user_id AND unit_id=16004;", session.Id);
                var score = new JsonObject { ["chunk_36_25"] = 0L, ["chunk_24_13"] = 0L, ["chunk_12_1"] = 15000000L };
                var finishBody = new JsonObject
                {
                    ["totalwar_id"] = 1, ["event_phase"] = phase.EventPhase, ["stage_id"] = stage,
                    ["score"] = score.DeepClone(), ["boss_level"] = 1,
                    ["in_battle_detail"] = new JsonObject { ["score"] = score, ["boss_level"] = 1,
                        ["used_cost"] = 0, ["remaining_time_limit"] = slot == 0 ? 110 : 0, ["mvp_unit_id"] = unit }
                };
                var finish = await Ok("totalwar/battle_finish", finishBody);
                Assert.Equal(slot == 0 ? "110" : "0",
                    finish["user_totalwar_stage_deck_info"]!["result_info"]!["remaining_time_limit"]!.ToString());
                Assert.True(JsonNode.DeepEquals(finish, await Ok("totalwar/battle_finish", finishBody)));
                var snapshot = finish["user_totalwar_stage_deck_info"]!["deck"]!.AsObject();
                Assert.Equal("1", finish["user_totalwar_stage_deck_info"]!["reward_info"]!["drop_box_rank"]!.ToString());
                Assert.Equal(catalog.Stage(stage).RewardDropNum.ToString(),
                    finish["user_totalwar_stage_deck_info"]!["reward_info"]!["drop_box_num"]!.ToString());
                Assert.Equal(slot == 0 ? "1" : "0",
                    finish["user_totalwar_stage_deck_info"]!["reward_info"]!["boost_drop_box_num"]!.ToString());
                var position = Assert.Single(snapshot["positions"]!.AsArray())!.AsObject();
                Assert.Equal(frozenLevel.ToString(), position["level"]!.ToString());
                Assert.Equal("4", position["rank"]!.ToString());
                Assert.Equal("3", position["skill_max_step"]!.ToString());
                Assert.NotNull(position["synonyms"]);
                Assert.NotNull(position["synonym_max_hp"]);
                Assert.NotNull(position["skills"]);
                foreach (var skill in position["skills"]!.AsArray())
                {
                    Assert.NotNull(skill!["slot"]); Assert.NotNull(skill["id"]); Assert.NotNull(skill["level"]);
                }
                if (slot == 0)
                {
                    var equipment = Assert.Single(position["equipments"]!.AsArray())!;
                    Assert.Equal("991001", equipment["auth_id"]!.ToString());
                    Assert.Equal("11001", equipment["equipment_id"]!.ToString());
                    Assert.Equal("10", equipment["level"]!.ToString());
                    Assert.Equal("1", equipment["extended_count"]!.ToString());
                    Assert.Empty(equipment["skills"]!.AsArray());
                }
                frozenByStage[stage] = snapshot.DeepClone().AsObject();
            }
            var commit = new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = phase.EventPhase };
            var committed = await Ok("totalwar/commit_score", commit);
            Assert.Equal(1976, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
            Assert.True(JsonNode.DeepEquals(committed, await Ok("totalwar/commit_score", commit)));
            Assert.Equal(1976, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
            var skipped = await Ok("totalwar/commit_score_skip", new JsonObject
                { ["totalwar_id"] = 1, ["event_phase"] = phase.EventPhase, ["skip_num"] = 1 });
            Assert.NotEmpty(skipped["rewards"]!.AsArray());
            Assert.Equal(1952, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
            if (phase.EventPhase == 1)
            {
                // Old persisted best scores predate the extra-box field. The
                // frozen unit IDs must still supply their native extra drops.
                await scope.ExecuteAsync("""
                    UPDATE player_totalwar_battles SET result_json=jsonb_set(result_json,'{commit_snapshot}',
                        (SELECT jsonb_agg(entry-'boost_drop_box_num') FROM jsonb_array_elements(result_json->'commit_snapshot') entry))
                    WHERE user_id=@user_id AND totalwar_id=1 AND event_phase=1 AND result_json ? 'commit_snapshot';
                    """, session.Id);
                // Earn the full mirror price from normal commit/skip responses;
                // do not seed currency balances for this economy acceptance.
                // Native requests are capped at ten skips. Use distinct valid
                // requests to earn the remaining 48 runs without bypassing it.
                var baseReward = 0; var effectiveReward = 0;
                foreach (var skipCount in new[] { 10, 9, 8, 7, 6, 5, 3 })
                {
                    var many = await Ok("totalwar/commit_score_skip", new JsonObject
                        { ["totalwar_id"] = 1, ["event_phase"] = 1, ["skip_num"] = skipCount });
                    baseReward += int.Parse(many["extends_rewards"]!["base_reward"]!.ToString());
                    effectiveReward += int.Parse(many["extends_rewards"]!["effective_reward"]!.ToString());
                }
                Assert.Equal(800, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
                await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=239 WHERE user_id=@user_id;", session.Id);
                var refused = await protocol.PostEncryptedAsync(prefix + "/totalwar/commit_score_skip", session.Key,
                    new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = 1, ["skip_num"] = 10 },
                    session.UserId, session.Token, session.SessionId, operationId: "insufficient-stamina");
                Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
                Assert.Equal("4200", refused.Envelope["error"]!["code"]!.ToString());
                Assert.Equal("stamina_not_enough", refused.Envelope["error"]!["reason"]!.ToString());
                Assert.Equal("50", refused.Envelope["error"]!["btns"]![0]!["type"]!.ToString());
                Assert.Equal(239, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
                Assert.Equal(50, await scope.ScalarAsync("SELECT SUM(commit_count) FROM player_totalwar_mission_commits WHERE user_id=@user_id AND totalwar_id=1;", session.Id));
                Assert.Equal(4800, baseReward);
                Assert.Equal(2400, effectiveReward);
                Assert.Equal(7500, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id));
                var shop = await Ok("totalwar/shop_list", new JsonObject { ["totalwar_id"] = 1 });
                Assert.Equal(new[] { "301", "302", "303" }, shop["shop"]!["items"]!.AsArray()
                    .Select(i => i!["shop_category"]!.ToString()).Distinct().Order());
                var bought = await Buy(900010001);
                Assert.Equal("31261", bought["shop_item"]!["sale_any_id"]!.ToString());
                Assert.Equal(2500, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id));
                var missions = await Ok("mission/list");
                var contribution = missions["missions"]!.AsObject().SelectMany(p => p.Value!.AsArray())
                    .Single(m => m!["mission_id"]!.ToString() == "807010128")!;
                Assert.Equal("7500", contribution["progress"]!.ToString());
                var featured = missions["missions"]!.AsObject().SelectMany(p => p.Value!.AsArray())
                    .Single(m => m!["mission_id"]!.ToString() == "707010101")!;
                Assert.Equal("50", featured["progress"]!.ToString());
                await Ok("mission/reward_gain", new JsonObject
                    { ["mission_ids"] = new JsonArray(807010102, 807010103, 807010117, 807010128, 707010101) });
                var dustMaterial = await Buy(990010053);
                Assert.Equal("1033", dustMaterial["shop_item"]!["use_item_type"]!.ToString());
                Assert.Equal("3201", dustMaterial["shop_item"]!["sale_any_type"]!.ToString());
                var pieces = (await Ok("totalwar/top"))["user_totalwar_pieces"]!.AsArray();
                Assert.Equal(150, pieces.Count);
                var keep = int.Parse(pieces.First(p => int.Parse(p!["cost"]!.ToString()) <= 30)!["auth_id"]!.ToString());
                await Ok("totalwar/lock_totalwar_pieces", new JsonObject
                    { ["totalwar_id"] = 1, ["lock_auth_ids"] = new JsonArray(keep), ["unlock_auth_ids"] = new JsonArray() });
                await Ok("totalwar/edit_kaleidoscope", new JsonObject
                    { ["totalwar_id"] = 1, ["piece_auth_ids"] = new JsonArray(keep) });
                var dispose = new JsonObject { ["totalwar_id"] = 1, ["auth_ids"] = new JsonArray(pieces
                    .Where(p => int.Parse(p!["auth_id"]!.ToString()) != keep)
                    .Select(p => (JsonNode?)JsonValue.Create(int.Parse(p!["auth_id"]!.ToString()))).ToArray()) };
                var disposed = await Ok("totalwar/dispose_totalwar_pieces", dispose);
                Assert.True(JsonNode.DeepEquals(disposed, await Ok("totalwar/dispose_totalwar_pieces", dispose)));
                await Buy(990010053);
                Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id<>1;", session.Id));
            }
            var ranking = new JsonObject { ["totalwar_id"] = 1, ["rank_top"] = 1, ["rank_bottom"] = 10, ["is_self_record"] = 1 };
            foreach (var route in new[] { "high_score_ranking_list", "total_score_ranking_list", "high_score_ranking_detail", "total_score_ranking_detail" })
                await Ok("totalwar/" + route, ranking);
        }
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var restored = await Ok("totalwar/top");
        foreach (var row in restored["user_totalwar_stage_deck_infos"]!.AsArray())
            Assert.True(JsonNode.DeepEquals(frozenByStage[int.Parse(row!["stage_id"]!.ToString())], row["deck"]));
        Assert.Equal(12, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", session.Id));
        Assert.Equal(54, await scope.ScalarAsync("SELECT SUM(commit_count) FROM player_totalwar_mission_commits WHERE user_id=@user_id AND totalwar_id=1;", session.Id));
        Assert.Equal(explorationBefore, await Exploration());

        async Task<string> Exploration()
        {
            await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("SELECT to_jsonb(e)::text FROM player_ruin_explorations e WHERE user_id=@user;", connection);
            command.Parameters.AddWithValue("user", session.Id);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        Task<JsonObject> Buy(int id) => Ok("totalwar/shop_buy_item", new JsonObject
            { ["totalwar_id"] = 1, ["totalwar_shop_item_id"] = id, ["purchase_num"] = 1 });

        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body ?? new JsonObject(),
                session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            Assert.True(response.Envelope["error"] is null, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task InterruptedSecondStageKeepsFrozenDetailsUntilRecoveryThenRetiresAndCanRestartAndCommit(string prefix, bool restartEditedDeck)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(new TestClock());
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var equipmentIds = await scope.SeedAsync(session.Id);
        await scope.ExecuteAsync("""
            UPDATE player_units SET level=40,skill_max_step=3 WHERE user_id=@user_id AND unit_id=201;
            UPDATE player_equipments SET level=10 WHERE user_id=@user_id AND auth_id=@auth_id;
            INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at)
            VALUES(@user_id,201,0,1,400020101,2,NOW())
            ON CONFLICT(user_id,unit_id,learning_type,skill_slot) DO UPDATE SET skill_level=2;
            """, session.Id, equipmentIds[0]);
        var stages = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>()
            .Phases(1).Single(p => p.EventPhase == 1).StageIds;
        Assert.Equal(2, stages.Count);
        var firstDeck = ExpeditionDeckPolicyTests.Deck(1, 101);
        var secondDeck = ExpeditionDeckPolicyTests.Deck(2, 201, equipmentIds[0]);
        await Ok("deck/save_totalwar_decks", new JsonObject
            { ["decks"] = new JsonArray(firstDeck.DeepClone(), secondDeck.DeepClone()) });
        await Ok("totalwar/battle_start", Start(stages[0], firstDeck));
        var firstResult = (await Finish(stages[0], 101, 5152499))["user_totalwar_stage_deck_info"]!.DeepClone();
        await Ok("totalwar/battle_start", Start(stages[1], secondDeck));
        var frozen = await ReadJson("""
            SELECT result_json->'stage_deck' FROM player_totalwar_battles
            WHERE user_id=@user AND completed_at IS NULL;
            """);

        // The client left battle without a successful return/finish request,
        // then saved AUTO. That edit must not replace the active frozen deck.
        secondDeck["auto_settings"]!["auto_loop_start"] = 4;
        var saved = await Ok("deck/save_totalwar_decks", new JsonObject
            { ["decks"] = new JsonArray(secondDeck.DeepClone()) });
        Assert.Equal("4", saved["user_totalwar_deck_settings"]!.AsArray()
            .Single(d => d!["deck_id"]!.ToString() == "2")!["auto_loop_start"]!.ToString());
        await scope.ExecuteAsync("""
            UPDATE player_units SET level=41 WHERE user_id=@user_id AND unit_id=201;
            UPDATE player_equipments SET level=11 WHERE user_id=@user_id AND auth_id=@auth_id;
            UPDATE player_unit_skills SET skill_level=3 WHERE user_id=@user_id AND unit_id=201;
            """, session.Id, equipmentIds[0]);
        var battlesBefore = await ReadJson("""
            SELECT jsonb_agg(to_jsonb(b) ORDER BY stage_id) FROM player_totalwar_battles b WHERE user_id=@user;
            """);
        var top = await Ok("totalwar/top");
        Assert.Equal("50", Stage(top, stages[0])["status"]!.ToString());
        Assert.Equal("50", Stage(top, stages[1])["status"]!.ToString());
        Assert.True(JsonNode.DeepEquals(firstResult, Detail(top, stages[0])));
        var pending = Detail(top, stages[1]);
        BattleMechanismSnapshot.RemovePrivateState(frozen);
        Assert.True(JsonNode.DeepEquals(frozen, pending["deck"]));
        Assert.Equal("3", pending["deck"]!["auto_settings"]!["auto_loop_start"]!.ToString());
        var unit = Assert.Single(pending["deck"]!["positions"]!.AsArray())!;
        Assert.Equal("40", unit["level"]!.ToString());
        Assert.Equal("3", unit["skill_max_step"]!.ToString());
        Assert.Equal("2", Assert.Single(unit["skills"]!.AsArray())!["level"]!.ToString());
        Assert.Equal("10", Assert.Single(unit["equipments"]!.AsArray())!["level"]!.ToString());
        Assert.All(pending["score"]!.AsObject(), part => Assert.Equal("0", part.Value!.ToString()));
        Assert.All(pending["reward_info"]!.AsObject(), part => Assert.Equal("0", part.Value!.ToString()));
        Assert.True(JsonNode.DeepEquals(battlesBefore, await ReadJson("""
            SELECT jsonb_agg(to_jsonb(b) ORDER BY stage_id) FROM player_totalwar_battles b WHERE user_id=@user;
            """)));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind IN ('totalwar','specialized-event');", session.Id));
        var commitBody = new JsonObject { ["totalwar_id"] = 1, ["event_phase"] = 1 };
        await Rejected("totalwar/commit_score", commitBody, "totalwar_battle_running");
        if (restartEditedDeck)
        {
            // Leaving native combat does not necessarily send battle_return.
            // A saved edit followed by a fresh start must recover without login.
            await Ok("totalwar/battle_start", Start(stages[1], secondDeck));
            await Ok("totalwar/battle_start", Start(stages[1], secondDeck));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL;", session.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='retired';", session.Id));
        }
        else
        {
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            var afterReturn = await Ok("totalwar/top");
            Assert.Equal("90", Stage(afterReturn, stages[1])["status"]!.ToString());
            Assert.Single(afterReturn["user_totalwar_stage_deck_infos"]!.AsArray());
            Assert.True(JsonNode.DeepEquals(firstResult, Detail(afterReturn, stages[0])));
            Assert.Null(afterReturn["user_totalwar_battle"]);
            await Ok("totalwar/battle_start", Start(stages[1], secondDeck));
        }
        Assert.True(JsonNode.DeepEquals(firstResult, Detail(await Ok("totalwar/top"), stages[0])));
        var restarted = Detail(await Ok("totalwar/top"), stages[1]);
        Assert.Equal("4", restarted["deck"]!["auto_settings"]!["auto_loop_start"]!.ToString());
        Assert.Equal("41", restarted["deck"]!["positions"]![0]!["level"]!.ToString());
        var secondResult = (await Finish(stages[1], 201, 7000000))["user_totalwar_stage_deck_info"]!;
        var afterFinish = await Ok("totalwar/top");
        Assert.Equal(2, afterFinish["user_totalwar_stage_deck_infos"]!.AsArray().Count);
        Assert.True(JsonNode.DeepEquals(secondResult, Detail(afterFinish, stages[1])));
        Assert.True(JsonNode.DeepEquals(firstResult, Detail(afterFinish, stages[0])));
        var committed = await Ok("totalwar/commit_score", commitBody);
        var ledgerCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        var pieceCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", session.Id);
        var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id);
        Assert.True(JsonNode.DeepEquals(committed, await Ok("totalwar/commit_score", commitBody)));
        Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(pieceCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", session.Id));
        Assert.Equal(stamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id
                AND outcome='finished' AND (result_json->>'reward_committed')::boolean;
            """, session.Id));

        static JsonNode Stage(JsonObject body, int stage) => body["user_totalwar_stages"]!.AsArray()
            .Single(row => row!["stage_id"]!.ToString() == stage.ToString())!;
        static JsonNode Detail(JsonObject body, int stage) => body["user_totalwar_stage_deck_infos"]!.AsArray()
            .Single(row => row!["stage_id"]!.ToString() == stage.ToString() && row["deck_type"]!.ToString() == "1")!;
        static JsonObject Start(int stage, JsonObject source)
        {
            var deck = source.DeepClone().AsObject();
            deck.Remove("ruin_id");
            return new JsonObject { ["stage_id"] = stage, ["deck"] = deck };
        }
        Task<JsonObject> Finish(int stage, int unitId, long points)
        {
            var score = new JsonObject { ["chunk_36_25"] = 0L, ["chunk_24_13"] = 0L, ["chunk_12_1"] = points };
            return Ok("totalwar/battle_finish", new JsonObject
            {
                ["totalwar_id"] = 1, ["event_phase"] = 1, ["stage_id"] = stage,
                ["score"] = score.DeepClone(), ["boss_level"] = 1,
                ["in_battle_detail"] = new JsonObject { ["score"] = score, ["boss_level"] = 1,
                    ["used_cost"] = 0, ["remaining_time_limit"] = 0, ["mvp_unit_id"] = unitId }
            });
        }
        async Task<JsonNode> ReadJson(string sql)
        {
            await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var query = new Npgsql.NpgsqlCommand(sql, connection);
            query.Parameters.AddWithValue("user", session.Id);
            return JsonNode.Parse((string)(await query.ExecuteScalarAsync())!)!;
        }
        Task<ProtocolHttpResponse> Post(string route, JsonObject? body = null) => protocol.PostEncryptedAsync(
            prefix + "/" + route, session.Key, body ?? new JsonObject(), session.UserId, session.Token, session.SessionId);
        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await Post(route, body);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope["error"]?.ToJsonString());
            Assert.True(response.Envelope["error"] is null, response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
        async Task Rejected(string route, JsonObject body, string code)
        {
            var response = await Post(route, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("4200", response.Envelope["error"]!["code"]!.ToString());
            Assert.Equal(code, response.Envelope["error"]!["reason"]!.ToString());
            Assert.Equal("50", response.Envelope["error"]!["btns"]![0]!["type"]!.ToString());
        }
    }

    [Theory]
    [InlineData("/api", 1, 2)]
    [InlineData("/api0000", 1, 2)]
    [InlineData("/api", 2, 1)]
    [InlineData("/api0000", 2, 1)]
    [InlineData("/api", 5, 1)]
    [InlineData("/api0000", 5, 1)]
    public async Task UpdatingOneFieldAfterFullConfirmationRetainsOtherFieldsAndReplaysOnce(
        string prefix, int eventId, int phase)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new TestClock { Now = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero).AddDays((phase - 1) * 7) };
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", (phase == 2).ToString());
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", eventId.ToString());
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step,level)
            VALUES(@user_id,101,4,3,40),(@user_id,201,4,3,40),(@user_id,301,4,3,40),
                (@user_id,401,4,3,40),(@user_id,501,4,3,40),(@user_id,16004,4,3,40)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3,level=40;
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,100,2000,0,'2026-10-01') ON CONFLICT(user_id) DO UPDATE SET current_stamina=2000;
            """, session.Id);
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var definition = catalog.Phases(eventId).Single(p => p.EventPhase == phase);
        var units = new[] { 101, 201, 301, 401, 501, 16004 };
        Assert.InRange(definition.StageIds.Count, 2, units.Length);
        var commit = new JsonObject { ["totalwar_id"] = eventId, ["event_phase"] = phase };
        await Rejected("totalwar/commit_score", commit, "totalwar_stages_incomplete");
        for (var i = 0; i < definition.StageIds.Count; i++) await Battle(i);
        await Ok("totalwar/commit_score", commit);
        var oldHistory = (await Ok("totalwar/top"))["user_totalwar_stage_deck_infos"]!.DeepClone();
        var oldScore = await scope.ScalarAsync($"SELECT total_score_12_1 FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={eventId};", session.Id);
        var otherExp = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", session.Id);
        clock.Now += TimeSpan.FromMinutes(1);
        await Battle(0);
        var before = await Ok("totalwar/top");
        var staminaBefore = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id);
        var partial = await Ok("totalwar/commit_score", commit);
        Assert.Equal(definition.StageIds.Sum(stage => catalog.Stage(stage).RewardUserExp).ToString(), partial["reward"]!["user_exp"]!.ToString());
        Assert.Equal(definition.StageIds.Count, partial["reward_details"]!.AsArray().Count);
        var pages = partial["user_totalwar_stage_deck_infos"]!.AsArray().OfType<JsonObject>()
            .Where(row => row["totalwar_id"]!.ToString() == eventId.ToString() &&
                row["event_phase"]!.ToString() == phase.ToString() && row["deck_type"]!.ToString() == "2" &&
                before["user_totalwar_stages"]!.AsArray().Any(stage => stage!["stage_id"]!.ToString() == row["stage_id"]!.ToString() && stage["status"]!.ToString() == "50"))
            .ToArray();
        Assert.Equal(definition.StageIds.Order(), pages.Select(row => int.Parse(row["stage_id"]!.ToString())).Order());
        Assert.Equal(oldScore + 1000 * definition.StageIds.Count, await scope.ScalarAsync($"SELECT total_score_12_1 FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={eventId};", session.Id));
        Assert.Equal(otherExp + catalog.Stage(definition.StageIds[1]).RewardUnitExp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", session.Id));
        Assert.Equal(staminaBefore - (eventId is 1 or 2 ? 24 : definition.ScoreCommitCost),
            await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", session.Id));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        Assert.True(JsonNode.DeepEquals(partial, await Ok("totalwar/commit_score", commit)));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(definition.StageIds.Count + 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND (result_json->>'reward_committed')::boolean;", session.Id));
        var top = await Ok("totalwar/top");
        Assert.Equal(definition.StageIds.Count, top["user_totalwar_stage_deck_infos"]!.AsArray().Count(row =>
            row!["totalwar_id"]!.ToString() == eventId.ToString() &&
            row["event_phase"]!.ToString() == phase.ToString() && row["deck_type"]!.ToString() == "2"));
        foreach (var old in oldHistory.AsArray().OfType<JsonObject>().Where(r => r["deck_type"]!.ToString() == "1" && r["stage_id"]!.ToString() != definition.StageIds[0].ToString()))
            Assert.Contains(top["user_totalwar_stage_deck_infos"]!.AsArray(), row => JsonNode.DeepEquals(old, row));
        var skip = commit.DeepClone().AsObject(); skip["skip_num"] = 1;
        var skipped = await Ok("totalwar/commit_score_skip", skip);
        Assert.Equal(definition.StageIds.Count, skipped["reward_details"]!.AsArray().Count);
        Assert.Equal(definition.StageIds.Count, skipped["rewards_by_stage_id"]!.AsArray().Count);
        Assert.Equal(otherExp + 2 * catalog.Stage(definition.StageIds[1]).RewardUnitExp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", session.Id));

        async Task Battle(int index)
        {
            var deck = ExpeditionDeckPolicyTests.Deck(index + 1, units[index]); deck.Remove("ruin_id");
            var identity = new JsonObject { ["totalwar_id"] = eventId, ["event_phase"] = phase, ["stage_id"] = definition.StageIds[index] };
            var start = identity.DeepClone().AsObject(); start["deck"] = deck;
            await Ok("totalwar/battle_start", start);
            var finish = identity.DeepClone().AsObject(); finish["boss_level"] = 1;
            finish["score"] = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = 1000 };
            finish["in_battle_detail"] = new JsonObject { ["remaining_time_limit"] = 0, ["mvp_unit_id"] = units[index] };
            await Ok("totalwar/battle_finish", finish);
        }
        Task<ProtocolHttpResponse> Post(string route, JsonObject body) => protocol.PostEncryptedAsync(
            prefix + "/" + route, session.Key, body, session.UserId, session.Token, session.SessionId);
        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await Post(route, body ?? new JsonObject());
            Assert.Null(response.Envelope["error"]);
            return protocol.DecryptResponseBody(response, session.Key);
        }
        async Task Rejected(string route, JsonObject body, string reason)
        {
            var response = await Post(route, body);
            Assert.Equal(reason, response.Envelope["error"]!["reason"]!.ToString());
        }
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
