using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresHumanRescueMigrationTests
{
    [Fact]
    public async Task ExistingSuccessRightsKeepOriginalBusinessDayWithoutMintingOrResettingAssets()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(204);
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token)
            VALUES(100001,'migration-owner','migration-owner','Owner','key','token'),
                  (100002,'migration-helper','migration-helper','Helper','key','token');
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(100002,1040,0,12345,NOW());
            INSERT INTO player_rescue_requests(rescue_code,requester_user_id,accepted_user_id,
              target_battle_category,target_battle_id,status,created_at,updated_at,accepted_at,completed_at)
            SELECT 'migration-'||i,100001,100002,1,5003107,3,
              '2026-11-11T18:00:00Z','2026-11-11T19:59:59Z','2026-11-11T18:01:00Z','2026-11-11T19:59:59Z'
            FROM generate_series(1,4) i;
            INSERT INTO player_rescue_requests(rescue_code,requester_user_id,accepted_user_id,
              target_battle_category,target_battle_id,status,created_at,updated_at,accepted_at,completed_at)
            VALUES('migration-next',100001,100002,1,5003107,3,
              '2026-11-11T18:00:00Z','2026-11-11T20:00:00Z','2026-11-11T18:01:00Z','2026-11-11T20:00:00Z'),
              ('migration-failed',100001,100002,1,5003107,4,
              '2026-11-11T18:00:00Z','2026-11-11T20:00:00Z','2026-11-11T18:01:00Z','2026-11-11T20:00:00Z');
            """, 100002);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(5, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes", 100002));
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE business_date='2026-11-11' AND reward_point=100", 100002));
        Assert.Equal(4, await scope.ScalarAsync("SELECT MAX(ordinal) FROM human_rescue_successes WHERE business_date='2026-11-11'", 100002));
        Assert.Equal(1, await scope.ScalarAsync("SELECT ordinal FROM human_rescue_successes WHERE business_date='2026-11-12'", 100002));
        Assert.Equal(12345, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0", 100002));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id", 100002));
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(5, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes", 100002));
    }
}
