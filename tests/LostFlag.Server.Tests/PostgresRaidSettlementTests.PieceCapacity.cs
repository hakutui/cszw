using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRaidSettlementTests
{
    private static Task SeedCapacityPieces(MercenarySupportTestScope scope, long user, int count, int raidId = 17) =>
        scope.ExecuteAsync($"""
            INSERT INTO player_raid_pieces(user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,{raidId},101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,{count});
            """, user);

    [Theory]
    [InlineData(3000)]
    [InlineData(3001)]
    public async Task PieceCapFullInventoryRejectsNewBattleAndSkipWithoutSpending(int count)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62950);
        await SeedCapacityPieces(scope, player.UserId, count);
        foreach (var route in new[] { "raid_battle_start", "raid_battle_skip" })
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
                route, route, route.EndsWith("start") ? StartBody(1) : SkipBody(1, 1)));
            Assert.Equal("specialized_piece_capacity_reached", error.Code);
            Assert.Contains("3000", error.Message);
        }
        Assert.Equal(count, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", player.UserId));
        await AssertBalancesAsync(scope, player.UserId, 145000, 0, 10, 10);
    }

    [Fact]
    public async Task PieceCapReservesFullFrozenBattleAndPreservesPaidRetire()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true);
        var player = await SeedAsync(scope, 62951);
        await SeedCapacityPieces(scope, player.UserId, 2999);
        var rejected = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_start", "cap-start", StartBody(1)));
        Assert.Equal("specialized_piece_capacity_reached", rejected.Code);
        await scope.ExecuteAsync("DELETE FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId);
        await SeedCapacityPieces(scope, player.UserId, 2996);
        await Run(fixture.Flow, player, "raid_battle_start", "cap-start", StartBody(1));
        await using (var c = new Npgsql.NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await LostFlag.Server.Storage.PostgresPlayerAssetLock.AcquireAsync(c, t, player.UserId, CancellationToken.None);
            var reserved = await Assert.ThrowsAsync<ProtocolException>(() =>
                SpecializedGameplayFlowService.InsertPieceAsync(c, t, "player_raid_pieces", "raid_id",
                    "raid_piece_element_id", "raid_piece_effect_id", player.UserId, 17, 101, 1, 1, 1, 1, 1,
                    DateTimeOffset.UtcNow, CancellationToken.None));
            Assert.Equal("specialized_piece_capacity_reached", reserved.Code);
        }
        await Run(fixture.Flow, player, "raid_battle_finish", "cap-finish", FinishBody(1));
        var paid = await Run(fixture.Flow, player, "raid_battle_retire", "cap-retire", RetireBody(true));
        Assert.NotEmpty(paid["user_raid_pieces"]!.AsArray());
        Assert.InRange(await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND disposed_at IS NULL;", player.UserId), 2997, 3000);
        Assert.Equal(paid.ToJsonString(), (await Run(fixture.Flow, player, "raid_battle_retire", "cap-retire", RetireBody(true))).ToJsonString());
    }

    [Fact]
    public async Task PieceCapSkipBatchOverCapacityRollsBackAllRewardsAndTickets()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true);
        var player = await SeedAsync(scope, 62952);
        await FullClearAsync(fixture.Flow, player);
        await scope.ExecuteAsync("""
            DELETE FROM player_raid_pieces WHERE user_id=@user_id;
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,'{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}'::jsonb,'specialized-decks-local/v1');
            """, player.UserId);
        await SeedCapacityPieces(scope, player.UserId, 2996);
        var exp = await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId);
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId);
        var battles = await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId);
        var failure = await Assert.ThrowsAsync<ProtocolException>(() => Run(fixture.Flow, player,
            "raid_battle_skip", "cap-batch", SkipBody(1, 2)));
        Assert.Equal("specialized_piece_capacity_reached", failure.Code);
        Assert.Equal(2996, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(exp, await scope.ScalarAsync("SELECT user_exp FROM players WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(battles, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(9, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", player.UserId));
        Assert.Equal(10, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=30000006;", player.UserId));
        var success = await Run(fixture.Flow, player, "raid_battle_skip", "cap-batch", SkipBody(1, 1));
        Assert.Equal(3000, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id;", player.UserId));
        Assert.Equal(success.ToJsonString(), (await Run(fixture.Flow, player, "raid_battle_skip", "cap-batch", SkipBody(1, 1))).ToJsonString());
    }
    [Fact]
    public async Task PieceCapOldPeriodDoesNotBlockNewBattleOrFrozenRewardSettlement()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true);
        var player = await SeedAsync(scope, 62953);
        await SeedCapacityPieces(scope, player.UserId, 6756, 16);
        await Run(fixture.Flow, player, "raid_battle_start", "period-start", StartBody(1));
        await Run(fixture.Flow, player, "raid_battle_finish", "period-finish", FinishBody(1));
        var paid = await Run(fixture.Flow, player, "raid_battle_retire", "period-retire", RetireBody(true));
        Assert.NotEmpty(paid["user_raid_pieces"]!.AsArray());
        Assert.Equal(6756, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=16 AND disposed_at IS NULL;", player.UserId));
        Assert.InRange(await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17 AND disposed_at IS NULL;", player.UserId), 1, 3000);
        Assert.Equal(paid.ToJsonString(), (await Run(fixture.Flow, player, "raid_battle_retire", "period-retire", RetireBody(true))).ToJsonString());
    }

    [Fact]
    public async Task PieceCapFrozenReservationsOnlyOccupyTheirOwnRaidPeriod()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString, withPieceDrops: true);
        var player = await SeedAsync(scope, 62954);
        await SeedCapacityPieces(scope, player.UserId, 2996);
        await SeedCapacityPieces(scope, player.UserId, 2999, 16);
        await Run(fixture.Flow, player, "raid_battle_start", "reserve-period-start", StartBody(1));
        await using var c = new Npgsql.NpgsqlConnection(scope.ConnectionString);
        await c.OpenAsync();
        await using var t = await c.BeginTransactionAsync();
        await LostFlag.Server.Storage.PostgresPlayerAssetLock.AcquireAsync(c, t, player.UserId, CancellationToken.None);
        await SpecializedGameplayFlowService.InsertPieceAsync(c, t, "player_raid_pieces", "raid_id",
            "raid_piece_element_id", "raid_piece_effect_id", player.UserId, 16, 101, 1, 1, 1, 1, 1,
            DateTimeOffset.UtcNow, CancellationToken.None);
        await t.CommitAsync();
        Assert.Equal(3000, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=16 AND disposed_at IS NULL;", player.UserId));
        Assert.Equal(2996, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17 AND disposed_at IS NULL;", player.UserId));
    }

}
