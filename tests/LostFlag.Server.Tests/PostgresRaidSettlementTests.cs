using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed partial class PostgresRaidSettlementTests
{
    [Theory]
    [InlineData(1, 1, 1, false)]
    [InlineData(1, 5, 4, false)]
    [InlineData(2, 3, 10, false)]
    [InlineData(1, 1, 1, true)]
    [InlineData(2, 5, 4, true)]
    public async Task SkipCreditsEverySavedFormationWithoutMultiplyingPlayerExpAndReplaysOnce(
        int group, int selected, int count, bool withHaku)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62801);
        await FullClearAsync(fixture.Flow, player);
        var units = AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot).Units
            .Where(u => u.UnitId != 8901).GroupBy(u => u.CharacterPersonId)
            .Select(g => g.First().UnitId).Take(25).ToArray();
        if (withHaku) units[(selected - 1) * 5] = 8901;
        foreach (var unit in units)
            await scope.ExecuteAsync($"INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,{unit},5,3) ON CONFLICT DO NOTHING;", player.UserId);
        if (withHaku)
            await scope.ExecuteAsync("INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,8901,0,2,100890101,1);", player.UserId);
        await scope.ExecuteAsync("UPDATE player_units SET level=1,exp=0 WHERE user_id=@user_id;", player.UserId);
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=30 WHERE user_id=@user_id AND asset_id IN (19000941,30000006);", player.UserId);
        for (var deck = 1; deck <= 5; deck++)
        {
            var positions = new JsonArray(units.Skip((deck - 1) * 5).Take(5).Select((unit, pos) =>
                (JsonNode)new JsonObject { ["Pos"] = pos + 1, ["UnitId"] = unit, ["Equipments"] = new JsonArray() }).ToArray());
            var json = new JsonObject { ["DeckId"] = deck, ["Positions"] = positions }.ToJsonString();
            await scope.ExecuteAsync($"INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision) VALUES(@user_id,1,{group},{deck},'{json}'::jsonb,'specialized-decks-local/v1');", player.UserId);
        }
        var body = SkipBody(1, count); body["deck_id"] = selected; body["deck_group_id"] = group;
        var response = await Run(fixture.Flow, player, "raid_battle_skip", "five-team", body);
        var expectedPlayer = 145900L + 900L * count * (withHaku ? 2 : 1);
        await AssertBalancesAsync(scope, player.UserId, expectedPlayer, 120L + 120L * count, 30 - count, 30 - count);
        Assert.Equal((900L * count).ToString(), response["reward"]!["unit_exp"]!.ToString());
        foreach (var (unit, index) in units.Select((unit, index) => (unit, index)))
        {
            var expected = 900L * count * (withHaku && index / 5 + 1 == selected ? 2 : 1);
            Assert.Equal(expected, await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={unit};", player.UserId));
            var before = response["before_user_units"]!.AsArray().Single(row => row!["unit_id"]!.ToString() == unit.ToString());
            var after = response["user_units"]!.AsArray().Single(row => row!["unit_id"]!.ToString() == unit.ToString());
            Assert.Equal("0", before!["exp"]!.ToString());
            Assert.Equal(expected.ToString(), after!["exp"]!.ToString());
        }
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        var replay = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Run(rebuilt.Flow, player, "raid_battle_skip", "five-team", body)));
        Assert.All(replay, receipt => Assert.True(JsonNode.DeepEquals(response, receipt)));
        await AssertBalancesAsync(scope, player.UserId, expectedPlayer, 120L + 120L * count, 30 - count, 30 - count);
        foreach (var (unit, index) in units.Select((unit, index) => (unit, index)))
            Assert.Equal(900L * count * (withHaku && index / 5 + 1 == selected ? 2 : 1),
                await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={unit};", player.UserId));
        await Run(rebuilt.Flow, player, "raid_battle_skip", "five-team-new-action", body);
        await AssertBalancesAsync(scope, player.UserId, expectedPlayer + 900L * count * (withHaku ? 2 : 1),
            120L + 240L * count, 30 - 2 * count, 30 - 2 * count);
        foreach (var (unit, index) in units.Select((unit, index) => (unit, index)))
            Assert.Equal(1800L * count * (withHaku && index / 5 + 1 == selected ? 2 : 1),
                await scope.ScalarAsync($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={unit};", player.UserId));
    }

    [Fact]
    public async Task SkipOtherFormationsRespectRankCapEmptyDecksAndAtomicFailure()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62802);
        await FullClearAsync(fixture.Flow, player);
        for (var deck = 1; deck <= 5; deck++)
        {
            var positions = deck <= 2 ? $"[{{\"Pos\":1,\"UnitId\":{deck * 100 + 1},\"Equipments\":[]}}]" : "[]";
            await scope.ExecuteAsync($"INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision) VALUES(@user_id,1,1,{deck},'{{\"DeckId\":{deck},\"Positions\":{positions}}}'::jsonb,'specialized-decks-local/v1');", player.UserId);
        }
        var growth = BattleGrowthCatalog.LoadFromContentRoot(ServerContentRoot);
        var cap = growth.UnitLevels[31].CumulativeExp - 1;
        await scope.ExecuteAsync($"UPDATE player_units SET level=31,exp={cap} WHERE user_id=@user_id AND unit_id=201;", player.UserId);
        var response = await Run(fixture.Flow, player, "raid_battle_skip", "rank-cap", SkipBody(1, 1));
        Assert.Equal(cap, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", player.UserId));
        Assert.Equal(300L, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=301;", player.UserId));
        var before = await scope.ScalarAsync("SELECT SUM(exp) FROM player_units WHERE user_id=@user_id;", player.UserId);
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=1 WHERE user_id=@user_id AND asset_id=30000006;", player.UserId);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player, "raid_battle_skip", "batch-rollback-five", SkipBody(1, 2)));
        Assert.Equal("raid_ticket_not_enough", error.Code);
        Assert.Equal(before, await scope.ScalarAsync("SELECT SUM(exp) FROM player_units WHERE user_id=@user_id;", player.UserId));
        await AssertBalancesAsync(scope, player.UserId, 146800, 240, 8, 1);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='batch-rollback-five';", player.UserId));
    }

    [Fact]
    public async Task NativeSkipRequestIdsPermitImmediateSameCountAndKeepConcurrentRetriesOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62701);
        await FullClearAsync(fixture.Flow, player);
        await scope.ExecuteAsync("""
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,'{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            """, player.UserId);
        var now = DateTimeOffset.UtcNow;
        async Task<JsonObject> Skip(string id)
        {
            var body = SkipBody(1, 2);
            body["request_id"] = id;
            return await fixture.Flow.ExecuteAsync(player, "raid_battle_skip", body, null, now, CancellationToken.None);
        }
        var first = await Skip("raid-skip-first");
        var second = await Task.WhenAll(Skip("raid-skip-second"), Skip("raid-skip-second"));
        Assert.True(JsonNode.DeepEquals(second[0], second[1]));
        Assert.Equal(5L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND outcome='finished';", player.UserId));
        Assert.True(JsonNode.DeepEquals(first, await Skip("raid-skip-first")));
        await AssertBalancesAsync(scope, player.UserId, 149500, 600, 5, 6);
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData(null)]
    public async Task NativeSkipRejectsInvalidExplicitRequestId(string? id)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62702);
        var body = SkipBody(1, 2);
        body["request_id"] = id;
        var error = await Assert.ThrowsAsync<ProtocolException>(() => fixture.Flow.ExecuteAsync(player,
            "raid_battle_skip", body, null, DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal("operation_id_invalid", error.Code);
    }

    [Fact]
    public async Task NativePhaseRequestsReplayWithoutChargingOrRewardingTwice()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62020);
        var now = DateTimeOffset.UtcNow;
        Task<JsonObject> Native(string route, JsonObject body) =>
            fixture.Flow.ExecuteAsync(player, route, body, null, now, CancellationToken.None);
        for (var phase = 1; phase <= 3; phase++)
        {
            var starts = await Task.WhenAll(Native("raid_battle_start", NativeStartBody(phase)),
                Native("raid_battle_start", NativeStartBody(phase)));
            Assert.True(JsonNode.DeepEquals(starts[0], starts[1]));
            var finishes = await Task.WhenAll(Native("raid_battle_finish", FinishBody(phase)),
                Native("raid_battle_finish", FinishBody(phase)));
            Assert.True(JsonNode.DeepEquals(finishes[0], finishes[1]));
        }
        Assert.Equal(9L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", player.UserId));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id AND source_kind='raid-ticket';", player.UserId));
        await Native("raid_battle_start", StartBody(1));
        Assert.Equal(2L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task BothGroupsStartAtFirstTeamAndRejectOutOfOrderWithoutState(int group)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62100 + group);
        var body = NativeStartBody(1);
        body["deck"]!["deck_group_id"] = group;
        body["deck"]!["deck_id"] = 3;
        var failure = await Assert.ThrowsAsync<ProtocolException>(() => fixture.Flow.ExecuteAsync(
            player, "raid_battle_start", body, "bad-order", DateTimeOffset.UtcNow, CancellationToken.None));
        Assert.Equal("raid_deck_out_of_order", failure.Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        body["deck"]!["deck_id"] = 1;
        var response = await fixture.Flow.ExecuteAsync(player, "raid_battle_start", body, "first-team", DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("2400001188", response["user_raid_boss_battle"]!["remaining_boss_hp"]!.ToString());
    }

    [Fact]
    public async Task NativeDeckReferenceRejectsInvalidGroupsIdsAndConflictsWithoutCreatingAnAttempt()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62021);
        foreach (var kind in new[] { "group", "missing-group", "null-deck", "flat-conflict",
                     "flat-group", "zero-id", "large-id", "empty-deck" })
        {
            var body = NativeStartBody(1);
            var expected = "invalid_specialized_body";
            switch (kind)
            {
                case "group": body["deck"]!["deck_group_id"] = 3; expected = "invalid_specialized_deck_group"; break;
                case "missing-group": body["deck"]!.AsObject().Remove("deck_group_id"); break;
                case "null-deck": body["deck"] = null; break;
                case "flat-conflict": body["deck_id"] = 2; expected = "specialized_battle_conflict"; break;
                case "flat-group": body["deck_group_id"] = 0; expected = "invalid_specialized_deck_group"; break;
                case "zero-id": body["deck"]!["deck_id"] = 0; expected = "invalid_specialized_deck"; break;
                case "large-id": body["deck"]!["deck_id"] = 6; expected = "invalid_specialized_deck"; break;
                case "empty-deck": body["deck"]!["deck_id"] = 5; expected = "specialized_deck_empty"; break;
            }
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
                "raid_battle_start", "invalid-native-" + kind, body));
            Assert.Equal(expected, error.Code);
        }
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        var valid = NativeStartBody(1);
        valid["deck_id"] = "1";
        valid["deck_group_id"] = "1";
        await Run(fixture.Flow, player, "raid_battle_start", "native-both", valid);
        await Run(fixture.Flow, player, "raid_battle_finish", "native-finish", FinishBody(1));
        var reused = NativeStartBody(2); reused["deck"]!["deck_id"] = 1;
        Assert.Equal("raid_deck_already_used", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, player, "raid_battle_start", "native-reused", reused))).Code);
        var continuation = NativeStartBody(2); continuation["deck"]!["deck_group_id"] = 2;
        Assert.Equal("specialized_battle_conflict", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, player, "raid_battle_start", "native-wrong-continuation", continuation))).Code);
        Assert.Equal(1L, await scope.ScalarAsync("""
            SELECT jsonb_array_length(sorted_out_decks_info_json) FROM player_raid_boss_battles
            WHERE user_id=@user_id AND completed_at IS NULL;
            """, player.UserId));
        await Run(fixture.Flow, player, "raid_battle_start", "native-phase2", NativeStartBody(2));
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 10, 10);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task FirstRaidLevel999PieceOnlySweepDisplaysEveryAwardAndReplaysWithoutDuplicates(int count)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true, raidId: 1);
        var player = await SeedAsync(scope, 62900 + count);
        await PrepareJumpPlayerAsync(scope, player.UserId, 1);
        var cleared = await ClearLevelAsync(fixture, player, 1, 999, "piece-display-clear");
        Assert.Equal(4, cleared["rewards"]!.AsArray().Count);
        var beforePieces = await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId);
        var body = SkipBody(999, count); body["raid_id"] = 1;
        var result = await Run(fixture.Flow, player, "raid_battle_skip", "piece-display-skip", body);
        Assert.Equal((1200 * count).ToString(), result["reward"]!["user_exp"]!.ToString());
        AssertSkillPointSummary(result, 150 * count);
        Assert.Equal((150 * count).ToString(), result["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        var rows = result["rewards"]!.AsArray();
        Assert.Equal(4 * count, rows.Count);
        Assert.Equal(4 * count, result["user_raid_pieces"]!.AsArray().Count);
        Assert.All(rows.OfType<JsonObject>(), row =>
        {
            Assert.Equal("50", row["reward_type"]!.ToString());
            Assert.Equal("7012", row["any_type"]!.ToString());
            Assert.Equal("101014", row["any_id"]!.ToString());
            Assert.Equal("1", row["any_num"]!.ToString());
        });
        Assert.Equal(99 - count, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000161;", player.UserId));
        Assert.Equal(100 - count, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=30000006;", player.UserId));
        using var rebuilt = new RaidFixture(scope.ConnectionString, raidId: 1);
        Assert.Equal(result.ToJsonString(), (await Run(rebuilt.Flow, player,
            "raid_battle_skip", "piece-display-skip", body)).ToJsonString());
        Assert.Equal(beforePieces + 4 * count, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
    }

    [Fact]
    public async Task NativePieceDropsFreezeCompatibleStatsAndPaidSettlementReplaysTheSamePiece()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true);
        var player = await SeedAsync(scope, 62007);
        await Run(fixture.Flow, player, "raid_battle_start", "piece-start", StartBody(1));
        await Run(fixture.Flow, player, "raid_battle_finish", "piece-finish", FinishBody(1));
        var result = await Run(fixture.Flow, player, "raid_battle_retire", "piece-retire", RetireBody(true));
        var piece = Assert.Single(result["user_raid_pieces"]!.AsArray())!;
        Assert.Equal("17", piece["raid_id"]!.GetValue<string>());
        Assert.Equal("101", piece["raid_piece_element_id"]!.GetValue<string>());
        Assert.Equal("1", piece["rarity"]!.GetValue<string>());
        Assert.Equal("3", piece["cost"]!.GetValue<string>());
        Assert.Contains(piece["raid_piece_effect_id"]!.GetValue<string>(), new[] { "100101", "1500101" });
        Assert.True(int.Parse(piece["effect_value"]!.GetValue<string>()) > 0);
        Assert.Equal(1L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17
                AND raid_piece_element_id=101 AND rarity=1 AND cost=3
                AND raid_piece_effect_id IN (100101,1500101) AND effect_value=cost*effect_size AND effect_value>0;
            """, player.UserId));
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.Equal(result.ToJsonString(), (await Run(rebuilt.Flow, player,
            "raid_battle_retire", "piece-retire", RetireBody(true))).ToJsonString());
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
    }

    [Fact]
    public async Task ExplicitlyDisabledCompatibilityCannotAwardAnUnknownProfileOrConsumeATicket()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true, useCompatibleProfiles: false);
        var player = await SeedAsync(scope, 62008);
        await Run(fixture.Flow, player, "raid_battle_start", "disabled-start", StartBody(1));
        await Run(fixture.Flow, player, "raid_battle_finish", "disabled-finish", FinishBody(1));
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_retire", "disabled-retire", RetireBody(true)));
        Assert.Equal("piece_profile_not_recovered", error.Code);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='disabled-retire';", player.UserId));
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 10, 10);
    }

    [Fact]
    public async Task FreePracticeAndRetireDiscardFrozenRewardsWithoutTicketOrStaminaCost()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62001);
        await Run(fixture.Flow, player, "raid_battle_start", "start", StartBody(1));
        var finished = await Run(fixture.Flow, player, "raid_battle_finish", "phase1", FinishBody(1));
        Assert.Equal("2", finished["user_raid_boss_battle"]!["current_phase_no"]!.GetValue<string>());
        Assert.Equal("0", finished["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Empty(finished["rewards"]!.AsArray());
        Assert.Equal(finished["before_user_units"]!.ToJsonString(), finished["user_units"]!.ToJsonString());
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 10, 10);

        var duplicate = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_finish", "duplicate", FinishBody(1)));
        Assert.Equal("raid_battle_not_started", duplicate.Code);
        var mismatch = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_retire", "wrong-event", new JsonObject { ["raid_id"] = 16, ["is_use_ticket"] = 0 }));
        Assert.Equal("specialized_battle_conflict", mismatch.Code);
        var retired = await Run(fixture.Flow, player, "raid_battle_retire", "retire", RetireBody(false));
        Assert.Null(retired["user_raid_boss_battle"]);
        Assert.Equal("0", retired["achieved_max_level"]!.GetValue<string>());
        Assert.Equal("0", retired["reward"]!["skill_point"]!.GetValue<string>());
        Assert.Equal(retired.ToJsonString(), (await Run(fixture.Flow, player,
            "raid_battle_retire", "retire", RetireBody(false))).ToJsonString());
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 10, 10);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
    }

    [Fact]
    public async Task PaidRetireUsesFrozenRewardsAndConcurrentReplayAcrossServiceRebuild()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62002);
        await Run(fixture.Flow, player, "raid_battle_start", "start", StartBody(1));
        await Run(fixture.Flow, player, "raid_battle_finish", "phase1", FinishBody(1));
        using var replaced = new RaidFixture(scope.ConnectionString, changeRewards: true);
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Run(replaced.Flow, player,
            "raid_battle_retire", "paid-retire", RetireBody(true))));
        Assert.Equal(responses[0].ToJsonString(), responses[1].ToJsonString());
        var response = responses[0];
        Assert.Equal("0", response["achieved_max_level"]!.GetValue<string>());
        Assert.Equal("300", response["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("300", response["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("40", response["reward"]!["skill_point"]!.GetValue<string>());
        AssertSkillPointSummary(response, 40);
        Assert.Equal("40", response["extends_rewards"]!["event_point"]!["base_reward"]!.GetValue<string>());
        Assert.Equal("20", response["extends_rewards"]!["event_point"]!["effective_reward"]!.GetValue<string>());
        Assert.Equal("145000", response["before_user_status"]!["exp"]!.GetValue<string>());
        Assert.Equal("145300", response["user_status"]!["exp"]!.GetValue<string>());
        await AssertBalancesAsync(scope, player.UserId, 145300, 40, 9, 10);
        Assert.Equal(300L, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=201;", player.UserId));
        Assert.Equal(60L, await EventPointAsync(scope, player.UserId));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='raid-ticket';", player.UserId));
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.Equal(response.ToJsonString(), (await Run(rebuilt.Flow, player,
            "raid_battle_retire", "paid-retire", RetireBody(true))).ToJsonString());
        var duplicate = await Assert.ThrowsAsync<ProtocolException>(() => Run(rebuilt.Flow, player,
            "raid_battle_retire", "paid-retire-again", RetireBody(true)));
        Assert.Equal("raid_battle_missing", duplicate.Code);
        await AssertBalancesAsync(scope, player.UserId, 145300, 40, 9, 10);
    }

    [Fact]
    public async Task FullClearClaimsAllPhasesAndNativeAllPhaseRewardExactlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62003);
        Assert.Equal("0", (await Run(fixture.Flow, player, "raid_top", "", new JsonObject()))["achieved_max_level"]!.GetValue<string>());
        await Run(fixture.Flow, player, "raid_battle_start", "start1", StartBody(1));
        await Run(fixture.Flow, player, "raid_battle_finish", "finish1", FinishBody(1));
        var reused = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_start", "reused", StartBody(2, deck: 1)));
        Assert.Equal("raid_deck_already_used", reused.Code);
        await Run(fixture.Flow, player, "raid_battle_start", "start2", StartBody(2));
        await Run(fixture.Flow, player, "raid_battle_finish", "finish2", FinishBody(2));
        await Run(fixture.Flow, player, "raid_battle_start", "start3", StartBody(3));
        var finished = await Run(fixture.Flow, player, "raid_battle_finish", "finish3", FinishBody(3));
        Assert.Equal("30", finished["user_raid_boss_battle"]!["status"]!.GetValue<string>());
        Assert.Equal("1", finished["achieved_max_level"]!.GetValue<string>());
        Assert.Equal("900", finished["reward"]!["user_exp"]!.GetValue<string>());
        Assert.Equal("900", finished["reward"]!["unit_exp"]!.GetValue<string>());
        Assert.Equal("120", finished["reward"]!["skill_point"]!.GetValue<string>());
        AssertSkillPointSummary(finished, 120);
        Assert.Equal("420", finished["extends_rewards"]!["event_point"]!["base_reward"]!.GetValue<string>());
        Assert.Equal("48", finished["extends_rewards"]!["event_point"]!["effective_reward"]!.GetValue<string>());
        Assert.Equal(468L, await EventPointAsync(scope, player.UserId));
        foreach (var unit in new[] { 101, 201, 301 })
            Assert.Equal(300L, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=" + unit + ";", player.UserId));
        await AssertBalancesAsync(scope, player.UserId, 145900, 120, 9, 10);
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.Equal("1", (await Run(rebuilt.Flow, player, "raid_top", "", new JsonObject()))["achieved_max_level"]!.GetValue<string>());
        Assert.Equal(finished.ToJsonString(), (await Run(rebuilt.Flow, player,
            "raid_battle_finish", "finish3", FinishBody(3))).ToJsonString());
        var duplicate = await Assert.ThrowsAsync<ProtocolException>(() => Run(rebuilt.Flow, player,
            "raid_battle_finish", "finish3-again", FinishBody(3)));
        Assert.Equal("raid_battle_missing", duplicate.Code);
        await AssertBalancesAsync(scope, player.UserId, 145900, 120, 9, 10);
    }

    [Fact]
    public async Task SkipRequiresFullClearCeilingConsumesBothNativeTicketsAndReplaysWithoutNewRewards()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62004);
        var beforeClear = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_skip", "not-cleared", SkipBody(1, 2)));
        Assert.Equal("raid_skip_not_cleared", beforeClear.Code);
        await FullClearAsync(fixture.Flow, player);
        var otherLevel = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_skip", "other-level", SkipBody(2, 1)));
        Assert.Equal("raid_skip_not_cleared", otherLevel.Code);
        await scope.ExecuteAsync("""
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,
                '{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            """, player.UserId);
        var skipped = await Run(fixture.Flow, player, "raid_battle_skip", "skip2", SkipBody(1, 2));
        Assert.Equal("1", skipped["achieved_max_level"]!.GetValue<string>());
        Assert.Equal("1800", skipped["reward"]!["user_exp"]!.GetValue<string>());
        AssertSkillPointSummary(skipped, 240);
        Assert.Empty(skipped["rewards"]!.AsArray());
        Assert.Equal("240", skipped["extends_rewards"]!["event_point"]!["base_reward"]!.GetValue<string>());
        Assert.Equal("120", skipped["extends_rewards"]!["event_point"]!["effective_reward"]!.GetValue<string>());
        await AssertBalancesAsync(scope, player.UserId, 147700, 360, 7, 8);
        Assert.Equal(828L, await EventPointAsync(scope, player.UserId));
        Assert.Equal(2100L, await scope.ScalarAsync("SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id=101;", player.UserId));
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.Equal(skipped.ToJsonString(), (await Run(rebuilt.Flow, player,
            "raid_battle_skip", "skip2", SkipBody(1, 2))).ToJsonString());
        await AssertBalancesAsync(scope, player.UserId, 147700, 360, 7, 8);
        Assert.Equal(3L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND outcome='finished';", player.UserId));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(999)]
    public async Task SkipRejectsUnpublishedCountsWithoutCreatingBattlesOrSpending(int count)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62040);
        await FullClearAsync(fixture.Flow, player);
        var points = await EventPointAsync(scope, player.UserId);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_skip", "invalid-count", SkipBody(1, count)));
        Assert.Equal("invalid_raid_skip_num", error.Code);
        await AssertBalancesAsync(scope, player.UserId, 145900, 120, 9, 10);
        Assert.Equal(points, await EventPointAsync(scope, player.UserId));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='invalid-count';", player.UserId));
    }

    [Theory]
    [InlineData(1, 4, 1445, true)]
    [InlineData(4, 4, 1445, true)]
    [InlineData(5, 4, 1445, false)]
    [InlineData(10, 4, 1445, false)]
    [InlineData(5, 1445, 4, false)]
    [InlineData(10, 10, 10, true)]
    public async Task SkipBatchHonorsBothTicketBalancesAndNeverPartiallyCommits(
        int count, int raidTickets, int skipTickets, bool succeeds)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62041);
        await FullClearAsync(fixture.Flow, player);
        await scope.ExecuteAsync($"UPDATE player_asset_balances SET amount={raidTickets} WHERE user_id=@user_id AND asset_id=19000941; " +
            $"UPDATE player_asset_balances SET amount={skipTickets} WHERE user_id=@user_id AND asset_id=30000006;", player.UserId);
        await scope.ExecuteAsync("""
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,
                '{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            """, player.UserId);
        var points = await EventPointAsync(scope, player.UserId);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        if (!succeeds)
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
                "raid_battle_skip", "batch-boundary", SkipBody(1, count)));
            Assert.Equal("raid_ticket_not_enough", error.Code);
            await AssertBalancesAsync(scope, player.UserId, 145900, 120, raidTickets, skipTickets);
            Assert.Equal(points, await EventPointAsync(scope, player.UserId));
            Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
            Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
            Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='batch-boundary';", player.UserId));
            return;
        }
        var receipt = await Run(fixture.Flow, player, "raid_battle_skip", "batch-boundary", SkipBody(1, count));
        Assert.Equal((900L * count).ToString(CultureInfo.InvariantCulture), receipt["reward"]!["user_exp"]!.GetValue<string>());
        AssertSkillPointSummary(receipt, 120L * count);
        Assert.Empty(receipt["rewards"]!.AsArray());
        Assert.Empty(receipt["user_raid_pieces"]!.AsArray());
        await AssertBalancesAsync(scope, player.UserId, 145900 + 900L * count, 120 + 120L * count, raidTickets - count, skipTickets - count);
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.Equal(receipt.ToJsonString(), (await Run(rebuilt.Flow, player,
            "raid_battle_skip", "batch-boundary", SkipBody(1, count))).ToJsonString());
        await AssertBalancesAsync(scope, player.UserId, 145900 + 900L * count, 120 + 120L * count, raidTickets - count, skipTickets - count);
        Assert.Equal(1L + count, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
    }

    [Fact]
    public async Task InsufficientRaidTicketRollsBackFinalPhaseAndKeepsRetryableFrozenPlan()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62005);
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND asset_id=19000941;", player.UserId);
        await Run(fixture.Flow, player, "raid_battle_start", "start1", StartBody(1));
        await Run(fixture.Flow, player, "raid_battle_finish", "finish1", FinishBody(1));
        await Run(fixture.Flow, player, "raid_battle_start", "start2", StartBody(2));
        await Run(fixture.Flow, player, "raid_battle_finish", "finish2", FinishBody(2));
        await Run(fixture.Flow, player, "raid_battle_start", "start3", StartBody(3));
        var failed = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_finish", "finish3", FinishBody(3)));
        Assert.Equal("raid_ticket_not_enough", failed.Code);
        Assert.Equal(10L, await scope.ScalarAsync("SELECT status FROM player_raid_boss_battles WHERE user_id=@user_id AND completed_at IS NULL;", player.UserId));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='finish3';", player.UserId));
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 0, 10);
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=1 WHERE user_id=@user_id AND asset_id=19000941;", player.UserId);
        await Run(fixture.Flow, player, "raid_battle_finish", "finish3", FinishBody(3));
        await AssertBalancesAsync(scope, player.UserId, 145900, 120, 0, 10);
    }

    [Fact]
    public async Task InvalidBossStateAndForeignIdentityCannotConsumeOrCommitTheAttempt()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62006);
        await Run(fixture.Flow, player, "raid_battle_start", "start1", StartBody(1));
        var invalid = FinishBody(1); invalid["boss_info"]!["hp"] = long.MaxValue;
        Assert.Equal("invalid_raid_result", (await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow,
            player, "raid_battle_finish", "invalid-hp", invalid))).Code);
        invalid = FinishBody(1); invalid["boss_info"]!["skill_power"] = -1;
        Assert.Equal("invalid_raid_result", (await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow,
            player, "raid_battle_finish", "invalid-power", invalid))).Code);
        invalid = FinishBody(1); invalid["raid_level"] = 2;
        Assert.Equal("specialized_battle_conflict", (await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow,
            player, "raid_battle_finish", "invalid-level", invalid))).Code);
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 10, 10);
        await Run(fixture.Flow, player, "raid_battle_finish", "finish1", FinishBody(1));
        await Run(fixture.Flow, player, "raid_battle_retire", "discard", RetireBody(false));
    }

    private static async Task FullClearAsync(SpecializedGameplayFlowService flow, FriendSession player)
    {
        for (var phase = 1; phase <= 3; phase++)
        {
            await Run(flow, player, "raid_battle_start", "start" + phase, StartBody(phase));
            await Run(flow, player, "raid_battle_finish", "finish" + phase, FinishBody(phase));
        }
    }

    [Fact]
    public async Task CoinPassiveUsesFrozenPhaseDeckAndPaidRetireReplaysOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withCoins: true);
        var player = await SeedAsync(scope, 62020);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step) VALUES(@user_id,8903,5,3);" +
            "INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level) VALUES(@user_id,8903,0,2,100890301,1);", player.UserId);
        var start = StartBody(1);
        start["decks"]![0]!["positions"]![0]!["unit_id"] = "8903";
        await Run(fixture.Flow, player, "raid_battle_start", "coin-start", start);
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=8903;", player.UserId);
        await Run(fixture.Flow, player, "raid_battle_finish", "coin-finish", FinishBody(1));
        var claim = await Run(fixture.Flow, player, "raid_battle_retire", "coin-retire", RetireBody(true));
        var reward = claim["reward"]!;
        var basic = long.Parse(reward["ordinary_coin"]!.ToString(), CultureInfo.InvariantCulture);
        var bonus = long.Parse(reward["boost_ordinary_coin"]!.ToString(), CultureInfo.InvariantCulture);
        Assert.True(basic > 0);
        Assert.Equal(basic * 8000 / 10000, bonus);
        AssertRewardTotal(claim, "40", 1101, 0, basic);
        AssertSkillPointSummary(claim, 40);
        AssertRewardTotal(claim, "70", 1101, 0, bonus);
        Assert.DoesNotContain(claim["rewards"]!.AsArray(), row =>
            row!["any_type"]!.ToString() == "3201" && row["reward_type"]!.ToString() == "70");
        var coins = await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", player.UserId);
        Assert.Equal(basic + bonus, coins);
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.Equal(claim.ToJsonString(), (await Run(rebuilt.Flow, player, "raid_battle_retire", "coin-retire", RetireBody(true))).ToJsonString());
        Assert.Equal(coins, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", player.UserId));
    }

    [Fact]
    public async Task RepeatedFrozenRandomAssetsSettleOnceAndReplayAcrossRebuild()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62201);
        await Run(fixture.Flow, player, "raid_battle_start", "duplicate-assets-start", StartBody(1));
        // Independent native draws may hit the same stackable reward twice.
        // Preserve the frozen rows and original probabilities, aggregate only on posting.
        await scope.ExecuteAsync("""
            UPDATE player_raid_boss_battles SET result_json=jsonb_set(result_json,
                '{phases,0,assets}', '[{"type":1101,"id":0,"num":10000},{"type":1101,"id":0,"num":10000}]'::jsonb)
            WHERE user_id=@user_id AND completed_at IS NULL;
            """, player.UserId);
        await Run(fixture.Flow, player, "raid_battle_finish", "duplicate-assets-finish", FinishBody(1));
        var receipt = await Run(fixture.Flow, player, "raid_battle_retire", "duplicate-assets-claim", RetireBody(true));
        var coin = Assert.Single(receipt["rewards"]!.AsArray(), row =>
            row!["any_type"]!.ToString() == "1101" && row["any_id"]!.ToString() == "0");
        Assert.Equal("20000", coin!["any_num"]!.ToString());
        Assert.Equal("50", coin!["reward_type"]!.GetValue<string>());
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.True(JsonNode.DeepEquals(receipt, await Run(rebuilt.Flow, player,
            "raid_battle_retire", "duplicate-assets-claim", RetireBody(true))));
        Assert.Equal(20000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", player.UserId));
        Assert.Equal(9, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='raid' AND assortment_type=1101;", player.UserId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FrozenMixedRewardsKeepNativeCategoriesAndQuantitiesAcrossSettlementReplay(bool fullClear)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withCoins: true);
        var player = await SeedAsync(scope, fullClear ? 62203 : 62202);
        JsonObject receipt = null!;
        for (var phase = 1; phase <= (fullClear ? 3 : 1); phase++)
        {
            await Run(fixture.Flow, player, "raid_battle_start", $"mixed-start-{phase}", StartBody(phase));
            if (phase == 1)
                await scope.ExecuteAsync("""
                    UPDATE player_raid_boss_battles SET result_json=jsonb_set(jsonb_set(result_json,
                        '{phases,0,assets}', '[{"type":1101,"id":0,"num":10000},
                            {"type":1101,"id":0,"num":10000},{"type":3201,"id":0,"num":7}]'::jsonb),
                        '{all_phase_reward}', '{"type":1101,"id":0,"num":37}'::jsonb)
                    WHERE user_id=@user_id AND completed_at IS NULL;
                    """, player.UserId);
            receipt = await Run(fixture.Flow, player, "raid_battle_finish", $"mixed-finish-{phase}", FinishBody(phase));
        }
        var route = fullClear ? "raid_battle_finish" : "raid_battle_retire";
        var operation = fullClear ? "mixed-finish-3" : "mixed-retire";
        var body = fullClear ? FinishBody(3) : RetireBody(true);
        if (!fullClear) receipt = await Run(fixture.Flow, player, route, operation, body);

        AssertRewardTotal(receipt, "40", 1101, 0, fullClear ? 340 : 101);
        AssertSkillPointSummary(receipt, fullClear ? 120 : 40);
        AssertRewardTotal(receipt, "50", 1101, 0, 20000);
        AssertRewardTotal(receipt, "50", 3201, 0, 7);
        Assert.Equal(fullClear ? 6 : 3, receipt["rewards"]!.AsArray().Count);
        Assert.DoesNotContain(receipt["rewards"]!.AsArray(), row => row!["reward_type"]!.ToString() == "70");
        using var rebuilt = new RaidFixture(scope.ConnectionString);
        Assert.True(JsonNode.DeepEquals(receipt, await Run(rebuilt.Flow, player, route, operation, body)));
        await AssertBalancesAsync(scope, player.UserId, fullClear ? 145900 : 145300, fullClear ? 127 : 47, 9, 10);
        Assert.Equal(fullClear ? 20340L : 20101L, await scope.ScalarAsync("""
            SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;
            """, player.UserId));
        Assert.Equal(fullClear ? 3L : 1L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='raid' AND assortment_type=1101;
            """, player.UserId));
        Assert.Equal(fullClear ? 1L : 0L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='raid-all-phase';
            """, player.UserId));
    }

    [Theory]
    [InlineData(1, 1, 30)]
    [InlineData(11, 2, 60)]
    [InlineData(41, 3, 120)]
    public async Task FirstRaidSkillPointOnlyClaimsAndFourSkipsKeepBalancesWithoutEmptyClaimItems(
        int level, int phases, int skillPoints)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, raidId: 1);
        var player = await SeedAsync(scope, 62300 + level);
        await scope.ExecuteAsync("UPDATE player_asset_balances SET asset_id=19000161 WHERE user_id=@user_id AND asset_id=19000941;", player.UserId);
        JsonObject claim = null!;
        for (var phase = 1; phase <= phases; phase++)
        {
            var start = StartBody(phase);
            start["raid_id"] = 1; start["raid_level"] = level;
            await Run(fixture.Flow, player, "raid_battle_start", $"first-start-{phase}", start);
            var finish = FinishBody(phase);
            finish["raid_id"] = 1; finish["raid_level"] = level;
            claim = await Run(fixture.Flow, player, "raid_battle_finish", $"first-finish-{phase}", finish);
        }
        AssertSkillPointSummary(claim, skillPoints);
        Assert.Empty(claim["rewards"]!.AsArray());
        await scope.ExecuteAsync("""
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,
                '{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            """, player.UserId);
        var body = SkipBody(level, 4); body["raid_id"] = 1;
        var skipped = await Run(fixture.Flow, player, "raid_battle_skip", "first-skip-four", body);
        AssertSkillPointSummary(skipped, skillPoints * 4L);
        Assert.Empty(skipped["rewards"]!.AsArray());
        if (level == 41)
        {
            Assert.Equal("480", skipped["reward"]!["skill_point"]!.GetValue<string>());
            Assert.Equal("480", skipped["extends_rewards"]!["event_point"]!["base_reward"]!.GetValue<string>());
        }
        var ledgerCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        using var rebuilt = new RaidFixture(scope.ConnectionString, raidId: 1);
        Assert.True(JsonNode.DeepEquals(skipped, await Run(rebuilt.Flow, player,
            "raid_battle_skip", "first-skip-four", body)));
        Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(skillPoints * 5L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=3201 AND asset_id=0;", player.UserId));
        Assert.Equal(5L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000161;", player.UserId));
        Assert.Equal(6L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=30000006;", player.UserId));
    }

    [Theory]
    [InlineData(1, 0, 14500)]
    [InlineData(1, 1, 14400)]
    [InlineData(17, 0, 15500)]
    [InlineData(17, 1, 15200)]
    public async Task JumpClearPaysEveryNewLevelOnceAndUnlocksLowerSkips(int raidId, int initialLevel, long prize)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, raidId: raidId);
        var player = await SeedAsync(scope, 62400 + raidId + initialLevel);
        await PrepareJumpPlayerAsync(scope, player.UserId, raidId);
        if (initialLevel > 0) await ClearLevelAsync(fixture, player, raidId, initialLevel, "initial");
        var receipt = await ClearLevelAsync(fixture, player, raidId, 51, "jump");
        Assert.Equal("51", receipt["achieved_max_level"]!.ToString());
        Assert.Equal((120 + prize).ToString(), receipt["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        Assert.True(JsonNode.DeepEquals(receipt, await Run(fixture.Flow, player,
            "raid_battle_finish", "jump-finish-3", LevelFinish(raidId, 51, 3))));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        foreach (var level in new[] { 51, 1 })
        {
            var repeated = await ClearLevelAsync(fixture, player, raidId, level, "repeat-" + level);
            Assert.Equal((raidId == 1 && level == 1 ? 30 : 120).ToString(),
                repeated["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        }
        foreach (var level in new[] { 1, 50, 51 })
        {
            var count = level == 50 ? 10 : 1;
            var skip = SkipBody(level, count); skip["raid_id"] = raidId;
            var skipped = await Run(fixture.Flow, player, "raid_battle_skip", "lower-skip-" + level, skip);
            Assert.Equal(((raidId == 1 && level == 1 ? 30 : 120) * count).ToString(),
                skipped["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        }
        var above = SkipBody(52, 1); above["raid_id"] = raidId;
        Assert.Equal("raid_skip_not_cleared", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(fixture.Flow, player, "raid_battle_skip", "above-max", above))).Code);
        Assert.Equal(51, await scope.ScalarAsync("""
            SELECT COUNT(DISTINCT e.value) FROM player_raid_boss_battles b,
                LATERAL jsonb_array_elements(b.result_json->'claimed_level_clear_levels') e
            WHERE user_id=@user_id;
            """, player.UserId));
        // Only actual battles count toward victory missions and rankings.
        Assert.Equal(15 + initialLevel, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND outcome='finished';", player.UserId));
    }

    [Theory]
    [InlineData(1, 0, 14000)]
    [InlineData(1, 1, 13900)]
    [InlineData(17, 0, 15000)]
    [InlineData(17, 1, 14700)]
    public async Task LegacyJumpCompensatesOnlyUnpaidLevelsAndLeavesOldReceiptsAndDuplicateAwards(
        int raidId, int initialLevel, long missing)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, raidId: raidId);
        var player = await SeedAsync(scope, 62500 + raidId + initialLevel);
        await PrepareJumpPlayerAsync(scope, player.UserId, raidId);
        if (initialLevel > 0) await ClearLevelAsync(fixture, player, raidId, 1, "legacy-initial");
        JsonObject oldReceipt = null!;
        foreach (var operation in new[] { "legacy-jump", "legacy-repeat" })
        {
            for (var phase = 1; phase <= 3; phase++)
            {
                var start = StartBody(phase); start["raid_id"] = raidId; start["raid_level"] = 51;
                await Run(fixture.Flow, player, "raid_battle_start", operation + "-start-" + phase, start);
                if (phase == 1)
                    await scope.ExecuteAsync("""
                        UPDATE player_raid_boss_battles SET result_json=jsonb_set(result_json,
                            '{level_clear_rewards}',jsonb_build_array(result_json->'all_phase_reward' ||
                                jsonb_build_object('level',raid_level)))
                        WHERE user_id=@user_id AND completed_at IS NULL;
                        """, player.UserId);
                oldReceipt = await Run(fixture.Flow, player, "raid_battle_finish",
                    operation + "-finish-" + phase, LevelFinish(raidId, 51, phase));
            }
            Assert.Equal("620", oldReceipt["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
            await scope.ExecuteAsync("""
                UPDATE player_raid_boss_battles SET result_json=result_json -
                    'level_clear_rewards' - 'claimed_level_clear_levels' WHERE user_id=@user_id AND completed_at IS NOT NULL;
                """, player.UserId);
        }
        var before = await scope.ScalarAsync("SELECT SUM(event_point) FROM player_event_progress WHERE user_id=@user_id;", player.UserId);
        Assert.True(JsonNode.DeepEquals(oldReceipt, await Run(fixture.Flow, player,
            "raid_battle_finish", "legacy-repeat-finish-3", LevelFinish(raidId, 51, 3))));
        Assert.Equal(before, await scope.ScalarAsync("SELECT SUM(event_point) FROM player_event_progress WHERE user_id=@user_id;", player.UserId));
        var skip = SkipBody(1, 2); skip["raid_id"] = raidId;
        var receipts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Run(fixture.Flow, player, "raid_battle_skip", "legacy-compensation", skip)));
        Assert.True(JsonNode.DeepEquals(receipts[0], receipts[1]));
        var phasePoints = raidId == 1 ? 30 : 120;
        Assert.Equal((missing + phasePoints * 2).ToString(),
            receipts[0]["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        var repeated = await Run(fixture.Flow, player, "raid_battle_skip", "after-compensation", skip);
        Assert.Equal((phasePoints * 2).ToString(), repeated["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        Assert.Equal(50 - initialLevel, await scope.ScalarAsync("""
            SELECT COUNT(DISTINCT e.value) FROM player_raid_boss_battles b,
                LATERAL jsonb_array_elements(b.result_json->'claimed_level_clear_levels') e
            WHERE user_id=@user_id;
            """, player.UserId));
        Assert.Equal(6 + initialLevel, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        Assert.True(await scope.ScalarAsync("SELECT SUM(event_point) FROM player_event_progress WHERE user_id=@user_id;", player.UserId) >= before + missing + phasePoints * 4);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JumpClearFreezesRewardsAndLegacyPendingSettlementRollsBackBeforeSingleConcurrentClaim(bool legacyPending)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, legacyPending ? 62601 : 62600);
        await PrepareJumpPlayerAsync(scope, player.UserId, 17);
        for (var phase = 1; phase <= 3; phase++)
        {
            var start = StartBody(phase); start["raid_level"] = 51;
            await Run(fixture.Flow, player, "raid_battle_start", "frozen-start-" + phase, start);
            if (phase < 3) await Run(fixture.Flow, player, "raid_battle_finish",
                "frozen-finish-" + phase, LevelFinish(17, 51, phase));
        }
        if (legacyPending)
            await scope.ExecuteAsync("""
                UPDATE player_raid_boss_battles SET result_json=result_json - 'level_clear_rewards'
                WHERE user_id=@user_id AND completed_at IS NULL;
                """, player.UserId);
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=0 WHERE user_id=@user_id AND asset_id=19000941;", player.UserId);
        using var replaced = new RaidFixture(scope.ConnectionString, changeClearRewards: true);
        Assert.Equal("raid_ticket_not_enough", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(replaced.Flow, player, "raid_battle_finish", "frozen-final", LevelFinish(17, 51, 3)))).Code);
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='frozen-final';", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id
                AND (completed_at IS NOT NULL OR result_json ? 'claimed_level_clear_levels');
            """, player.UserId));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=100 WHERE user_id=@user_id AND asset_id=19000941;", player.UserId);
        var responses = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            Run(replaced.Flow, player, "raid_battle_finish", "frozen-final", LevelFinish(17, 51, 3))));
        Assert.True(JsonNode.DeepEquals(responses[0], responses[1]));
        // Existing plans freeze every level; pre-upgrade pending battles retain
        // their target prize and recover other levels from the current catalog.
        Assert.Equal((120 + 15500 + (legacyPending ? 50 : 0)).ToString(),
            responses[0]["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
        Assert.Equal(51, await scope.ScalarAsync("""
            SELECT jsonb_array_length(result_json->'claimed_level_clear_levels')
            FROM player_raid_boss_battles WHERE user_id=@user_id;
            """, player.UserId));
        Assert.Equal(99, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", player.UserId));
    }

    [Fact]
    public async Task FirstClearRewardHistoryRemainsSeparateForEachRaid()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var first = new RaidFixture(scope.ConnectionString, raidId: 1);
        using var last = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62602);
        await PrepareJumpPlayerAsync(scope, player.UserId, 17);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,2201,19000161,100);", player.UserId);
        foreach (var (fixture, raidId, expected) in new[] { (last, 17, 15620), (first, 1, 14620) })
        {
            var receipt = await ClearLevelAsync(fixture, player, raidId, 51, "separate-" + raidId);
            Assert.Equal(expected.ToString(), receipt["extends_rewards"]!["event_point"]!["base_reward"]!.ToString());
            Assert.Equal(1, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id AND raid_id={raidId} AND jsonb_array_length(result_json->'claimed_level_clear_levels')=51;", player.UserId));
        }
    }

    private static async Task PrepareJumpPlayerAsync(MercenarySupportTestScope scope, long user, int raidId)
    {
        var ticket = raidId == 1 ? 19000161 : 19000941;
        await scope.ExecuteAsync($"UPDATE player_asset_balances SET amount=100,asset_id={ticket} WHERE user_id=@user_id AND asset_id=19000941;" +
            "UPDATE player_asset_balances SET amount=100 WHERE user_id=@user_id AND asset_id=30000006;", user);
        await scope.ExecuteAsync("""
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,'{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,
                'specialized-decks-local/v1');
            """, user);
    }

    private static async Task<JsonObject> ClearLevelAsync(RaidFixture fixture, FriendSession player, int raidId, int level, string operation)
    {
        JsonObject result = null!;
        var phases = raidId == 1 && level <= 10 ? 1 : 3;
        for (var phase = 1; phase <= phases; phase++)
        {
            var start = StartBody(phase); start["raid_id"] = raidId; start["raid_level"] = level;
            await Run(fixture.Flow, player, "raid_battle_start", operation + "-start-" + phase, start);
            result = await Run(fixture.Flow, player, "raid_battle_finish", operation + "-finish-" + phase, LevelFinish(raidId, level, phase));
        }
        return result;
    }

    private static JsonObject LevelFinish(int raidId, int level, int phase)
    {
        var result = FinishBody(phase); result["raid_id"] = raidId; result["raid_level"] = level; return result;
    }

    private static void AssertSkillPointSummary(JsonObject receipt, long amount)
    {
        Assert.Equal(amount.ToString(CultureInfo.InvariantCulture),
            receipt["reward"]!["skill_point"]!.GetValue<string>());
        Assert.DoesNotContain(receipt["rewards"]!.AsArray(), row =>
            row!["any_type"]!.ToString() == "3201" && row["reward_type"]!.ToString() == "40");
    }

    private static void AssertRewardTotal(JsonObject receipt, string rewardType, int type, long id, long amount)
    {
        var rows = receipt["rewards"]!.AsArray().OfType<JsonObject>().Where(row =>
            row["reward_type"]!.GetValue<string>() == rewardType &&
            row["any_type"]!.GetValue<string>() == type.ToString(CultureInfo.InvariantCulture) &&
            row["any_id"]!.GetValue<string>() == id.ToString(CultureInfo.InvariantCulture)).ToArray();
        Assert.NotEmpty(rows);
        Assert.Equal(amount, rows.Sum(row => long.Parse(row["any_num"]!.GetValue<string>(), CultureInfo.InvariantCulture)));
    }

    private static Task<JsonObject> Run(SpecializedGameplayFlowService flow, FriendSession player,
        string route, string operation, JsonObject body) =>
        flow.ExecuteAsync(player, route, body, operation, DateTimeOffset.UtcNow, CancellationToken.None);

    private static JsonObject StartBody(int phase, int? deck = null) => new()
    {
        ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase, ["deck_id"] = deck ?? phase,
        ["decks"] = new JsonArray(Enumerable.Range(1, 3).Select(id => (JsonNode)new JsonObject
        {
            ["deck_id"] = id.ToString(), ["auto_settings"] = null,
            ["positions"] = new JsonArray(new JsonObject
                { ["pos"] = "1", ["unit_id"] = (id * 100 + 1).ToString(),
                    ["equipments"] = new JsonArray(), ["mercenary"] = null })
        }).ToArray())
    };

    private static JsonObject NativeStartBody(int phase)
    {
        var body = StartBody(phase);
        body.Remove("deck_id");
        body["deck"] = new JsonObject { ["deck_id"] = phase, ["deck_group_id"] = 1 };
        return body;
    }

    private static JsonObject FinishBody(int phase) => new()
    {
        ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
        ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0,
            ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
    };

    private static JsonObject RetireBody(bool paid) => new() { ["raid_id"] = 17, ["is_use_ticket"] = paid ? 1 : 0 };
    private static JsonObject SkipBody(int level, int count) => new()
        { ["raid_id"] = 17, ["raid_level"] = level, ["deck_id"] = 1, ["skip_num"] = count };

    private static async Task<FriendSession> SeedAsync(MercenarySupportTestScope scope, long user)
    {
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created,user_rank,user_exp)
            VALUES(@user_id,'device-'||@user_id,'alias-'||@user_id,'Raid test','key-'||@user_id,
                'token-'||@user_id,'session-'||@user_id,TRUE,31,145000);
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3),(@user_id,301,4,3);
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,100,100,0,NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000941,10,NOW()),(@user_id,2201,30000006,10,NOW());
            """, user);
        return new(user, "token-" + user, "session-" + user, "device-" + user);
    }

    private static async Task AssertBalancesAsync(MercenarySupportTestScope scope, long user,
        long exp, long skill, long raidTicket, long skipTicket)
    {
        Assert.Equal(exp, await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", user));
        Assert.Equal(skill, await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=3201;", user));
        Assert.Equal(raidTicket, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", user));
        Assert.Equal(skipTicket, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=30000006;", user));
        Assert.Equal(100L, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", user));
    }

    private static Task<long> EventPointAsync(MercenarySupportTestScope scope, long user) =>
        scope.ScalarAsync("SELECT COALESCE(SUM(event_point),0) FROM player_event_progress WHERE user_id=@user_id AND event_group_id=94;", user);

    private sealed class RaidFixture : IDisposable
    {
        private readonly ServiceProvider services;
        public SpecializedGameplayFlowService Flow { get; }
        public RaidFixture(string connectionString, bool changeRewards = false, bool withPieceDrops = false,
            bool? useCompatibleProfiles = null, bool withCoins = false, int raidId = 17, bool changeClearRewards = false)
        {
            var values = new Dictionary<string, string?>
                { ["ConnectionStrings:LostFlag"] = connectionString, ["Storage:Provider"] = "Postgres",
                    ["GameplayPublication:RaidId"] = raidId.ToString(CultureInfo.InvariantCulture) };
            if (useCompatibleProfiles.HasValue)
                values["GameplayPublication:UseCompatiblePieceProfiles"] = useCompatibleProfiles.Value.ToString();
            var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var environment = new TestEnvironment(ServerContentRoot);
            var master = JsonNode.Parse(File.ReadAllText(Path.Combine(ServerContentRoot, "Content", RecoveredRaidCatalog.FileName)))!.AsObject();
            var raidKey = raidId.ToString(CultureInfo.InvariantCulture);
            if (changeClearRewards)
                foreach (var row in master["level_zones"]!.AsArray().OfType<JsonObject>()
                             .Where(r => r["raid_id"]!.GetValue<string>() == raidKey))
                    foreach (var key in new[] { "all_phase_achieve_reward_num_min", "all_phase_achieve_reward_num_max" })
                        row[key] = (long.Parse(row[key]!.ToString(), CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture);
            if (withCoins)
                foreach (var row in master["level_zone_phases"]!.AsArray().OfType<JsonObject>()
                             .Where(r => r["raid_id"]!.GetValue<string>() == raidKey))
                    row["reward_ordinary_coin"] = "101";
            if (withPieceDrops)
            {
                // Retain a real native one-star drop while making its weighted draw deterministic.
                foreach (var row in master["effective_drop_boxes"]!.AsArray().OfType<JsonObject>()
                             .Where(r => r["raid_id"]!.GetValue<string>() == raidKey))
                {
                    var weight = row["reward_id"]!.GetValue<string>() == (raidId == 1 ? "101014" : "1701011") ? "1" : "0";
                    row["weight_start"] = weight;
                    row["weight_end"] = weight;
                }
            }
            else
            {
                // Isolate fee/EXP lifecycle tests from randomly selected rewards.
                foreach (var row in master["drop_success_groups"]!.AsArray().OfType<JsonObject>()
                             .Where(r => r["raid_id"]!.GetValue<string>() == raidKey))
                    foreach (var key in new[] { "phase_1_pick_num", "phase_2_pick_num", "phase_3_pick_num" }) row[key] = "0";
            }
            if (changeRewards)
            {
                foreach (var row in master["level_zone_phases"]!.AsArray().OfType<JsonObject>().Where(r => r["raid_id"]!.GetValue<string>() == "17"))
                    row["reward_user_exp"] = "9999";
                master["raids"]!.AsArray().OfType<JsonObject>().Single(r => r["id"]!.GetValue<string>() == "17")["battle_ticket_item_id"] = "19000001";
            }
            services = new ServiceCollection().AddSingleton(new PostgresPlayerAssetStore(config))
                .AddSingleton(AlphaPlayableUnitCatalog.LoadFromContentRoot(ServerContentRoot))
                .AddRankingSnapshots(ServerContentRoot)
                .AddSingleton(BattleGrowthCatalog.LoadFromContentRoot(ServerContentRoot))
                .AddSingleton(RaidContributionCatalog.Load()).BuildServiceProvider();
            Flow = new(config, new RecoveredRaidCatalog(master), new RecoveredTotalWarCatalog(environment), services);
        }
        public void Dispose() => services.Dispose();
    }

    private static string ServerContentRoot => Path.Combine(FindProjectRoot(), "src", "LostFlag.Server");
    private static string FindProjectRoot()
    {
        var roots = new List<string> { AppContext.BaseDirectory, Directory.GetCurrentDirectory() };
        var configured = Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
        if (!string.IsNullOrWhiteSpace(configured)) roots.Insert(0, configured);
        foreach (var root in roots)
            for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
                if (File.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj"))) return directory.FullName;
        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }
    private sealed class TestEnvironment(string contentRootPath) : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "LostFlag.Server.Tests";
        public string EnvironmentName { get; set; } = "Development";
        public string ContentRootPath { get; set; } = contentRootPath;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string WebRootPath { get; set; } = contentRootPath;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
