using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Xunit.Abstractions;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed partial class PostgresTotalWarSettlementTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task TubeJadeCommitSkipAndLegacyReplayUseCurrentBalanceWithoutRegranting(bool missingLegacyField)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61066);
        await scope.ExecuteAsync("""
            UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
                VALUES(@user_id,1050,0,4300,NOW());
            """, player.UserId);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        var first = await Run(fixture.Flow, player, "totalwar_commit_score", "jade-commit", CommitBody(), now);
        Assert.Equal("4300", first["updated_user_data"]!["user_status"]!["gacha_reduction_point"]!.ToString());
        var skipBody = CommitBody(); skipBody["skip_num"] = 1;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "jade-skip", skipBody, now);
        Assert.Equal("4300", skipped["updated_user_data"]!["user_status"]!["gacha_reduction_point"]!.ToString());
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        await scope.ExecuteAsync("""
            UPDATE player_asset_balances SET amount=2300 WHERE user_id=@user_id AND assortment_type=1050;
            """, player.UserId);
        var rewrite = missingLegacyField
            ? "(response_json::jsonb #- '{updated_user_data,user_status,gacha_reduction_point}')::text"
            : "jsonb_set(response_json::jsonb,'{updated_user_data,user_status,gacha_reduction_point}','\"0\"'::jsonb)::text";
        await scope.ExecuteAsync($"UPDATE player_operations SET response_json={rewrite} WHERE user_id=@user_id AND operation_id IN ('jade-commit','jade-skip');", player.UserId);
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        foreach (var (route, operation, body, frozen) in new[] {
            ("totalwar_commit_score", "jade-commit", CommitBody(), first),
            ("totalwar_commit_score_skip", "jade-skip", skipBody, skipped) })
        {
            var replay = await Run(rebuilt.Flow, player, route, operation, body, now.AddSeconds(1));
            Assert.Equal("2300", replay["updated_user_data"]!["user_status"]!["gacha_reduction_point"]!.ToString());
            frozen["updated_user_data"]!["user_status"]!["gacha_reduction_point"] = "2300";
            Assert.True(JsonNode.DeepEquals(frozen, replay));
        }
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(2300, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1050;", player.UserId));
    }
    [Theory]
    [InlineData(1, 1, 0, 0, true, 0, false)]
    [InlineData(1, 1, 0, 0, false, 0, false)]
    [InlineData(2, 1, 0, 2, true, 20, false)]
    [InlineData(1, 2, 2, 0, false, 20, false)]
    [InlineData(1, 1, 2, 0, true, 20, true)]
    [InlineData(1, 1, 0, 2, false, 20, false)]
    public async Task SkipContributionUsesLatestFrozenGuestFieldLimitAndSlots(
        int bestFields, int latestFields, int bestSlots, int latestSlots,
        bool latestBoosted, int saturatedMirrors, bool legacySlots)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString, eventPoint: 100);
        var player = await SeedPlayerAsync(scope, 61065);
        await scope.ExecuteAsync("""
            UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
                VALUES(@user_id,8301,4,3),(@user_id,11404,4,3),(@user_id,16806,4,3),(@user_id,20301,4,3);
            """, player.UserId);
        var mirrors = saturatedMirrors > 0
            ? Enumerable.Repeat(21071, saturatedMirrors).ToArray()
            : new[] { 21071, 31332, 31332, 31331, 31323 };
        for (var i = 0; i < mirrors.Length; i++)
            await scope.ExecuteAsync($"""
                INSERT INTO player_equipments(user_id,equipment_id,got_at,updated_at)
                VALUES(@user_id,{mirrors[i]},NOW(),NOW());
                """, player.UserId);
        JsonArray Snapshot(int fields, int slots, bool boosted, int score, bool legacy = false) => new(
            Enumerable.Range(0, fields).Select(index =>
            {
                var deck = StartBody(42 + index, 101)["deck"]!.DeepClone().AsObject();
                deck["deck_id"] = index + 1;
                if (index == 0)
                    deck["positions"]!.AsArray().Add(new JsonObject
                    {
                        ["pos"] = 6, ["unit_id"] = boosted ? 11404 : 201, ["equipments"] = new JsonArray(),
                        ["mercenary"] = new JsonObject { ["mercenary_info"] = new JsonObject
                        { ["unit_id"] = boosted ? 11404 : 201, ["equipments"] = new JsonArray() } }
                    });
                var row = new JsonObject
                {
                    ["battle_id"] = Guid.NewGuid().ToString(), ["stage_id"] = 42 + index,
                    ["boss_level"] = 1, ["deck"] = deck, ["boost_drop_box_num"] = 0,
                    ["score"] = new JsonObject { ["chunk_36_25"] = "0", ["chunk_24_13"] = "0", ["chunk_12_1"] = score.ToString() }
                };
                if (!legacy) row["extended_equipment_slots"] = index == 0 ? slots : 0;
                return (JsonNode)row;
            }).ToArray());
        var now = DateTimeOffset.UtcNow;
        async Task SaveSnapshot(string operation, JsonArray snapshot, DateTimeOffset at)
        {
            var receipt = new JsonObject { ["totalwar_id"] = TotalWarId, ["event_phase"] = EventPhase, ["snapshot"] = snapshot };
            await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("""
                INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
                VALUES(@user,'specialized/totalwar_retained_commit',@operation,'fixture','completed',@response,@at,@at,@at);
                """, connection);
            command.Parameters.AddWithValue("user", player.UserId); command.Parameters.AddWithValue("operation", operation);
            command.Parameters.AddWithValue("response", receipt.ToJsonString()); command.Parameters.AddWithValue("at", at);
            await command.ExecuteNonQueryAsync();
        }
        await SaveSnapshot("contribution-best", Snapshot(bestFields, bestSlots, !latestBoosted, 1000), now.AddMinutes(-2));
        await SaveSnapshot("contribution-latest", Snapshot(latestFields, latestSlots, latestBoosted, 1, legacySlots), now.AddMinutes(-1));
        var mirrorBonus = saturatedMirrors > 0 ? Math.Min(saturatedMirrors, latestFields * 10 + latestSlots + 2) * 20 : 160;
        var expected = 100 + 200 + mirrorBonus + (latestBoosted ? 50 : 0);
        var beforeStamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        var body = CommitBody(); body["skip_num"] = 1;
        var first = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "contribution-new", body, now);
        Assert.Equal("100", first["extends_rewards"]!["base_reward"]!.ToString());
        Assert.Equal((expected - 100).ToString(), first["extends_rewards"]!["effective_reward"]!.ToString());
        Assert.Equal(expected, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", player.UserId));
        Assert.Equal(expected, await scope.ScalarAsync("SELECT SUM(delta)::bigint FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-event';", player.UserId));
        Assert.Equal(bestFields, first["rewards_by_stage_id"]!.AsArray().Count);
        Assert.Equal(latestFields, first["reward_details"]!.AsArray().Count);
        Assert.Equal((bestFields * 1000).ToString(), first["updated_user_data"]!["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.ToString());
        using var rebuilt = new SettlementFixture(scope.ConnectionString, eventPoint: 100);
        var replay = await Run(rebuilt.Flow, player, "totalwar_commit_score_skip", "contribution-new", body, now.AddSeconds(1));
        Assert.True(JsonNode.DeepEquals(first, replay));
        Assert.Equal(expected, await scope.ScalarAsync("SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", player.UserId));
        Assert.Equal(beforeStamina - fixture.Phase.ScoreCommitCost, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        if (bestFields == 1 && latestFields == 1 && latestBoosted && saturatedMirrors == 0)
        {
            // A receipt frozen by the previous implementation must not be
            // recalculated or paid again after the contribution fix.
            var oldReceipt = first.DeepClone().AsObject();
            oldReceipt["extends_rewards"]!["effective_reward"] = "360";
            await using var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new Npgsql.NpgsqlCommand("""
                UPDATE player_operations SET response_json=@response
                WHERE user_id=@user AND route='specialized/totalwar_commit_score_skip' AND operation_id='contribution-new';
                """, connection);
            command.Parameters.AddWithValue("user", player.UserId);
            command.Parameters.AddWithValue("response", oldReceipt.ToJsonString());
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
            var oldReplay = await Run(rebuilt.Flow, player, "totalwar_commit_score_skip", "contribution-new", body, now.AddSeconds(1));
            Assert.True(JsonNode.DeepEquals(oldReceipt, oldReplay));
            Assert.Equal(expected, await scope.ScalarAsync("SELECT SUM(delta)::bigint FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-event';", player.UserId));
            Assert.Equal(beforeStamina - fixture.Phase.ScoreCommitCost, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        }
        body["skip_num"] = 10;
        var ten = await Run(rebuilt.Flow, player, "totalwar_commit_score_skip", "contribution-ten", body, now.AddSeconds(2));
        Assert.Equal((expected * 10 - 1000).ToString(), ten["extends_rewards"]!["effective_reward"]!.ToString());
        Assert.Equal(expected * 11, await scope.ScalarAsync("SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", player.UserId));
    }

    [Theory]
    [InlineData("native-replay", 1, 2, true)]
    [InlineData("native-new", 16, 2, false)]
    [InlineData("native-count-change", 1, 3, false)]
    [InlineData("explicit-new", 1, 2, false)]
    [InlineData("explicit-replay", 1, 2, true)]
    [InlineData("body-new", 1, 2, false)]
    [InlineData("body-replay", 16, 2, true)]
    public async Task ConsecutiveSkipsComparePersistedExperienceReceiptsAndStamina(
        string scenario, int seconds, int secondCount, bool replayExpected)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61055);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;", player.UserId);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "continuous-commit", CommitBody(), now);
        async Task<(long Exp, long Stamina, long Ledger, long Receipts)> State() => (
            await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId),
            await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId),
            await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId),
            await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/totalwar_skip_participation';", player.UserId));
        static long ProjectedExp(JsonObject response) => long.Parse(response["updated_user_data"]!["user_units"]!
            .AsArray().Single(unit => unit!["unit_id"]!.ToString() == "101")!["exp"]!.ToString(), CultureInfo.InvariantCulture);
        var native = scenario.StartsWith("native", StringComparison.Ordinal);
        var bodyId = scenario.StartsWith("body", StringComparison.Ordinal);
        var firstBody = CommitBody(); firstBody["skip_num"] = 2;
        if (bodyId) firstBody["request_id"] = "continuous-first";
        var before = await State();
        var first = await fixture.Flow.ExecuteAsync(player, "totalwar_commit_score_skip", firstBody,
            native ? null : bodyId ? "shared-header" : "continuous-first", now.AddSeconds(1), CancellationToken.None);
        var afterFirst = await State();
        var secondBody = CommitBody(); secondBody["skip_num"] = secondCount;
        if (bodyId) secondBody["request_id"] = replayExpected ? "continuous-first" : "continuous-second";
        // Rebuilding the service must not change durable native replay behavior.
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        var secondOperation = native || bodyId && replayExpected ? null : bodyId ? "shared-header" :
            scenario == "explicit-replay" ? "continuous-first" : "continuous-second";
        var second = await rebuilt.Flow.ExecuteAsync(player, "totalwar_commit_score_skip", secondBody,
            secondOperation,
            now.AddSeconds(1 + seconds), CancellationToken.None);
        var afterSecond = await State();
        var reward = fixture.Catalog.Stage(42).RewardUnitExp;
        Assert.Equal(reward * 2, afterFirst.Exp - before.Exp);
        Assert.Equal(fixture.Phase.ScoreCommitCost * 2, before.Stamina - afterFirst.Stamina);
        Assert.Equal(1, afterFirst.Receipts);
        Assert.Equal(afterFirst.Exp, ProjectedExp(first));
        Assert.True(afterFirst.Ledger > before.Ledger);
        Assert.Equal(replayExpected ? 0 : reward * secondCount, afterSecond.Exp - afterFirst.Exp);
        Assert.Equal(replayExpected ? 0 : fixture.Phase.ScoreCommitCost * secondCount,
            afterFirst.Stamina - afterSecond.Stamina);
        Assert.Equal(replayExpected ? 1 : 2, afterSecond.Receipts);
        Assert.Equal(afterSecond.Exp, ProjectedExp(second));
        Assert.Equal(replayExpected, JsonNode.DeepEquals(first, second));
        if (replayExpected) Assert.Equal(afterFirst.Ledger, afterSecond.Ledger);
        else Assert.True(afterSecond.Ledger > afterFirst.Ledger);
        Assert.Equal((reward * (replayExpected ? 2 : secondCount)).ToString(CultureInfo.InvariantCulture),
            Assert.Single(second["reward_details"]!.AsArray())!["unit_exp"]!.ToString());
        output.WriteLine(JsonSerializer.Serialize(new { scenario, first_delta = afterFirst.Exp - before.Exp,
            second_delta = afterSecond.Exp - afterFirst.Exp, response_delta = ProjectedExp(second) - ProjectedExp(first),
            second_stamina_cost = afterFirst.Stamina - afterSecond.Stamina,
            second_ledger_rows = afterSecond.Ledger - afterFirst.Ledger, receipts = afterSecond.Receipts }));
    }

    [Fact]
    public async Task BodyNumberedSkipsConcurrentRebuildAndChangedCountProtectSettlement()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61057);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;", player.UserId);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "body-commit", CommitBody(), now);
        var staminaBefore = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        var expBefore = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        var body = CommitBody(); body["skip_num"] = 2; body["request_id"] = "lf-shop-body-race-0001";
        var results = await Task.WhenAll(
            fixture.Flow.ExecuteAsync(player, "totalwar_commit_score_skip", body.DeepClone().AsObject(), "header-a", now, CancellationToken.None),
            fixture.Flow.ExecuteAsync(player, "totalwar_commit_score_skip", body.DeepClone().AsObject(), "header-b", now, CancellationToken.None));
        Assert.True(JsonNode.DeepEquals(results[0], results[1]));
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        var replay = await rebuilt.Flow.ExecuteAsync(player, "totalwar_commit_score_skip", body,
            null, now.AddMinutes(1), CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(results[0], replay));
        var altered = body.DeepClone().AsObject(); altered["skip_num"] = 3;
        var error = await Assert.ThrowsAsync<ProtocolException>(() => rebuilt.Flow.ExecuteAsync(player,
            "totalwar_commit_score_skip", altered, null, now.AddMinutes(2), CancellationToken.None));
        Assert.Equal("specialized_operation_conflict", error.Code);
        Assert.Equal(staminaBefore - fixture.Phase.ScoreCommitCost * 2,
            await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(expBefore + fixture.Catalog.Stage(42).RewardUnitExp * 2,
            await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id
            AND route='specialized/totalwar_commit_score_skip' AND operation_id='lf-shop-body-race-0001' AND state='completed';
            """, player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/totalwar_skip_participation';", player.UserId));
    }

    [Theory]
    [InlineData("\"\"")]
    [InlineData("\"bad/id\"")]
    [InlineData("\"编号\"")]
    [InlineData("123")]
    [InlineData("true")]
    [InlineData("{}")]
    [InlineData("[]")]
    public async Task InvalidBodySkipNumberCannotFallBackToHeaderOrSpendAssets(string json)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61058);
        var body = CommitBody(); body["skip_num"] = 2; body["request_id"] = JsonNode.Parse(json);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => fixture.Flow.ExecuteAsync(player,
            "totalwar_commit_score_skip", body, "valid-header", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal("operation_id_invalid", error.Code);
        Assert.Equal(StartingStamina,
            await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
    }

    [Theory]
    [InlineData(31, 0)]
    [InlineData(31, 1)]
    [InlineData(150, 0)]
    public async Task ConsecutiveSkipsAtExperienceCapRemainNewPaidOperations(int level, int remaining)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61056);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;", player.UserId);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "cap-commit", CommitBody(), now);
        var catalog = BattleGrowthCatalog.LoadFromContentRoot(ServerContentRoot);
        var cap = level == 150 ? catalog.UnitLevels[^1].CumulativeExp : catalog.UnitLevels[level].CumulativeExp - 1;
        await scope.ExecuteAsync($"UPDATE player_units SET level={level},exp={cap - remaining} WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        var body = CommitBody(); body["skip_num"] = 2;
        for (var i = 0; i < 2; i++)
        {
            var expBefore = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
            var staminaBefore = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
            var ledgerBefore = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
            var response = await Run(fixture.Flow, player, "totalwar_commit_score_skip", $"cap-skip-{i}", body, now.AddSeconds(i + 1));
            var expAfter = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
            Assert.Equal(cap, expAfter);
            Assert.Equal(i == 0 ? remaining : 0, expAfter - expBefore);
            Assert.Equal(staminaBefore - fixture.Phase.ScoreCommitCost * 2,
                await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
            Assert.True(await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId) > ledgerBefore);
            Assert.Equal((fixture.Catalog.Stage(42).RewardUnitExp * 2).ToString(CultureInfo.InvariantCulture),
                Assert.Single(response["reward_details"]!.AsArray())!["unit_exp"]!.ToString());
            output.WriteLine(JsonSerializer.Serialize(new { level, remaining, sweep = i + 1, delta = expAfter - expBefore,
                stamina_cost = fixture.Phase.ScoreCommitCost * 2 }));
        }
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/totalwar_skip_participation';", player.UserId));
    }

    [Theory]
    [InlineData(90, 1_000_001L)]
    [InlineData(110, 1_000_001L)]
    [InlineData(160, 999_999_999_999L)]
    public async Task NativeEffectiveRemainingTimeAndHighScoresSettleOnce(int remaining, long damage)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61051);
        var now = DateTimeOffset.UtcNow;
        await Run(fixture.Flow, player, "totalwar_battle_start", "effective-time-start", StartBody(42, 101), now);
        var finish = FinishBody(42, 101);
        finish["boss_level"] = 55;
        finish["score"] = new JsonObject
        {
            ["chunk_36_25"] = damage == 999_999_999_999L ? 123_456_789_012L : 0,
            ["chunk_24_13"] = 0, ["chunk_12_1"] = damage
        };
        finish["in_battle_detail"] = new JsonObject
        {
            ["score"] = finish["score"]!.DeepClone(), ["boss_level"] = 55,
            ["used_cost"] = 99, ["remaining_time_limit"] = remaining, ["mvp_unit_id"] = 101
        };
        var result = await Run(fixture.Flow, player, "totalwar_battle_finish", "effective-time-finish", finish, now);
        Assert.Equal(remaining.ToString(CultureInfo.InvariantCulture),
            result["user_totalwar_stage_deck_info"]!["result_info"]!["remaining_time_limit"]!.ToString());
        var settled = await Run(fixture.Flow, player, "totalwar_commit_score", "effective-time-commit", CommitBody(), now);
        var after = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        Assert.True(after > 0);
        var replay = await Run(fixture.Flow, player, "totalwar_commit_score", "effective-time-commit", CommitBody(), now);
        Assert.True(JsonNode.DeepEquals(settled, replay));
        Assert.Equal(after, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished';", player.UserId));
    }

    [Theory]
    [InlineData("negative-time")]
    [InlineData("wrong-stage")]
    [InlineData("invalid-score")]
    public async Task EffectiveTimeCompatibilityKeepsInvalidResultsAtomic(string scenario)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61052);
        var now = DateTimeOffset.UtcNow;
        await Run(fixture.Flow, player, "totalwar_battle_start", "invalid-time-start", StartBody(42, 101), now);
        var finish = FinishBody(42, 101);
        finish["in_battle_detail"]!["remaining_time_limit"] = 110;
        if (scenario == "negative-time") finish["in_battle_detail"]!["remaining_time_limit"] = -1;
        if (scenario == "wrong-stage") finish["stage_id"] = 43;
        if (scenario == "invalid-score") finish["score"]!["chunk_12_1"] = -1;
        await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player, "totalwar_battle_finish", "invalid-time-finish", finish, now));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
    }

    [Fact]
    public async Task RepeatedStageWithDifferentDeckKeepsExperiencePageAndRecipientsAligned()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61053);
        var now = DateTimeOffset.UtcNow;
        await Run(fixture.Flow, player, "totalwar_battle_start", "first-deck-start", StartBody(42, 101), now);
        await Run(fixture.Flow, player, "totalwar_battle_finish", "first-deck-finish", FinishBody(42, 101), now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "first-deck-commit", CommitBody(), now);
        var firstExp = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        var start = StartBody(42, 201);
        start["deck"]!["deck_id"] = 2;
        await Run(fixture.Flow, player, "totalwar_battle_start", "second-deck-start", start, now.AddMinutes(1));
        var finished = await Run(fixture.Flow, player, "totalwar_battle_finish", "second-deck-finish", FinishBody(42, 201), now.AddMinutes(1));
        Assert.Equal("2", finished["user_totalwar_stage_deck_info"]!["deck"]!["deck_id"]!.ToString());
        var committed = await Run(fixture.Flow, player, "totalwar_commit_score", "second-deck-commit", CommitBody(), now.AddMinutes(1));
        var page = Assert.Single(committed["user_totalwar_stage_deck_infos"]!.AsArray(),
            row => row!["stage_id"]!.ToString() == "42" && row["deck_type"]!.ToString() == "2");
        Assert.Equal("2", page!["deck"]!["deck_id"]!.ToString());
        Assert.Equal("2", Assert.Single(committed["reward_details"]!.AsArray())!["deck_id"]!.ToString());
        Assert.True(await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", player.UserId) > 0);
        Assert.Equal(firstExp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
    }

    [Theory]
    [InlineData(22)]
    [InlineData(180)]
    [InlineData(7200)]
    public async Task DelayedNativeConfirmationReplaysReceiptUntilNextBattle(int seconds)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61059);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        var first = await fixture.Flow.ExecuteAsync(player, "totalwar_commit_score", CommitBody(), null, now, CancellationToken.None);
        var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        var exp = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        var replay = await rebuilt.Flow.ExecuteAsync(player, "totalwar_commit_score", CommitBody(), null, now.AddSeconds(seconds), CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(first, replay));
        Assert.Equal(stamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(exp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_mission_commits WHERE user_id=@user_id;", player.UserId));
        await Run(rebuilt.Flow,player,"totalwar_battle_start","next-retry-start",StartBody(42,101),now.AddSeconds(seconds+1));
        await Run(rebuilt.Flow,player,"totalwar_battle_finish","next-retry-finish",FinishBody(42,101),now.AddSeconds(seconds+1));
        var next = await rebuilt.Flow.ExecuteAsync(player, "totalwar_commit_score", CommitBody(), null, now.AddSeconds(seconds + 2), CancellationToken.None);
        Assert.False(JsonNode.DeepEquals(first, next));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_mission_commits WHERE user_id=@user_id;", player.UserId));
    }

    [Theory]
    [InlineData("running", 90)]
    [InlineData("finished", 90)]
    [InlineData("retired", 90)]
    [InlineData("finished-twice", 90)]
    public async Task NativeStageWithdrawalHandlesUnconfirmedResultsAndStalePagesWithoutRewards(string state, int expectedStatus)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61055);
        var now = DateTimeOffset.UtcNow;
        await Run(fixture.Flow, player, "totalwar_battle_start", "withdraw-start", StartBody(42, 101), now);
        if (state is "finished" or "finished-twice")
            await Run(fixture.Flow, player, "totalwar_battle_finish", "withdraw-finish", FinishBody(42, 101), now);
        if (state == "finished-twice")
        {
            await Run(fixture.Flow, player, "totalwar_battle_start", "withdraw-second-start", StartBody(42, 101), now.AddSeconds(1));
            await Run(fixture.Flow, player, "totalwar_battle_finish", "withdraw-second-finish", FinishBody(42, 101), now.AddSeconds(1));
        }
        if (state == "retired")
            await Run(fixture.Flow, player, "totalwar_battle_return", "first-withdraw", new JsonObject(), now);
        var exp = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        var body = CommitBody(); body["stage_id"] = 42;
        var returned = await Run(fixture.Flow, player, "totalwar_battle_return", "stage-withdraw", body, now.AddSeconds(2));
        Assert.Equal(expectedStatus.ToString(CultureInfo.InvariantCulture), returned["user_totalwar_stage"]!["status"]!.ToString());
        Assert.Equal("42", returned["user_totalwar_stage"]!["stage_id"]!.ToString());
        Assert.Null(returned["user_totalwar_battle"]);
        var top = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject { ["totalwar_id"] = TotalWarId }, now.AddSeconds(2));
        Assert.Equal(expectedStatus.ToString(CultureInfo.InvariantCulture), top["user_totalwar_stages"]!.AsArray()
            .Single(row => row!["stage_id"]!.ToString() == "42")!["status"]!.ToString());
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        var retried = await Run(rebuilt.Flow, player, "totalwar_battle_return", "stage-withdraw-after-top", body, now.AddSeconds(20));
        Assert.True(JsonNode.DeepEquals(returned, retried));
        Assert.Equal(exp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
        Assert.Equal(stamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(state == "finished-twice" ? 2 : 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='retired';", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id AND stage_id=42 AND deck_type=1;", player.UserId));
        await Run(rebuilt.Flow, player, "totalwar_battle_start", "withdraw-restart", StartBody(42, 101), now.AddSeconds(20));
    }

    [Fact]
    public async Task StageWithdrawalPreservesConfirmedBattleAndItsFrozenGrowthRoster()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61058);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "confirmed-before-withdraw", CommitBody(), now);
        var body = CommitBody(); body["stage_id"] = 42;
        var returned = await Run(fixture.Flow, player, "totalwar_battle_return", "confirmed-withdraw", body, now);
        Assert.Equal("90", returned["user_totalwar_stage"]!["status"]!.ToString());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished' AND (result_json->>'reward_committed')::boolean;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stage_deck_infos WHERE user_id=@user_id AND deck_type=2;", player.UserId));
    }

    [Fact]
    public async Task StageWithdrawalTargetsPendingResultAndKeepsOtherRunningBattle()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61056);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await Run(fixture.Flow, player, "totalwar_battle_start", "other-stage-start", StartBody(43, 201), now);
        var body = CommitBody(); body["stage_id"] = 42;
        var returned = await Run(fixture.Flow, player, "totalwar_battle_return", "targeted-withdraw", body, now);
        Assert.Equal("42", returned["user_totalwar_stage"]!["stage_id"]!.ToString());
        Assert.Equal("43", returned["user_totalwar_battle"]!["stage_id"]!.ToString());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND stage_id=43 AND completed_at IS NULL;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND stage_id=42 AND outcome='retired';", player.UserId));
    }

    [Theory]
    [InlineData("totalwar_id", 1)]
    [InlineData("event_phase", 2)]
    public async Task StageWithdrawalRejectsWrongIdentityWithoutRetiringRunningBattle(string field, int value)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61057);
        var now = DateTimeOffset.UtcNow;
        await Run(fixture.Flow, player, "totalwar_battle_start", "identity-start", StartBody(42, 101), now);
        var body = CommitBody(); body["stage_id"] = 42; body[field] = value;
        await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player, "totalwar_battle_return", "wrong-withdraw", body, now));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL;", player.UserId));
    }

    private const int TotalWarId = 5;

    [Fact]
    public async Task PhaseTransitionKeepsOccupationAllowsOldSkipAndSeparatesRankings()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new PhaseClock(DateTimeOffset.UtcNow);
        using var fixture = new SettlementFixture(scope.ConnectionString, clock: clock);
        var first = await SeedPlayerAsync(scope, 61061);
        var second = await SeedPlayerAsync(scope, 61062);
        async Task Commit(FriendSession player, int phase, int stage, int score, string key)
        {
            var start = StartBody(stage, 101); start["event_phase"] = phase;
            var finish = FinishBody(stage, 101); finish["event_phase"] = phase;
            finish["score"]!["chunk_12_1"] = score;
            await Run(fixture.Flow, player, "totalwar_battle_start", key+"-start", start, clock.Now);
            await Run(fixture.Flow, player, "totalwar_battle_finish", key+"-finish", finish, clock.Now);
            await Run(fixture.Flow, player, "totalwar_commit_score", key+"-commit",
                new JsonObject { ["totalwar_id"] = 5, ["event_phase"] = phase }, clock.Now);
        }
        await Commit(first, 1, 42, 90000, "phase1-first");
        await Commit(second, 1, 42, 100, "phase1-second");
        clock.Now = clock.Now.AddDays(8);
        var top = await Run(fixture.Flow, first, "totalwar_top", "", new JsonObject { ["totalwar_id"] = 5 }, clock.Now);
        Assert.Equal("50", top["user_totalwar_stages"]!.AsArray().Single(r => r!["stage_id"]!.ToString()=="44")!["status"]!.ToString());
        var blocked = StartBody(45,101); blocked["event_phase"] = 2;
        Assert.Equal("totalwar_stage_resource_used", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, first, "totalwar_battle_start", "inherited-lock", blocked, clock.Now))).Code);
        var expBefore = await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", first.UserId);
        var skip = new JsonObject { ["totalwar_id"] = 5, ["event_phase"] = 2, ["skip_num"] = 1 };
        var skipped = await Run(fixture.Flow, first, "totalwar_commit_score_skip", "inherited-skip", skip, clock.Now);
        Assert.Equal(expBefore+fixture.Catalog.Stage(42).RewardUnitExp,
            await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", first.UserId));
        Assert.Equal(2, await scope.ScalarAsync("SELECT checked_event_phase FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", first.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", first.UserId));
        Assert.True(JsonNode.DeepEquals(skipped, await Run(fixture.Flow, first, "totalwar_commit_score_skip", "inherited-skip", skip, clock.Now)));
        await Commit(first,2,44,1000,"phase2-first");
        await Commit(second,2,44,2000,"phase2-second");
        JsonObject Query(int phase) => new() { ["totalwar_id"]=5,["event_phase"]=phase,["rank_top"]=1,["rank_bottom"]=10,["is_self_record"]=0 };
        var high = await Run(fixture.Flow,first,"totalwar_high_score_ranking_list","",Query(2),clock.Now);
        Assert.Equal(second.UserId.ToString(),high["high_score_ranking"]!["records"]![0]!["user_id"]!.ToString());
        var totals = await Run(fixture.Flow,first,"totalwar_total_score_ranking_list","",Query(2),clock.Now);
        Assert.Equal("91000",totals["total_score_ranking"]!["records"]![0]!["score"]!["chunk_12_1"]!.ToString());
        var old = await Run(fixture.Flow,first,"totalwar_total_score_ranking_list","",Query(1),clock.Now);
        Assert.Equal("90000",old["total_score_ranking"]!["records"]![0]!["score"]!["chunk_12_1"]!.ToString());
        var withdraw = new JsonObject { ["totalwar_id"]=5,["event_phase"]=2,["stage_id"]=44 };
        await Run(fixture.Flow,first,"totalwar_battle_return","withdraw-inherited",withdraw,clock.Now);
        await Run(fixture.Flow,first,"totalwar_battle_start","after-inherited-withdraw",blocked,clock.Now);
    }
    [Fact]
    public async Task RankingUsesPersistedPhasesWithThousandsOfLargeReceiptsAndEmptyPages()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61063);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "ranking-seed", CommitBody(), now);
        Assert.Equal(1, await scope.ScalarAsync("SELECT event_phase FROM player_totalwar_mission_commits WHERE user_id=@user_id;", player.UserId));
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,event_phase,commit_count,single_score,committed_at)
            SELECT @user_id,'ranking-load-' || i,5,1,1,1,NOW() FROM generate_series(1,6307) i;
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,created_at,updated_at,completed_at)
            SELECT @user_id,'specialized/totalwar_commit_score_skip','ranking-load-' || i,'load','completed',
                json_build_object('updated_user_data',json_build_object('user_totalwar_status',json_build_object('checked_event_phase','1')),
                    'padding',repeat(md5(i::text),4096))::text,NOW(),NOW(),NOW() FROM generate_series(1,6307) i;
            """, player.UserId);
        JsonObject Query(int top, int bottom, int self) => new()
            { ["totalwar_id"]=5,["event_phase"]=1,["rank_top"]=top,["rank_bottom"]=bottom,["is_self_record"]=self };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var ranking = await fixture.Flow.ExecuteAsync(player,"totalwar_total_score_ranking_list",Query(1,10,0),null,now,deadline.Token);
        Assert.Equal("6349",Assert.Single(ranking["total_score_ranking"]!["records"]!.AsArray())!["score"]!["chunk_12_1"]!.ToString());
        var empty = await Run(fixture.Flow,player,"totalwar_total_score_ranking_list","",Query(2,3,0),now);
        Assert.Empty(empty["total_score_ranking"]!["records"]!.AsArray());
        Assert.Equal("1",empty["total_score_ranking"]!["record_num"]!.ToString());
        var self = await Run(fixture.Flow,player,"totalwar_total_score_ranking_list","",Query(2,3,1),now);
        Assert.Single(self["total_score_ranking"]!["records"]!.AsArray());
    }

    [Fact]
    public async Task PhaseMigrationBackfillsReceiptAndLegacyWithoutChangingScores()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope,61064);
        var now=DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow,player,42,101,now);
        await Run(fixture.Flow,player,"totalwar_commit_score","phase-backfill",CommitBody(),now);
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_mission_commits(user_id,operation_id,totalwar_id,commit_count,single_score,committed_at)
            SELECT user_id,'native:' || (result_json->>'commit_id'),totalwar_id,1,42,NOW()
            FROM player_totalwar_battles WHERE user_id=@user_id LIMIT 1;
            DROP INDEX totalwar_mission_commits_by_phase;
            ALTER TABLE player_totalwar_mission_commits DROP COLUMN event_phase;
            """,player.UserId);
        var migration=PostgresSchemaMigrator.LoadEmbeddedMigrations(typeof(PostgresPlayerStore).Assembly).Single(m=>m.Version==171);
        await scope.ExecuteAsync(migration.Sql,player.UserId);
        Assert.Equal(2,await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_mission_commits WHERE user_id=@user_id AND event_phase=1 AND single_score=42;",player.UserId));
    }

    private const int EventPhase = 1;
    private const int StartingExperience = 145000;
    private const int StartingStamina = 100;

    [Theory]
    [InlineData(42, false)]
    [InlineData(42, true)]
    [InlineData(43, false)]
    [InlineData(43, true)]
    public async Task SkipUsesLastConfirmedGrowthRosterAndKeepsBestScoreRewards(int latestStage, bool hakuOnLatest)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61054);
        await scope.ExecuteAsync("""
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,8901,3,3);
            INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at)
            VALUES(@user_id,8901,0,2,100890101,1,NOW());
            UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;
            """, player.UserId);
        var oldUnit = hakuOnLatest ? 101 : 8901;
        var latestUnit = hakuOnLatest ? 8901 : 201;
        var now = DateTimeOffset.UtcNow;
        await Run(fixture.Flow, player, "totalwar_battle_start", "best-start", StartBody(42, oldUnit), now);
        var bestFinish = FinishBody(42, oldUnit);
        bestFinish["score"]!["chunk_12_1"] = 1000;
        await Run(fixture.Flow, player, "totalwar_battle_finish", "best-finish", bestFinish, now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "best-commit", CommitBody(), now);

        // This case deliberately replaces the growth roster. A different field
        // remains included unless the owner explicitly withdraws it first.
        if (latestStage != 42)
            await Run(fixture.Flow, player, "totalwar_battle_return", "old-withdraw", new JsonObject
            { ["totalwar_id"] = TotalWarId, ["event_phase"] = EventPhase, ["stage_id"] = 42 }, now.AddSeconds(30));
        var latestStart = StartBody(latestStage, latestUnit);
        latestStart["deck"]!["deck_id"] = 2;
        await Run(fixture.Flow, player, "totalwar_battle_start", "latest-start", latestStart, now.AddMinutes(1));
        var latestFinish = FinishBody(latestStage, latestUnit);
        latestFinish["score"]!["chunk_12_1"] = 1;
        await Run(fixture.Flow, player, "totalwar_battle_finish", "latest-finish", latestFinish, now.AddMinutes(1));
        var latest = await Run(fixture.Flow, player, "totalwar_commit_score", "latest-commit", CommitBody(), now.AddMinutes(1));
        Assert.Single(latest["user_totalwar_stage_deck_infos"]!.AsArray(), row => row!["deck_type"]!.ToString() == "2");
        var topAfterPartial = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject(), now.AddMinutes(1));
        Assert.Single(topAfterPartial["user_totalwar_stage_deck_infos"]!.AsArray(), row => row!["deck_type"]!.ToString() == "2");
        var page = Assert.Single(latest["user_totalwar_stage_deck_infos"]!.AsArray(),
            row => row!["stage_id"]!.ToString() == latestStage.ToString(CultureInfo.InvariantCulture) && row["deck_type"]!.ToString() == "2");
        Assert.Equal("2", page!["deck"]!["deck_id"]!.ToString());
        var oldExp = await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={oldUnit};", player.UserId);
        var latestExp = await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={latestUnit};", player.UserId);
        var userExp = await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId);
        var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        var body = CommitBody(); body["skip_num"] = 3;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "latest-growth-skip", body, now.AddMinutes(1));

        var growth = fixture.Catalog.Stage(latestStage).RewardUnitExp * 3;
        var reward = fixture.Catalog.Stage(42).RewardUserExp * 3;
        Assert.Equal(oldExp, await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={oldUnit};", player.UserId));
        Assert.Equal(latestExp + growth * (hakuOnLatest ? 2 : 1), await scope.ScalarAsync(
            $"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={latestUnit};", player.UserId));
        Assert.Equal(userExp + reward * (hakuOnLatest ? 1 : 2), await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(stamina - fixture.Phase.ScoreCommitCost * 3, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal("4001", skipped["updated_user_data"]!["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.ToString());
        var ranking = await Run(fixture.Flow, player, "totalwar_high_score_ranking_list", "", new JsonObject
        {
            ["totalwar_id"] = TotalWarId, ["rank_top"] = 1, ["rank_bottom"] = 10, ["is_self_record"] = 0
        }, now.AddMinutes(1));
        Assert.Equal("1000", Assert.Single(ranking["high_score_ranking"]!["records"]!.AsArray())!["score"]!["chunk_12_1"]!.ToString());
        Assert.Equal("42", Assert.Single(skipped["rewards_by_stage_id"]!.AsArray())!["stage_id"]!.ToString());
        Assert.Equal((fixture.Phase.RewardEventPoint * 3).ToString(CultureInfo.InvariantCulture), skipped["extends_rewards"]!["base_reward"]!.ToString());
        Assert.Equal("0", skipped["extends_rewards"]!["effective_reward"]!.ToString());
        Assert.Equal(fixture.Phase.RewardEventPoint * 5, await scope.ScalarAsync(
            "SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", player.UserId));
        Assert.Equal(reward.ToString(CultureInfo.InvariantCulture), skipped["reward"]!["user_exp"]!.ToString());
        Assert.Equal((hakuOnLatest ? 0 : reward).ToString(CultureInfo.InvariantCulture), skipped["reward"]!["boost_user_exp"]!.ToString());
        var detail = Assert.Single(skipped["reward_details"]!.AsArray())!;
        Assert.Equal("2", detail["deck_id"]!.ToString());
        Assert.Equal(latestStage.ToString(CultureInfo.InvariantCulture), detail["stage_id"]!.ToString());
        Assert.Equal(growth.ToString(CultureInfo.InvariantCulture), detail["unit_exp"]!.ToString());
        Assert.Equal((hakuOnLatest ? growth : 0).ToString(CultureInfo.InvariantCulture), detail["boost_unit_exp"]!.ToString());
        Assert.Equal(latestUnit, await scope.ScalarAsync("""
            SELECT (response_json::jsonb->'units'->>0)::bigint FROM player_operations WHERE user_id=@user_id
                AND route='specialized/totalwar_skip_participation' AND operation_id='latest-growth-skip';
            """, player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT jsonb_array_length(response_json::jsonb->'units') FROM player_operations WHERE user_id=@user_id
                AND route='specialized/totalwar_skip_participation' AND operation_id='latest-growth-skip';
            """, player.UserId));

        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        var replay = await Run(rebuilt.Flow, player, "totalwar_commit_score_skip", "latest-growth-skip", body, now.AddMinutes(2));
        Assert.True(JsonNode.DeepEquals(skipped, replay));
        Assert.Equal(oldExp, await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={oldUnit};", player.UserId));
        Assert.Equal(latestExp + growth * (hakuOnLatest ? 2 : 1), await scope.ScalarAsync(
            $"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={latestUnit};", player.UserId));
        Assert.Equal(stamina - fixture.Phase.ScoreCommitCost * 3, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
    }

    [Fact]
    public async Task HakuTotalWarCommitAndSkipPersistAndProjectDoubleExperience()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61041);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) " +
            "VALUES(@user_id,8901,3,3); " +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at) " +
            "VALUES(@user_id,8901,0,2,100890101,1,NOW());", player.UserId);
        await FinishStageAsync(fixture.Flow, player, 42, 8901, DateTimeOffset.UtcNow);
        var first = await Run(fixture.Flow, player, "totalwar_commit_score", "haku-commit", CommitBody(), DateTimeOffset.UtcNow);
        var stage = fixture.Catalog.Stage(42);
        Assert.Equal(stage.RewardUserExp.ToString(CultureInfo.InvariantCulture), first["reward"]!["boost_user_exp"]!.ToString());
        Assert.Equal(stage.RewardUnitExp.ToString(CultureInfo.InvariantCulture), first["reward_details"]![0]!["boost_unit_exp"]!.ToString());
        var body = CommitBody(); body["skip_num"] = 2;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "haku-skips", body, DateTimeOffset.UtcNow);
        Assert.Equal((stage.RewardUserExp * 2).ToString(CultureInfo.InvariantCulture), skipped["reward"]!["boost_user_exp"]!.ToString());
        Assert.Equal((stage.RewardUnitExp * 2).ToString(CultureInfo.InvariantCulture), skipped["reward_details"]![0]!["boost_unit_exp"]!.ToString());
        Assert.Equal(StartingExperience + stage.RewardUserExp * 6, await scope.ScalarAsync(
            "SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(stage.RewardUnitExp * 6, await scope.ScalarAsync(
            "SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=8901;", player.UserId));
        Assert.True(JsonNode.DeepEquals(skipped, await Run(fixture.Flow, player,
            "totalwar_commit_score_skip", "haku-skips", body, DateTimeOffset.UtcNow)));
    }

    [Fact]
    public async Task TenSkipsRefreshContributionWithOwnedBoostAndReplayWithoutExtraGrant()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61031);
        await scope.ExecuteAsync("""
            UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
                VALUES(@user_id,11404,4,3);
            """, player.UserId);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        var first = await Run(fixture.Flow, player, "totalwar_commit_score", "boost-commit", CommitBody(), DateTimeOffset.UtcNow);
        Assert.Equal("30", first["extends_rewards"]!["effective_reward"]!.ToString());
        var body = CommitBody(); body["skip_num"] = 11;
        var invalid = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "totalwar_commit_score_skip", "over-limit", body, DateTimeOffset.UtcNow));
        Assert.Equal("invalid_totalwar_skip_count", invalid.Code);
        body["skip_num"] = 10;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "ten-boost-skips", body, DateTimeOffset.UtcNow);
        Assert.Equal("600", skipped["extends_rewards"]!["base_reward"]!.ToString());
        Assert.Equal("300", skipped["extends_rewards"]!["effective_reward"]!.ToString());
        var balance = Assert.Single(skipped["user_events"]!.AsArray())!;
        Assert.Equal("82", balance["event_group_id"]!.ToString());
        Assert.Equal("990", balance["event_point"]!.ToString());
        Assert.Equal(990, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", player.UserId));
        Assert.Equal(999 - fixture.Phase.ScoreCommitCost * 11, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.True(JsonNode.DeepEquals(skipped, await Run(fixture.Flow, player,
            "totalwar_commit_score_skip", "ten-boost-skips", body, DateTimeOffset.UtcNow)));
        Assert.Equal(990, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", player.UserId));
    }

    [Fact]
    public async Task CommitKeepsNativeExperiencePagesUntilTopRefreshAndFreezesTheirRoster()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61023);
        var before = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject(), DateTimeOffset.UtcNow);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        var secondDeck = StartBody(43, 201);
        secondDeck["deck"]!["deck_id"] = 2;
        await Run(fixture.Flow, player, "totalwar_battle_start", "start-43", secondDeck, DateTimeOffset.UtcNow);
        await Run(fixture.Flow, player, "totalwar_battle_finish", "finish-43", FinishBody(43, 201), DateTimeOffset.UtcNow);
        before = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject(), DateTimeOffset.UtcNow);
        var committed = await Run(fixture.Flow, player, "totalwar_commit_score", "native-pages", CommitBody(), DateTimeOffset.UtcNow);
        Assert.Null(committed["updated_user_data"]!["user_totalwar_stages"]);
        // Mirror CommitScoreDoneAction: GetBeforeStageDeckInfoData(type 2)
        // plus IsBattle(status 50) must produce a page for every participant.
        var pages = committed["user_totalwar_stage_deck_infos"]!.AsArray().OfType<JsonObject>()
            .Where(row => row["deck_type"]!.ToString() == "2" && before["user_totalwar_stages"]!.AsArray()
                .Any(stage => stage!["stage_id"]!.ToString() == row["stage_id"]!.ToString() && stage["status"]!.ToString() == "50"))
            .ToArray();
        Assert.Equal(2, pages.Length);
        Assert.Equal(new[] { "1", "2" }, pages.Select(page => page["deck"]!["deck_id"]!.ToString()).Order().ToArray());
        Assert.All(pages, page => Assert.Contains(committed["reward_details"]!.AsArray(),
            detail => detail!["deck_id"]!.ToString() == page["deck"]!["deck_id"]!.ToString()));
        var frozen = pages.Single(row => row["stage_id"]!.ToString() == "42")["deck"]!.DeepClone();
        var top = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject(), DateTimeOffset.UtcNow);
        Assert.All(top["user_totalwar_stages"]!.AsArray(), row => Assert.Equal("50", row!["status"]!.ToString()));
        var replay = await Run(fixture.Flow, player, "totalwar_commit_score", "native-pages", CommitBody(), DateTimeOffset.UtcNow);
        Assert.True(JsonNode.DeepEquals(committed, replay));
        await scope.ExecuteAsync("UPDATE player_units SET level=10 WHERE user_id=@user_id AND unit_id=101;", player.UserId);
        await Run(fixture.Flow, player, "totalwar_battle_start", "next-start", StartBody(42, 101), DateTimeOffset.UtcNow);
        top = await Run(fixture.Flow, player, "totalwar_top", "", new JsonObject(), DateTimeOffset.UtcNow);
        Assert.True(JsonNode.DeepEquals(frozen, top["user_totalwar_stage_deck_infos"]!.AsArray()
            .Single(row => row!["stage_id"]!.ToString() == "42" && row["deck_type"]!.ToString() == "2")!["deck"]));
    }

    [Fact]
    public async Task SavedMirrorAssignmentsAllowStartButTheLiveBattleStillReservesTheMirror()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61021);
        await scope.ExecuteAsync("""
            INSERT INTO player_equipments(user_id,auth_id,equipment_id,got_at,updated_at)
            OVERRIDING SYSTEM VALUE
            VALUES(@user_id,101,11001,NOW(),NOW());
            INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1);
            INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101);
            INSERT INTO player_deck_position_equipments(user_id,deck_id,pos,slot,equipment_auth_id)
            VALUES(@user_id,1,1,1,101);
            """, player.UserId);
        var start = StartBody(42, 101);
        start["deck"]!["positions"]![0]!["equipments"] =
            new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = 101 });
        var now = DateTimeOffset.UtcNow;
        await scope.ExecuteAsync("""
            INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,
                started_at,start_request,start_response,snapshot)
            VALUES('00000000-0000-0000-0000-000000061021',@user_id,'fixture',1,1,'fixture',NOW(),'fixture','{}',
                '{"units":[{"equipments":[{"auth_id":"101"}]}]}'::jsonb);
            """, player.UserId);
        var blocked = await Assert.ThrowsAsync<ProtocolException>(() => fixture.Flow.ExecuteAsync(
            player, "totalwar_battle_start", start, null, now, CancellationToken.None));
        Assert.Equal("equipment_in_use", blocked.Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
        await scope.ExecuteAsync("UPDATE player_ruin_battles SET completed_at=NOW(),result_type=0,finish_response='{}'::jsonb WHERE user_id=@user_id;", player.UserId);
        await fixture.Flow.ExecuteAsync(player, "totalwar_battle_start", start, null, now, CancellationToken.None);
        await using (var connection = new Npgsql.NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var query = new Npgsql.NpgsqlCommand(
                $"SELECT {PostgresEquipmentUsageGuard.ExistsForAnyActiveUse()};", connection);
            query.Parameters.AddWithValue("user_id", player.UserId);
            query.Parameters.AddWithValue("auth_ids", new long[] { 101 });
            PostgresEquipmentUsageGuard.BindTime(query, now);
            Assert.Equal(true, await query.ExecuteScalarAsync());
        }
        await fixture.Flow.ExecuteAsync(player, "totalwar_battle_return", new JsonObject(), null, now, CancellationToken.None);
        await fixture.Flow.ExecuteAsync(player, "totalwar_battle_start", start, null, now, CancellationToken.None);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
    }

    [Fact]
    public async Task NativeStageStatusRestoresLegacyPendingResultsAndDistinguishesReturnFromCommit()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61022);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        await scope.ExecuteAsync("UPDATE player_totalwar_stages SET status=90 WHERE user_id=@user_id;", player.UserId);
        async Task<string> Status() => (await Run(fixture.Flow, player, "totalwar_top", "",
            new JsonObject(), now))["user_totalwar_stages"]![0]!["status"]!.GetValue<string>();
        Assert.Equal("50", await Status());
        Assert.Equal(StartingStamina, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        await Run(fixture.Flow, player, "totalwar_commit_score", "legacy-commit", CommitBody(), now);
        Assert.Equal("50", await Status());
        await Run(fixture.Flow, player, "totalwar_battle_start", "return-start", StartBody(42, 101), now);
        Assert.Equal("50", await Status());
        await Run(fixture.Flow, player, "totalwar_battle_return", "return", new JsonObject(), now);
        Assert.Equal("90", await Status());
        await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "totalwar_commit_score", "retired-commit", CommitBody(), now));
        await scope.ExecuteAsync("UPDATE player_totalwar_stages SET status=50 WHERE user_id=@user_id;", player.UserId);
        Assert.Equal("90", await Status());
    }

    [Fact]
    public async Task NativeRequestsReplayStartAndFinishAndPermitAnIdenticalStartAfterReturn()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61020);
        var now = DateTimeOffset.UtcNow;
        Task<JsonObject> Native(string route, JsonObject body) =>
            fixture.Flow.ExecuteAsync(player, route, body, null, now, CancellationToken.None);
        var start = StartBody(42, 101);
        var starts = await Task.WhenAll(Native("totalwar_battle_start", start),
            Native("totalwar_battle_start", start));
        Assert.True(JsonNode.DeepEquals(starts[0], starts[1]));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
        await Native("totalwar_battle_return", new JsonObject());
        await Native("totalwar_battle_start", start);
        Assert.Equal(2L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
        var finishes = await Task.WhenAll(Native("totalwar_battle_finish", FinishBody(42, 101)),
            Native("totalwar_battle_finish", FinishBody(42, 101)));
        Assert.True(JsonNode.DeepEquals(finishes[0], finishes[1]));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished';", player.UserId));
    }

    [Fact]
    public async Task RankingsSeparateBestCommitFromSkipTotalsAndFreezeNativeDeckDetails()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var first = await SeedPlayerAsync(scope, 61011);
        var second = await SeedPlayerAsync(scope, 61012);
        await scope.ExecuteAsync("""
            INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision)
            VALUES(61011,61012,TRUE,'friend-relationships-local/v1');
            """, first.UserId);
        JsonObject Query(int top = 1, int bottom = 10) => new()
        {
            ["totalwar_id"] = TotalWarId, ["rank_top"] = top, ["rank_bottom"] = bottom, ["is_self_record"] = 0
        };
        var empty = await Run(fixture.Flow, first, "totalwar_high_score_ranking_list", "", Query(), DateTimeOffset.UtcNow);
        Assert.Equal("0", empty["high_score_ranking"]!["record_num"]!.GetValue<string>());
        Assert.Empty(empty["high_score_ranking"]!["records"]!.AsArray());
        async Task Commit(FriendSession player, int lastChunk)
        {
            await Run(fixture.Flow, player, "totalwar_battle_start", "ranking-start", StartBody(42, 101), DateTimeOffset.UtcNow);
            var finish = FinishBody(42, 101);
            finish["score"] = new JsonObject { ["chunk_36_25"] = "1", ["chunk_24_13"] = "2", ["chunk_12_1"] = lastChunk };
            await Run(fixture.Flow, player, "totalwar_battle_finish", "ranking-finish", finish, DateTimeOffset.UtcNow);
            await Run(fixture.Flow, player, "totalwar_commit_score", "ranking-commit", CommitBody(), DateTimeOffset.UtcNow);
        }
        await Commit(first, 42);
        await Commit(second, 43);
        var skip = CommitBody(); skip["skip_num"] = 2;
        await Run(fixture.Flow, first, "totalwar_commit_score_skip", "ranking-skip", skip, DateTimeOffset.UtcNow);
        await scope.ExecuteAsync("UPDATE player_units SET level=10 WHERE user_id=@user_id AND unit_id=101;", second.UserId);

        var high = await Run(fixture.Flow, first, "totalwar_high_score_ranking_list", "", Query(), DateTimeOffset.UtcNow);
        var highRecords = high["high_score_ranking"]!["records"]!.AsArray();
        Assert.Equal(second.UserId.ToString(), highRecords[0]!["user_id"]!.GetValue<string>());
        Assert.Equal("1", highRecords[0]!["score"]!["chunk_36_25"]!.GetValue<string>());
        Assert.Equal("43", highRecords[0]!["score"]!["chunk_12_1"]!.GetValue<string>());
        var total = await Run(fixture.Flow, first, "totalwar_total_score_ranking_list", "", Query(), DateTimeOffset.UtcNow);
        var crypto = new ProtocolCrypto(TestMessageCipher.Instance);
        var codec = new ProtocolCodec(crypto, Options.Create(new LostFlagOptions()), NullLogger<ProtocolCodec>.Instance);
        foreach (var prefix in new[] { "/api", "/api0000" })
        foreach (var (route, ranking) in new[] { ("high_score_ranking_list", high), ("total_score_ranking_list", total) })
        {
            var request = new ProtocolRequest(new ProtocolHeader { UserId = "61011", ResourceVersion = "41" },
                Query(), true, ProtocolCrypto.FixedKey, null) { RequestPath = prefix + "/totalwar/" + route };
            var encoded = JsonNode.Parse(codec.Encode(request, new FlowResponse(ranking)))!;
            var decoded = JsonNode.Parse(crypto.Decrypt(encoded["body"]!.GetValue<string>(), ProtocolCrypto.FixedKey))!;
            Assert.True(JsonNode.DeepEquals(ranking, decoded));
            Assert.Equal("61012", Assert.Single(decoded["friend_user_ids"]!.AsArray())!.GetValue<string>());
        }
        var winner = total["total_score_ranking"]!["records"]![0]!;
        Assert.Equal(first.UserId.ToString(), winner["user_id"]!.GetValue<string>());
        Assert.Equal("3", winner["score"]!["chunk_36_25"]!.GetValue<string>());
        Assert.Equal("6", winner["score"]!["chunk_24_13"]!.GetValue<string>());
        Assert.Equal("126", winner["score"]!["chunk_12_1"]!.GetValue<string>());

        var detail = await Run(fixture.Flow, first, "totalwar_high_score_ranking_detail", "", Query(1, 1), DateTimeOffset.UtcNow);
        var deck = Assert.Single(detail["high_score_ranking"]!["records"]![0]!["deck_infos"]!.AsArray())!;
        Assert.Equal("1", deck["stage_slot"]!.GetValue<string>());
        Assert.Equal("1", deck["positions"]![0]!["level"]!.GetValue<string>());
        Assert.True(long.Parse(deck["strength"]!.GetValue<string>()) > 0);
        Assert.Equal("0", detail["ranking_user_infos"]![0]!["is_deleted"]!.GetValue<string>());
        var beyond = await Run(fixture.Flow, first, "totalwar_total_score_ranking_list", "", Query(20, 30), DateTimeOffset.UtcNow);
        Assert.Equal("2", beyond["total_score_ranking"]!["record_num"]!.GetValue<string>());
        Assert.Empty(beyond["total_score_ranking"]!["records"]!.AsArray());
    }

    [Fact]
    public async Task NativePieceDropsCommitCompatibleStatsAndSkipRewardsWithoutChangingColourOrRarity()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString, withPieceDrops: true);
        var player = await SeedPlayerAsync(scope, 61007);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        var result = await Run(fixture.Flow, player, "totalwar_commit_score", "piece-commit", CommitBody(), DateTimeOffset.UtcNow);
        var piece = Assert.Single(result["updated_user_data"]!["user_totalwar_pieces"]!.AsArray())!;
        var pieceReward = Assert.Single(result["rewards"]!.AsArray().OfType<JsonObject>(),
            row => row["any_type"]!.GetValue<string>() == "11012");
        Assert.Equal("501014", pieceReward["any_id"]!.GetValue<string>());
        Assert.NotEqual(piece["auth_id"]!.GetValue<string>(), pieceReward["any_id"]!.GetValue<string>());
        Assert.Equal("5", piece["totalwar_id"]!.GetValue<string>());
        Assert.Equal("101", piece["totalwar_piece_element_id"]!.GetValue<string>());
        Assert.Equal("4", piece["rarity"]!.GetValue<string>());
        Assert.Equal("1", piece["cost"]!.GetValue<string>());
        Assert.Contains(piece["totalwar_piece_effect_id"]!.GetValue<string>(), new[] { "110001", "110002" });
        Assert.True(int.Parse(piece["effect_value"]!.GetValue<string>()) > 1);
        Assert.Equal(result.ToJsonString(), (await Run(fixture.Flow, player,
            "totalwar_commit_score", "piece-commit", CommitBody(), DateTimeOffset.UtcNow)).ToJsonString());
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", player.UserId));

        var skipBody = CommitBody(); skipBody["skip_num"] = 2;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "piece-skip", skipBody, DateTimeOffset.UtcNow);
        Assert.Equal(2, skipped["updated_user_data"]!["user_totalwar_pieces"]!.AsArray().Count);
        var skippedReward = Assert.Single(skipped["rewards"]!.AsArray().OfType<JsonObject>(),
            row => row["any_type"]!.GetValue<string>() == "11012");
        Assert.Equal("501014", skippedReward["any_id"]!.GetValue<string>());
        Assert.Equal("2", skippedReward["any_num"]!.GetValue<string>());
        Assert.Equal(3L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=5
                AND totalwar_piece_element_id=101 AND rarity=4 AND cost=1
                AND totalwar_piece_effect_id IN (110001,110002) AND effect_value=cost*effect_size AND effect_value>1;
            """, player.UserId));
    }

    [Fact]
    public async Task ExplicitlyDisabledCompatibilityRollsBackPieceCommitAndPreservesPendingResult()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString, withPieceDrops: true, useCompatibleProfiles: false);
        var player = await SeedPlayerAsync(scope, 61008);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "totalwar_commit_score", "disabled-commit", CommitBody(), DateTimeOffset.UtcNow));
        Assert.Equal("piece_profile_not_recovered", error.Code);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(StartingStamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stages WHERE user_id=@user_id AND status=50;", player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='disabled-commit';", player.UserId));
    }

    [Fact]
    public async Task FinishDefersSettlementUntilCommitAndRejectsUnitsUsedByAnotherStage()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61001);
        var now = DateTimeOffset.UtcNow;
        var stages = fixture.Phase.StageIds;
        Assert.Equal(new[] { 42, 43 }, stages);
        var incomplete = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "totalwar_commit_score", "commit-incomplete", CommitBody(), DateTimeOffset.UtcNow));
        Assert.Equal("totalwar_stages_incomplete", incomplete.Code);

        var finished = await FinishStageAsync(fixture.Flow, player, stages[0], 101, now);
        Assert.Equal("50", finished["user_totalwar_stage"]!["status"]!.GetValue<string>());
        Assert.Null(finished["reward"]);
        var replay = await Run(fixture.Flow, player, "totalwar_battle_finish", "finish-42",
            FinishBody(stages[0], 101), DateTimeOffset.UtcNow);
        Assert.True(JsonNode.DeepEquals(finished, replay));
        await AssertUnsettledAsync(scope, player.UserId, 1);

        var sharedUnit = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "totalwar_battle_start", "start-shared", StartBody(stages[1], 101), DateTimeOffset.UtcNow));
        Assert.Equal("totalwar_stage_resource_used", sharedUnit.Code);
        Assert.Equal(0L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id
                AND operation_id IN ('commit-incomplete','start-shared');
            """, player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND completed_at IS NULL;
            """, player.UserId));

        await FinishStageAsync(fixture.Flow, player, stages[1], 201, DateTimeOffset.UtcNow);
        await AssertUnsettledAsync(scope, player.UserId, stages.Count);
        var committed = await Run(fixture.Flow, player, "totalwar_commit_score", "commit-complete",
            CommitBody(), DateTimeOffset.UtcNow);
        await AssertSettledAsync(scope, fixture, player.UserId, committed);
        var battleHistory = await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId);
        var repeated = await Run(fixture.Flow, player, "totalwar_commit_score", "commit-again", CommitBody(), DateTimeOffset.UtcNow);
        Assert.Equal(2, repeated["rewards_by_stage_id"]!.AsArray().Count);
        Assert.Single(repeated["reward_details"]!.AsArray());
        Assert.Equal(StartingStamina - fixture.Phase.ScoreCommitCost * 2, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(StartingExperience + fixture.Phase.StageIds.Sum(stage => fixture.Catalog.Stage(stage).RewardUserExp) * 2,
            await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId));
        foreach (var (stage, unit) in new[] { (stages[0], 101), (stages[1], 201) })
            Assert.Equal(fixture.Catalog.Stage(stage).RewardUnitExp * 2, await scope.ScalarAsync(
                $"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={unit};", player.UserId));
        Assert.Equal(170L, await scope.ScalarAsync("SELECT total_score_12_1 FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", player.UserId));
        Assert.Equal(battleHistory, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;", player.UserId));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        Assert.True(JsonNode.DeepEquals(repeated, await Run(fixture.Flow, player,
            "totalwar_commit_score", "commit-again", CommitBody(), DateTimeOffset.UtcNow.AddMinutes(1))));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(StartingStamina - fixture.Phase.ScoreCommitCost * 2, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        var occupied = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "totalwar_battle_start", "after-confirm-reuse", StartBody(stages[1], 101), now.AddMinutes(1)));
        Assert.Equal("totalwar_stage_resource_used", occupied.Code);
        var retire = CommitBody(); retire["stage_id"] = stages[0];
        await Run(fixture.Flow, player, "totalwar_battle_return", "withdraw-confirmed", retire, now.AddMinutes(2));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished' AND (result_json->>'reward_committed')::boolean;", player.UserId));
        await Run(fixture.Flow, player, "totalwar_battle_start", "reuse-after-withdraw", StartBody(stages[1], 101), now.AddMinutes(3));
    }

    [Fact]
    public async Task LaterTotalWarCanCommitOneStageAndSkipItsBestCommittedScoreWithoutSkipTickets()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61004);
        await scope.ExecuteAsync("""
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,30000006,10,NOW());
            """, player.UserId);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        await Run(fixture.Flow, player, "totalwar_commit_score", "partial-commit", CommitBody(), DateTimeOffset.UtcNow);
        Assert.Equal(StartingStamina - fixture.Phase.ScoreCommitCost, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(StartingExperience + 126, await scope.ScalarAsync(
            "SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId));
        var body = CommitBody(); body["skip_num"] = 2;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "partial-skip", body, DateTimeOffset.UtcNow);
        Assert.Null(skipped["user_totalwar_stage_deck_infos"]);
        Assert.Equal("252", skipped["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("120", skipped["extends_rewards"]!["base_reward"]!.GetValue<string>());
        Assert.Equal("0", skipped["extends_rewards"]!["effective_reward"]!.GetValue<string>());
        Assert.Equal("126", skipped["updated_user_data"]!["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.GetValue<string>());
        var detail = Assert.Single(skipped["reward_details"]!.AsArray());
        Assert.Equal("42", detail!["stage_id"]!.GetValue<string>());
        Assert.Equal("1", detail["deck_id"]!.GetValue<string>());
        Assert.Equal((fixture.Catalog.Stage(42).RewardUnitExp * 2).ToString(CultureInfo.InvariantCulture),
            detail["unit_exp"]!.GetValue<string>());
        var stageRewards = Assert.Single(skipped["rewards_by_stage_id"]!.AsArray());
        Assert.Equal("42", stageRewards!["stage_id"]!.GetValue<string>());
        var replay = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "partial-skip", body, DateTimeOffset.UtcNow);
        Assert.True(JsonNode.DeepEquals(skipped, replay));
        Assert.Equal(StartingStamina - fixture.Phase.ScoreCommitCost * 3, await scope.ScalarAsync(
            "SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(StartingExperience + 126 * 3, await scope.ScalarAsync(
            "SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(10L, await scope.ScalarAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", player.UserId));
    }

    [Fact]
    public async Task ConcurrentSameOperationAndRebuiltServiceReplaySettleExactlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61002);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        await FinishStageAsync(fixture.Flow, player, 43, 201, DateTimeOffset.UtcNow);

        var results = await Task.WhenAll(
            Run(fixture.Flow, player, "totalwar_commit_score", "commit-race", CommitBody(), DateTimeOffset.UtcNow),
            Run(fixture.Flow, player, "totalwar_commit_score", "commit-race", CommitBody(), DateTimeOffset.UtcNow));
        Assert.True(JsonNode.DeepEquals(results[0], results[1]));
        await AssertSettledAsync(scope, fixture, player.UserId, results[0]);
        Assert.Equal(1L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id
                AND route='specialized/totalwar_commit_score' AND operation_id='commit-race' AND state='completed';
            """, player.UserId));

        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        var replay = await Run(rebuilt.Flow, player, "totalwar_commit_score", "commit-race", CommitBody(), DateTimeOffset.UtcNow);
        Assert.True(JsonNode.DeepEquals(results[0], replay));
        await AssertSettledAsync(scope, rebuilt, player.UserId, replay);
    }

    [Fact]
    public async Task FinalRewardLedgerFailureRollsBackEverythingAndSameOperationCanRetry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61003);
        await FinishStageAsync(fixture.Flow, player, 42, 101, DateTimeOffset.UtcNow);
        await FinishStageAsync(fixture.Flow, player, 43, 201, DateTimeOffset.UtcNow);
        // This fails after stamina, both stages' EXP, skill points and event progress have been written.
        await scope.ExecuteAsync("""
            CREATE FUNCTION reject_totalwar_reward_ledger() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.source_kind='specialized-event' AND NEW.source_id=82 THEN
                    RAISE EXCEPTION 'forced totalwar final reward rollback' USING ERRCODE='23514';
                END IF;
                RETURN NEW;
            END; $$;
            CREATE TRIGGER reject_totalwar_reward_ledger_trigger BEFORE INSERT ON player_asset_ledger
                FOR EACH ROW EXECUTE FUNCTION reject_totalwar_reward_ledger();
            """, player.UserId);
        try
        {
            var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => Run(fixture.Flow, player,
                "totalwar_commit_score", "commit-rollback", CommitBody(), DateTimeOffset.UtcNow));
            Assert.Equal("23514", error.SqlState);
            await AssertUnsettledAsync(scope, player.UserId, fixture.Phase.StageIds.Count);
            Assert.Equal(0L, await scope.ScalarAsync("""
                SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='commit-rollback';
                """, player.UserId));
            Assert.Equal(0L, await scope.ScalarAsync("""
                SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='totalwar';
                """, player.UserId));
        }
        finally
        {
            await scope.ExecuteAsync("""
                DROP TRIGGER IF EXISTS reject_totalwar_reward_ledger_trigger ON player_asset_ledger;
                DROP FUNCTION IF EXISTS reject_totalwar_reward_ledger();
                """, player.UserId);
        }

        var committed = await Run(fixture.Flow, player, "totalwar_commit_score", "commit-rollback",
            CommitBody(), DateTimeOffset.UtcNow);
        await AssertSettledAsync(scope, fixture, player.UserId, committed);
    }

    private static async Task AssertUnsettledAsync(MercenarySupportTestScope scope, long user, int finishedCount)
    {
        Assert.Equal(StartingStamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", user));
        Assert.Equal(StartingExperience, await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT SUM(exp) FROM player_units WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_balances WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_event_progress WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_statuses WHERE user_id=@user_id;", user));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", user));
        Assert.Equal(finishedCount, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished'
                AND completed_at IS NOT NULL AND (result_json->>'reward_committed')::boolean=FALSE;
            """, user));
        Assert.Equal(finishedCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stages WHERE user_id=@user_id AND status=50;", user));
    }

    private static async Task AssertSettledAsync(MercenarySupportTestScope scope, SettlementFixture fixture,
        long user, JsonObject response)
    {
        var phase = fixture.Phase;
        var userExp = phase.StageIds.Sum(stage => fixture.Catalog.Stage(stage).RewardUserExp);
        Assert.Equal(userExp.ToString(CultureInfo.InvariantCulture), response["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal(phase.RewardSkillPoint.ToString(CultureInfo.InvariantCulture), response["reward"]!["skill_point"]!.GetValue<string>());
        Assert.Equal(phase.RewardEventPoint.ToString(CultureInfo.InvariantCulture), response["extends_rewards"]!["base_reward"]!.GetValue<string>());
        Assert.Equal("0", response["extends_rewards"]!["effective_reward"]!.GetValue<string>());
        Assert.Empty(response["rewards"]!.AsArray());
        Assert.Empty(response["updated_user_data"]!["user_totalwar_pieces"]!.AsArray());
        var unit = response["updated_user_data"]!["user_units"]!.AsArray()
            .Single(row => row!["unit_id"]!.GetValue<string>() == "101")!;
        var skill = Assert.Single(unit["skills"]!.AsArray());
        Assert.Equal("400010101", skill!["skill_id"]!.GetValue<string>());
        Assert.Equal("2", skill["skill_level"]!.GetValue<string>());
        Assert.Equal(StartingStamina - phase.ScoreCommitCost, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", user));
        Assert.Equal(StartingExperience + userExp, await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", user));
        Assert.Equal(fixture.Catalog.Stage(42).RewardUnitExp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", user));
        Assert.Equal(fixture.Catalog.Stage(43).RewardUnitExp, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", user));
        Assert.Equal(phase.RewardSkillPoint, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=3201 AND asset_id=0;", user));
        Assert.Equal(phase.RewardEventPoint, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", user));
        Assert.Equal(phase.RewardEventPoint, await scope.ScalarAsync("SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", user));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-event' AND source_id=82;", user));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='totalwar' AND assortment_type=3201;", user));
        Assert.Equal(phase.StageIds.Count, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_stages WHERE user_id=@user_id AND status=50;", user));
        Assert.Equal(phase.StageIds.Count, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND (result_json->>'reward_committed')::boolean=TRUE;", user));
        Assert.Equal(85L, await scope.ScalarAsync("SELECT total_score_12_1 FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", user));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT checked_event_phase FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", user));
    }

    private static async Task<JsonObject> FinishStageAsync(SpecializedGameplayFlowService flow, FriendSession player,
        int stage, int unit, DateTimeOffset now)
    {
        await Run(flow, player, "totalwar_battle_start", "start-" + stage, StartBody(stage, unit), now);
        return await Run(flow, player, "totalwar_battle_finish", "finish-" + stage,
            FinishBody(stage, unit), DateTimeOffset.UtcNow);
    }

    private static Task<JsonObject> Run(SpecializedGameplayFlowService flow, FriendSession player,
        string route, string operation, JsonObject body, DateTimeOffset now) =>
        flow.ExecuteAsync(player, route, body, operation, now, CancellationToken.None);

    private static JsonObject StartBody(int stage, int unit) => new()
    {
        ["totalwar_id"] = TotalWarId, ["event_phase"] = EventPhase, ["stage_id"] = stage,
        ["deck"] = new JsonObject
        {
            ["deck_id"] = 1, ["ruin_id"] = 0, ["auto_settings"] = null,
            ["positions"] = new JsonArray(new JsonObject
            {
                ["pos"] = 1, ["unit_id"] = unit, ["equipments"] = new JsonArray()
            })
        }
    };

    private static JsonObject FinishBody(int stage, int unit) => new()
    {
        ["totalwar_id"] = TotalWarId, ["event_phase"] = EventPhase, ["stage_id"] = stage, ["boss_level"] = 1,
        ["score"] = new JsonObject { ["chunk_36_25"] = 0, ["chunk_24_13"] = 0, ["chunk_12_1"] = stage },
        ["in_battle_detail"] = new JsonObject
        {
            ["remaining_time_limit"] = 0, ["mvp_unit_id"] = unit
        }
    };

    private static JsonObject CommitBody() => new() { ["totalwar_id"] = TotalWarId, ["event_phase"] = EventPhase };

    private static async Task<FriendSession> SeedPlayerAsync(MercenarySupportTestScope scope, long user)
    {
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created,user_rank,user_exp)
            VALUES(@user_id,'device-'||@user_id,'alias-'||@user_id,'TotalWar test','key-'||@user_id,
                'token-'||@user_id,'session-'||@user_id,TRUE,31,145000);
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3);
            INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at)
            VALUES(@user_id,101,0,1,400010101,2,NOW());
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,100,100,0,NOW());
            """, user);
        return new FriendSession(user, "token-" + user, "session-" + user, "device-" + user);
    }

    private sealed class SettlementFixture : IDisposable
    {
        private readonly ServiceProvider services;
        public RecoveredTotalWarCatalog Catalog { get; }
        public TotalWarEventPhase Phase => Catalog.Phases(TotalWarId).Single(row => row.EventPhase == EventPhase);
        public SpecializedGameplayFlowService Flow { get; }

        public SettlementFixture(string connectionString, bool withPieceDrops = false, bool? useCompatibleProfiles = null, TimeProvider? clock = null, int? eventPoint = null, bool withJackpot = false, int repeatedAssetDrops = 0, bool scorePhases = false, bool raisedFutureTargets = false)
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:LostFlag"] = connectionString, ["Storage:Provider"] = "Postgres",
                ["GameplayPublication:TotalWarId"] = "5"
            };
            values["GameplayPublication:EnableTotalWarScorePhases"] = scorePhases.ToString();
            if (scorePhases)
            {
                values["GameplayPublication:TotalWarPhase2Score"] = "100";
                values["GameplayPublication:TotalWarPhase3Score"] = "200";
                values["GameplayPublication:TotalWarFuturePhase2Score"] = raisedFutureTargets ? "250" : "100";
                values["GameplayPublication:TotalWarFuturePhase3Score"] = raisedFutureTargets ? "500" : "200";
            }
            if (useCompatibleProfiles.HasValue)
                values["GameplayPublication:UseCompatiblePieceProfiles"] = useCompatibleProfiles.Value.ToString();
            if (clock is not null)
            {
                values["GameplayPublication:EnforceWindow"] = "true";
                values["GameplayPublication:EnableTotalWar"] = "true";
                values["GameplayPublication:StartsAtUtc"] = clock.GetUtcNow().ToString("O");
                values["GameplayPublication:EndsAtUtc"] = clock.GetUtcNow().AddMonths(1).ToString("O");
            }
            if (withJackpot)
            {
                values["TotalWarJackpot:Enabled"] = "true";
                values["TotalWarJackpot:StartsAtUtc"] = clock!.GetUtcNow().ToString("O");
                values["TotalWarJackpot:ScorePerWinner"] = "1";
            }
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var environment = new TestWebHostEnvironment(ServerContentRoot);
            var root = JsonNode.Parse(File.ReadAllText(Path.Combine(ServerContentRoot, "Content", RecoveredTotalWarCatalog.FileName)))!.AsObject();
            if (repeatedAssetDrops > 0)
            {
                foreach (var stage in root["stages"]!.AsArray().OfType<JsonObject>()
                             .Where(row => row["id"]!.ToString() == "42"))
                    stage["reward_drop_num"] = repeatedAssetDrops.ToString(CultureInfo.InvariantCulture);
                var rows = root["drop_elements"]!.AsArray().OfType<JsonObject>()
                    .Where(row => row["drop_element_group_id"]!.ToString() == "10120" &&
                                  row["drop_type"]!.ToString() == "0").ToArray();
                foreach (var row in rows)
                {
                    row["weight_start"] = "0";
                    row["weight_end"] = "0";
                }
                rows[0]["element_type"] = "2201";
                rows[0]["element_id"] = "2014004";
                rows[0]["element_num"] = "1";
                rows[0]["weight_start"] = "1";
                rows[0]["weight_end"] = "1";
            }
            else if (withPieceDrops)
            {
                // Retain stage 42's native rarity-four piece row and deterministic weights.
                foreach (var row in root["drop_elements"]!.AsArray().OfType<JsonObject>()
                             .Where(r => r["drop_element_group_id"]!.GetValue<string>() == "10120" &&
                                         r["drop_type"]!.GetValue<string>() == "0"))
                {
                    var weight = row["element_id"]!.GetValue<string>() == "501014" ? "1" : "0";
                    row["weight_start"] = weight;
                    row["weight_end"] = weight;
                }
            }
            else
            {
                // Isolate fee/EXP lifecycle tests from randomly selected rewards.
                foreach (var stage in root["stages"]!.AsArray().OfType<JsonObject>()
                             .Where(row => row["id"]!.GetValue<string>() is "42" or "43" or "44" or "45"))
                    stage["reward_drop_num"] = "0";
            }
            if (eventPoint is { } points)
                foreach (var phase in root["event_phases"]!.AsArray().OfType<JsonObject>()
                             .Where(row => row["totalwar_id"]!.ToString() == TotalWarId.ToString()))
                    phase["reward_event_point"] = points.ToString();
            Catalog = new RecoveredTotalWarCatalog(root);
            if (clock is not null)
                config["GameplayPublication:SequenceStartAtUtc"] = clock.GetUtcNow()
                    .AddMonths(-(Catalog.ChronologicalTotalWarIds.ToList().IndexOf(TotalWarId))).ToString("O");
            var registrations = new ServiceCollection()
                .AddSingleton<TimeProvider>(clock ?? TimeProvider.System)
                .AddSingleton<IConfiguration>(config)
                .AddSingleton(Catalog)
                .AddSingleton<TotalWarJackpotService>()
                .AddSingleton(new PostgresPlayerAssetStore(config))
                .AddSingleton(AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot))
                .AddRankingSnapshots(ServerContentRoot)
                .AddSingleton(BattleGrowthCatalog.LoadFromContentRoot(ServerContentRoot));
            services = registrations.BuildServiceProvider();
            Flow = new SpecializedGameplayFlowService(config, new RecoveredRaidCatalog(environment), Catalog, services);
        }

        public void Dispose() => services.Dispose();
    }

    private sealed class PhaseClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");
    private static string FindProjectRoot()
    {
        var roots = new List<string> { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Insert(0, configured);
        foreach (var root in roots)
            for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                    return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }

    private sealed class TestWebHostEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRootPath;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
