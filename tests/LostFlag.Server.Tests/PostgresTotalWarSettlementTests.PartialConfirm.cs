using System.Globalization;
using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Fact]
    public async Task RepeatedUnconfirmedFieldUsesLatestResultAndLeavesNoUnpaidTicketBlockingSkip()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61072);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;", player.UserId);
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 2; index++)
        {
            await Run(fixture.Flow, player, "totalwar_battle_start", "attempt-start-" + index, StartBody(42, 101), now.AddMinutes(index));
            var result = FinishBody(42, 101); result["score"]!["chunk_12_1"] = index + 1;
            await Run(fixture.Flow, player, "totalwar_battle_finish", "attempt-finish-" + index, result, now.AddMinutes(index));
        }
        await Run(fixture.Flow, player, "totalwar_commit_score", "attempt-confirm", CommitBody(), now.AddMinutes(2));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id AND outcome='finished' AND COALESCE((result_json->>'reward_committed')::boolean,false)=false;", player.UserId));
        var skip = CommitBody(); skip["skip_num"] = 1;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "attempt-skip", skip, now.AddMinutes(2));
        Assert.Equal("4", skipped["updated_user_data"]!["user_totalwar_status"]!["total_score"]!["chunk_12_1"]!.ToString());
        Assert.Single(skipped["rewards_by_stage_id"]!.AsArray(), group => group!["stage_id"]!.ToString() == "42");
    }

    [Theory]
    [InlineData(42)]
    [InlineData(43)]
    public async Task SplitConfirmationsAndSingleFieldUpdatesRetainOtherFrozenResults(int updatedStage)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString);
        var player = await SeedPlayerAsync(scope, 61071);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;", player.UserId);
        var now = DateTimeOffset.UtcNow;
        await Battle(42, 101, 1, 42, "first", now);
        await Run(fixture.Flow, player, "totalwar_commit_score", "first-commit", CommitBody(), now);
        var oldSnapshot = await scope.ScalarAsync("SELECT jsonb_array_length(result_json->'commit_snapshot') FROM player_totalwar_battles WHERE user_id=@user_id AND stage_id=42;", player.UserId);
        Assert.Equal(1, oldSnapshot);

        await Battle(43, 201, 2, 43, "second", now.AddMinutes(1));
        var both = await Run(fixture.Flow, player, "totalwar_commit_score", "second-commit", CommitBody(), now.AddMinutes(1));
        AssertBoth(both);
        Assert.Equal(127, await scope.ScalarAsync("SELECT total_score_12_1 FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", player.UserId));
        Assert.Equal(oldSnapshot, await scope.ScalarAsync("SELECT jsonb_array_length(result_json->'commit_snapshot') FROM player_totalwar_battles WHERE user_id=@user_id AND stage_id=42;", player.UserId));
        Assert.Equal(2, await scope.ScalarAsync("SELECT jsonb_array_length(result_json->'commit_snapshot') FROM player_totalwar_battles WHERE user_id=@user_id AND stage_id=43;", player.UserId));

        var skip = CommitBody(); skip["skip_num"] = 1;
        AssertBoth(await Run(fixture.Flow, player, "totalwar_commit_score_skip", "both-skip", skip, now.AddMinutes(1)));
        var expBefore = await scope.ScalarAsync("SELECT SUM(exp) FROM player_units WHERE user_id=@user_id;", player.UserId);
        await Battle(updatedStage, updatedStage == 42 ? 101 : 201, updatedStage == 42 ? 1 : 2, 100, "update", now.AddMinutes(2));
        var updated = await Run(fixture.Flow, player, "totalwar_commit_score", "update-commit", CommitBody(), now.AddMinutes(2));
        AssertBoth(updated);
        var retainedStage = updatedStage == 42 ? 43 : 42;
        var rows = updated["user_totalwar_stage_deck_infos"]!.AsArray().OfType<JsonObject>().Where(r => r["deck_type"]!.ToString() == "2");
        Assert.Equal("100", rows.Single(r => r["stage_id"]!.ToString() == updatedStage.ToString(CultureInfo.InvariantCulture))["score"]!["chunk_12_1"]!.ToString());
        Assert.Equal(retainedStage.ToString(CultureInfo.InvariantCulture), rows.Single(r => r["stage_id"]!.ToString() == retainedStage.ToString(CultureInfo.InvariantCulture))["score"]!["chunk_12_1"]!.ToString());
        Assert.Equal(expBefore + fixture.Catalog.Stage(42).RewardUnitExp + fixture.Catalog.Stage(43).RewardUnitExp,
            await scope.ScalarAsync("SELECT SUM(exp) FROM player_units WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(1, await scope.ScalarAsync("SELECT jsonb_array_length(result_json->'commit_snapshot') FROM player_totalwar_battles WHERE user_id=@user_id AND stage_id=42 ORDER BY started_at LIMIT 1;", player.UserId));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        using var rebuilt = new SettlementFixture(scope.ConnectionString);
        Assert.True(JsonNode.DeepEquals(updated, await Run(rebuilt.Flow, player, "totalwar_commit_score", "update-commit", CommitBody(), now.AddMinutes(3))));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(stamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        AssertBoth(await Run(rebuilt.Flow, player, "totalwar_commit_score_skip", "updated-skip", skip, now.AddMinutes(3)));

        async Task Battle(int stage, int unit, int deck, int score, string operation, DateTimeOffset at)
        {
            var start = StartBody(stage, unit); start["deck"]!["deck_id"] = deck;
            await Run(fixture.Flow, player, "totalwar_battle_start", operation + "-start", start, at);
            var finish = FinishBody(stage, unit); finish["score"]!["chunk_12_1"] = score;
            await Run(fixture.Flow, player, "totalwar_battle_finish", operation + "-finish", finish, at);
        }
        static void AssertBoth(JsonObject response)
        {
            Assert.Equal(new[] { 42, 43 }, response["rewards_by_stage_id"]!.AsArray().Select(r => int.Parse(r!["stage_id"]!.ToString())).Order());
            Assert.Equal(new[] { 42, 43 }, response["reward_details"]!.AsArray().Select(r => int.Parse(r!["stage_id"]!.ToString())).Order());
            if (response["user_totalwar_stage_deck_infos"] is JsonArray decks)
                Assert.Equal(new[] { 42, 43 }, decks.OfType<JsonObject>().Where(r => r["deck_type"]!.ToString() == "2").Select(r => int.Parse(r["stage_id"]!.ToString())).Order());
        }
    }
}
