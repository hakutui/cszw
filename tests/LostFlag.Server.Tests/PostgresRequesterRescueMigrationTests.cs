using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresRequesterRescueMigrationTests
{
    [Fact]
    public async Task HistoricalBindingUsesPostTimeAndRetirementWithoutBackfillingGifts()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(206);
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token)
            VALUES(100001,'requester-history','requester-history','Owner','key','token'),
                  (100002,'helper-history','helper-history','Helper','key','token');
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(100001,1040,0,321,NOW());
            INSERT INTO event_release_revisions(revision_id,event_group_id,event_top_group_id,root_event_id,root_chapter_id,
                published_stage_ids,created_at)
            VALUES('33000000-0000-0000-0000-000000000001',3,303,31,300300,ARRAY[5003107],'2026-09-01T00:00:00Z');
            INSERT INTO event_release_deployments(deployment_id,revision_id,event_group_id,starts_at,ends_at,published_at,retired_at)
            VALUES('33000000-0000-0000-0000-000000000002','33000000-0000-0000-0000-000000000001',3,
                '2026-10-01T00:00:00Z','2026-11-01T00:00:00Z','2026-09-20T00:00:00Z','2026-10-15T00:00:00Z'),
                ('33000000-0000-0000-0000-000000000003','33000000-0000-0000-0000-000000000001',3,
                '2026-11-01T00:00:00Z','2026-12-01T00:00:00Z','2026-10-20T00:00:00Z',NULL);
            INSERT INTO player_rescue_requests(rescue_code,requester_user_id,accepted_user_id,accepted_at,target_event_id,
                target_battle_category,target_battle_id,status,reward_committed,created_at,updated_at,completed_at)
            VALUES('old-success',100001,100002,'2026-10-10T00:00:00Z',31,1,5003107,3,TRUE,'2026-10-10T00:00:00Z','2026-10-11T00:00:00Z','2026-10-11T00:00:00Z'),
                ('old-pending',100001,100002,'2026-10-12T00:00:00Z',31,1,5003107,2,FALSE,'2026-10-12T00:00:00Z','2026-10-12T00:00:00Z',NULL),
                ('retired-gap',100001,100002,'2026-10-16T00:00:00Z',31,1,5003107,2,FALSE,'2026-10-16T00:00:00Z','2026-10-16T00:00:00Z',NULL),
                ('before-first',100001,100002,'2026-09-01T00:00:00Z',31,1,5003107,2,FALSE,'2026-09-01T00:00:00Z','2026-09-01T00:00:00Z',NULL),
                ('new-success',100001,100002,'2026-11-05T00:00:00Z',31,1,5003107,3,FALSE,'2026-11-05T00:00:00Z','2026-11-06T00:00:00Z','2026-11-06T00:00:00Z');
            """, 100001);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration, default);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_deployment_id='33000000-0000-0000-0000-000000000002';", 100001));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_deployment_id='33000000-0000-0000-0000-000000000003';", 100001));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_deployment_id IS NULL;", 100001));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM requester_rescue_entitlements WHERE requester_user_id=@user_id AND presentbox_slot_id IS NULL;", 100001));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id;", 100001));
        Assert.Equal(321, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", 100001));
        await PostgresTestEnvironment.MigrateAsync(configuration, default);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM requester_rescue_entitlements;", 100001));
    }
}
