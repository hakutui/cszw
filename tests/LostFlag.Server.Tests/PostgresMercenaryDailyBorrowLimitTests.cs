using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresMercenaryDailyBorrowLimitTests
{
    [Fact]
    public async Task UpgradeFrom157PreservesUsesClaimsSnapshotsAndActiveAndBattleUniqueness()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(157);
        await scope.ExecuteAsync("""
            INSERT INTO players(user_id,device_uuid,alias_id,user_name,crypto_key,access_token,session_id,is_created)
            VALUES(1,'borrower','L1','Borrower','key','token','session',true),
                  (2,'owner','L2','Owner','key','token','session',true);
            INSERT INTO mercenary_gameplay_uses(use_id,mode,battle_id,borrower_user_id,owner_user_id,
                mercenary_id,auth_id,business_date,started_at,mercenary_json,rule_revision,reward_ordinary_coin,
                settled_at,claimed_at,claim_operation_key)
            VALUES('11111111-1111-1111-1111-111111111111','raid','22222222-2222-2222-2222-222222222222',
                1,2,1,123,'2026-10-13','2026-10-13T00:00:00Z','{"unit_id":"201"}',
                'test-history',100,'2026-10-13T00:01:00Z','2026-10-13T00:02:00Z','paid-claim');
            INSERT INTO mercenary_expedition_uses(run_id,borrower_user_id,owner_user_id,mercenary_id,
                auth_id,rule_revision,business_date,started_at,mercenary_json,reward_ordinary_coin,settled_at)
            VALUES('33333333-3333-3333-3333-333333333333',1,2,1,123,'mercenary-expedition-local/v1',
                '2026-10-13','2026-10-13T00:00:00Z','{"unit_id":"201"}',100,'2026-10-13T03:00:00Z'),
                ('44444444-4444-4444-4444-444444444444',1,2,2,124,'mercenary-expedition-local/v1',
                '2026-10-13','2026-10-13T00:00:00Z','{"unit_id":"101"}',100,NULL);
            """, 1);
        var before = await HistoryAsync();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        await PostgresTestEnvironment.MigrateAsync(configuration, CancellationToken.None);
        Assert.Equal(before, await HistoryAsync());
        Assert.Equal(PostgresSchemaMigrator.LoadEmbeddedMigrations(typeof(PostgresSchemaMigrator).Assembly).Max(m => m.Version),
            await scope.ScalarAsync("SELECT MAX(version) FROM schema_migrations;", 1));

        await scope.ExecuteAsync("""
            INSERT INTO mercenary_gameplay_uses SELECT '55555555-5555-5555-5555-555555555555',mode,
                '66666666-6666-6666-6666-666666666666',borrower_user_id,owner_user_id,mercenary_id,auth_id,
                business_date,started_at,mercenary_json,rule_revision,reward_ordinary_coin,NULL,NULL,NULL
                FROM mercenary_gameplay_uses WHERE use_id='11111111-1111-1111-1111-111111111111';
            INSERT INTO mercenary_expedition_uses SELECT '77777777-7777-7777-7777-777777777777',
                borrower_user_id,owner_user_id,mercenary_id,auth_id,rule_revision,business_date,started_at,
                mercenary_json,reward_ordinary_coin,NULL,NULL,NULL FROM mercenary_expedition_uses
                WHERE run_id='33333333-3333-3333-3333-333333333333';
            """, 1);
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses;", 1));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_expedition_uses;", 1));
        var active = await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync("""
            INSERT INTO mercenary_expedition_uses SELECT '88888888-8888-8888-8888-888888888888',
                borrower_user_id,owner_user_id,mercenary_id,auth_id,rule_revision,business_date,started_at,
                mercenary_json,reward_ordinary_coin,NULL,NULL,NULL FROM mercenary_expedition_uses
                WHERE run_id='44444444-4444-4444-4444-444444444444';
            """, 1));
        Assert.Equal("ux_mercenary_expedition_active", active.ConstraintName);
        var duplicateBattle = await Assert.ThrowsAsync<PostgresException>(() => scope.ExecuteAsync("""
            INSERT INTO mercenary_gameplay_uses SELECT '99999999-9999-9999-9999-999999999999',mode,
                battle_id,borrower_user_id,owner_user_id,mercenary_id,auth_id,business_date,started_at,
                mercenary_json,rule_revision,reward_ordinary_coin,NULL,NULL,NULL FROM mercenary_gameplay_uses
                WHERE use_id='11111111-1111-1111-1111-111111111111';
            """, 1));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, duplicateBattle.SqlState);

        async Task<string> HistoryAsync()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT jsonb_build_object(
                    'gameplay',(SELECT jsonb_agg(to_jsonb(u) ORDER BY use_id) FROM mercenary_gameplay_uses u),
                    'expedition',(SELECT jsonb_agg(to_jsonb(u) ORDER BY run_id) FROM mercenary_expedition_uses u))::text;
                """, connection);
            return (string)(await command.ExecuteScalarAsync())!;
        }
    }

    [Theory]
    [InlineData("raid")]
    [InlineData("ruin")]
    public async Task DefaultOffReenabledAndConcurrentUsesKeepHistoryAndPayEachBattleOnce(string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var borrower = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await scope.SeedAsync(borrower.Id);
        await scope.SeedAsync(owner.Id);
        var support = await PostgresGameplayMercenaryTests.Save(factory.Services, owner, 201);
        var connectionString = factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("LostFlag")!;
        var guest = new JsonObject
        {
            ["user_id"] = owner.UserId, ["mercenary_id"] = support.MercenaryId.ToString(),
            ["auth_id"] = support.AuthId.ToString()
        };
        var now = new DateTimeOffset(2026, 10, 13, 4, 59, 59, TimeSpan.FromHours(9));
        var battles = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();

        Assert.Null(await BorrowAsync(battles[0], null, now));
        Assert.Null(await BorrowAsync(battles[0], true, now.AddHours(1)));
        await SettleAsync(battles[0], now.AddMinutes(30));
        Assert.Equal(mode + "_mercenary_used", (await BorrowAsync(Guid.NewGuid(), null, now))!.Code);
        Assert.All(await Task.WhenAll(battles.Skip(1).Select(id => BorrowAsync(id, false, now))), Assert.Null);
        Assert.Null(await BorrowAsync(battles[1], false, now));
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        Assert.Equal(mode + "_mercenary_used", (await BorrowAsync(Guid.NewGuid(), true, now))!.Code);
        Assert.Equal(mode + "_mercenary_used", (await BorrowAsync(Guid.NewGuid(), true, now.AddSeconds(1)))!.Code);
        Assert.Equal(mode + "_mercenary_used", (await BorrowAsync(Guid.NewGuid(), true, now.AddHours(2).AddMinutes(30).AddTicks(-1)))!.Code);

        var concurrent = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => BorrowAsync(Guid.NewGuid(), true, now.AddHours(2).AddMinutes(30))));
        Assert.Single(concurrent, error => error is null);
        Assert.Equal(mode + "_mercenary_used", Assert.Single(concurrent, error => error is not null)!.Code);
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id;", borrower.Id));
        foreach (var battle in battles) await SettleAsync(battle, now);
        var rewards = factory.Services.GetRequiredService<IMercenaryRewardStore>();
        var receipts = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => rewards.ReceiveAsync(owner.StoreSession, "daily-limit-reward", CancellationToken.None)));
        Assert.All(receipts, result => Assert.Contains(result.Status, new[] { MercenarySupportStatus.Completed, MercenarySupportStatus.Replayed }));
        Assert.Equal(receipts[0].ResponseJson, receipts[1].ResponseJson);
        var paid = Assert.Single(JsonNode.Parse(receipts[0].ResponseJson!)!["mercenary_rewards"]!.AsArray())!;
        Assert.Equal("3", paid["use_count"]!.GetValue<string>());
        Assert.Equal("3000", paid["reward_ordinary_coin"]!.GetValue<string>());
        Assert.Equal(3, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE owner_user_id=@user_id AND claimed_at IS NOT NULL;", owner.Id));

        async Task SettleAsync(Guid battle, DateTimeOffset at)
        {
            await using var c = new NpgsqlConnection(connectionString);
            await c.OpenAsync();
            await using var t = await c.BeginTransactionAsync();
            await PostgresGameplayMercenaryUses.SettleAsync(c, t, borrower.Id, mode, battle, at, CancellationToken.None);
            await t.CommitAsync();
        }

        async Task<ProtocolException?> BorrowAsync(Guid battle, bool? enabled, DateTimeOffset at)
        {
            await using var c = new NpgsqlConnection(connectionString);
            await c.OpenAsync();
            await using var transaction = await c.BeginTransactionAsync();
            foreach (var user in new[] { borrower.Id, owner.Id }.Order())
                await PostgresPlayerAssetLock.AcquireAsync(c, transaction, user, CancellationToken.None);
            try
            {
                // Real battle identity is required: pending reservations and completed
                // failures must no longer be inferred from the usage row alone.
                var sql = mode == "raid" ? """
                    INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,
                        current_phase_no,max_phase_no,status,remaining_boss_hp,revision,started_at,updated_at,completed_at,outcome)
                    VALUES(@battle,@user,17,1,1,1,3,3,1,'borrow-limit-fixture',@now,@now,@now,'finished')
                    ON CONFLICT(battle_id) DO NOTHING;
                    """ : """
                    INSERT INTO player_ruin_battles(ticket_id,user_id,session_id,ruin_id,ruin_level,revision,
                        started_at,completed_at,result_type,start_request,start_response,snapshot,finish_response)
                    VALUES(@battle,@user,'fixture',101,1,'borrow-limit-fixture',@now,@now,1,'fixture','{}','{}','{}')
                    ON CONFLICT(ticket_id) DO NOTHING;
                    """;
                await using (var q = new NpgsqlCommand(sql, c, transaction))
                {
                    q.Parameters.AddWithValue("battle", battle); q.Parameters.AddWithValue("user", borrower.Id);
                    q.Parameters.AddWithValue("now", at.ToUniversalTime()); await q.ExecuteNonQueryAsync();
                }
                if (enabled is { } value)
                    await PostgresGameplayMercenaryUses.RecordAsync(c, transaction, borrower.Id, mode, battle, guest, at, CancellationToken.None, value);
                else
                    await PostgresGameplayMercenaryUses.RecordAsync(c, transaction, borrower.Id, mode, battle, guest, at, CancellationToken.None);
                if (at >= now.AddHours(2) && !battles.Contains(battle))
                {
                    var reserve = mode == "raid"
                        ? "UPDATE player_raid_boss_battles SET completed_at=NULL,outcome=NULL WHERE battle_id=@battle;"
                        : "UPDATE player_ruin_battles SET completed_at=NULL,result_type=NULL,finish_response=NULL WHERE ticket_id=@battle;";
                    await using var q = new NpgsqlCommand(reserve, c, transaction);
                    q.Parameters.AddWithValue("battle", battle); await q.ExecuteNonQueryAsync();
                }
                await transaction.CommitAsync();
                return null;
            }
            catch (ProtocolException error)
            {
                await transaction.RollbackAsync();
                return error;
            }
        }
    }
}
