using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRaidSettlementTests
{
    [Fact]
    public async Task ExpiredRaidSkipReplayPreservesEveryAssetPointAndProgressAndNewActionsStillWork()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var fixture = new RaidFixture(scope.ConnectionString);
        var player = await SeedAsync(scope, 62891);
        await FullClearAsync(fixture.Flow, player);
        await scope.ExecuteAsync("""
            INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
            VALUES(@user_id,1,1,1,'{"DeckId":1,"Positions":[{"Pos":1,"UnitId":101,"Equipments":[]}]}','specialized-decks-local/v1');
            """,player.UserId);
        var body = SkipBody(1,1);
        await Run(fixture.Flow,player,"raid_battle_skip","retention-skip",body);
        await AssertBalancesAsync(scope,player.UserId,146800,240,8,9);
        var marker=OperationResponseRetentionPolicy.ExpiredResponse.Replace("'","''");
        await scope.ExecuteAsync($"UPDATE player_operations SET response_json='{marker}' WHERE user_id=@user_id AND route='specialized/raid_battle_skip' AND operation_id='retention-skip';",player.UserId);
        await scope.ExecuteAsync("""
            UPDATE player_raid_boss_battles SET temporary_decks_json='[]',sorted_out_decks_info_json='[]',drop_info_json='[]'
            WHERE user_id=@user_id AND completed_at IS NOT NULL
              AND started_at<(SELECT max(started_at) FROM player_raid_boss_battles WHERE user_id=@user_id);
            """,player.UserId);
        var before = await RetentionPlayerState(scope.ConnectionString,player.UserId);
        var points = await EventPointAsync(scope,player.UserId);
        foreach(var attempt in Enumerable.Range(0,2))
        {
            var error=await Assert.ThrowsAsync<ProtocolException>(()=>Run(fixture.Flow,player,"raid_battle_skip","retention-skip",body));
            Assert.Equal("operation_conflict",error.Code);
        }
        var conflict=await Assert.ThrowsAsync<ProtocolException>(()=>Run(fixture.Flow,player,"raid_battle_skip","retention-skip",SkipBody(1,2)));
        Assert.Equal("specialized_operation_conflict",conflict.Code);
        Assert.Equal(before,await RetentionPlayerState(scope.ConnectionString,player.UserId));
        Assert.Equal(points,await EventPointAsync(scope,player.UserId));
        await AssertBalancesAsync(scope,player.UserId,146800,240,8,9);
        await Run(fixture.Flow,player,"raid_battle_skip","after-retention-new-action",body);
        await AssertBalancesAsync(scope,player.UserId,147700,360,7,8);
        Assert.True(await EventPointAsync(scope,player.UserId)>points);
    }

    private static async Task<string?> RetentionPlayerState(string cs,long user)
    {
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        await using var cmd=new NpgsqlCommand("""
            SELECT jsonb_build_object(
                'player',(SELECT to_jsonb(p) FROM players p WHERE user_id=@user),
                'balances',(SELECT jsonb_agg(to_jsonb(b) ORDER BY assortment_type,asset_id) FROM player_asset_balances b WHERE user_id=@user),
                'event_progress',(SELECT jsonb_agg(to_jsonb(e) ORDER BY event_group_id) FROM player_event_progress e WHERE user_id=@user),
                'raid_status',(SELECT jsonb_agg(to_jsonb(r) ORDER BY raid_id) FROM player_raid_statuses r WHERE user_id=@user),
                'stamina',(SELECT to_jsonb(s) FROM player_battle_stamina s WHERE user_id=@user),
                'units',(SELECT jsonb_agg(to_jsonb(u) ORDER BY unit_id) FROM player_units u WHERE user_id=@user)
            )::text;
            """,c);cmd.Parameters.AddWithValue("user",user);return await cmd.ExecuteScalarAsync() as string;
    }
}
