using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresSpecializedPieceCapacityTests
{
    [Theory]
    [InlineData("raid")]
    [InlineData("totalwar")]
    public async Task ConcurrentGrantsRespect3000PerPeriodIncludingLockedAndSocketed(string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        const long user = 62960;
        await scope.ExecuteAsync("INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created) VALUES(@user_id,'cap-device','cap-alias','Capacity test','cap-key','cap-token','cap-session',TRUE);", user);
        await scope.ExecuteAsync($"""
            INSERT INTO player_{mode}_pieces(user_id,{mode}_id,{mode}_piece_element_id,rarity,cost,
                {mode}_piece_effect_id,effect_size,effect_value,is_locked,is_in_kaleidoscope,got_at,updated_at)
            SELECT @user_id,1,101,1,1,1,1,1,FALSE,FALSE,NOW(),NOW() FROM generate_series(1,6756) n;
            INSERT INTO player_{mode}_pieces(user_id,{mode}_id,{mode}_piece_element_id,rarity,cost,
                {mode}_piece_effect_id,effect_size,effect_value,is_locked,is_in_kaleidoscope,got_at,updated_at)
            SELECT @user_id,2,101,1,1,1,1,1,n<=100,n<=24,NOW(),NOW() FROM generate_series(1,2999) n;
            INSERT INTO player_{mode}_pieces(user_id,{mode}_id,{mode}_piece_element_id,rarity,cost,
                {mode}_piece_effect_id,effect_size,effect_value,got_at,updated_at,disposed_at)
            VALUES(@user_id,1,101,1,1,1,1,1,NOW(),NOW(),NOW());
            """, user);
        async Task<bool> Grant()
        {
            await using var c = new NpgsqlConnection(scope.ConnectionString);
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await PostgresPlayerAssetLock.AcquireAsync(c, t, user, CancellationToken.None);
            try
            {
                await SpecializedGameplayFlowService.InsertPieceAsync(c, t, $"player_{mode}_pieces",
                    mode + "_id", mode + "_piece_element_id", mode + "_piece_effect_id",
                    user, 2, 101, 1, 1, 1, 1, 1, DateTimeOffset.UtcNow, CancellationToken.None);
                await t.CommitAsync();
                return true;
            }
            catch (ProtocolException e)
            {
                Assert.Equal("specialized_piece_capacity_reached", e.Code);
                return false;
            }
        }
        var results = await Task.WhenAll(Grant(), Grant());
        Assert.Single(results, x => x);
        Assert.Equal(3000, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_{mode}_pieces WHERE user_id=@user_id AND {mode}_id=2 AND disposed_at IS NULL;", user));
        Assert.Equal(24, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_{mode}_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", user));
        Assert.Equal(6756, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_{mode}_pieces WHERE user_id=@user_id AND {mode}_id=1 AND disposed_at IS NULL;", user));
    }
}
