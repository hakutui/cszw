using System.Text.Json.Nodes;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresTotalWarSettlementTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task RepeatedMaterialDropsCommitSkipAndReplayWithoutLosingRewards(int drops)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new SettlementFixture(scope.ConnectionString, repeatedAssetDrops: drops);
        var player = await SeedPlayerAsync(scope, 61067);
        await scope.ExecuteAsync("UPDATE player_battle_stamina SET current_stamina=999 WHERE user_id=@user_id;", player.UserId);
        var now = DateTimeOffset.UtcNow;
        await FinishStageAsync(fixture.Flow, player, 42, 101, now);
        var first = await Run(fixture.Flow, player, "totalwar_commit_score", "repeated-drop-commit", CommitBody(), now);
        AssertMaterialReward(first, drops);
        Assert.Equal(drops, await MaterialBalance());
        var body = CommitBody(); body["skip_num"] = 2;
        var skipped = await Run(fixture.Flow, player, "totalwar_commit_score_skip", "repeated-drop-skip", body, now.AddSeconds(1));
        AssertMaterialReward(skipped, 2 * drops);
        Assert.Equal(3 * drops, await MaterialBalance());
        var stamina = await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        using var rebuilt = new SettlementFixture(scope.ConnectionString, repeatedAssetDrops: drops);
        var replay = await Run(rebuilt.Flow, player, "totalwar_commit_score_skip", "repeated-drop-skip", body, now.AddSeconds(2));
        Assert.True(JsonNode.DeepEquals(skipped, replay));
        Assert.Equal(3 * drops, await MaterialBalance());
        Assert.Equal(stamina, await scope.ScalarAsync("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(3 * drops, await scope.ScalarAsync("SELECT SUM(delta) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=2014004;", player.UserId));

        Task<long> MaterialBalance() => scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=2014004;", player.UserId);
    }

    private static void AssertMaterialReward(JsonObject response, int count)
    {
        var reward = Assert.Single(response["rewards"]!.AsArray().OfType<JsonObject>()
            .Where(row => row["any_type"]!.ToString() == "2201" && row["any_id"]!.ToString() == "2014004"));
        Assert.Equal(count.ToString(), reward["any_num"]!.ToString());
    }
}
