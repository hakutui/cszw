using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEnhancementLedgerIndexTests
{
    [Theory]
    [InlineData("UPDATE player_asset_ledger SET delta=-2 WHERE user_id=900000131;")]
    [InlineData("DELETE FROM player_asset_ledger WHERE user_id=900000131;")]
    [InlineData("UPDATE player_asset_ledger SET source_key=source_key||':moved' WHERE user_id=900000131;")]
    [InlineData("INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at) VALUES(900000131,'asset_transaction:equipment_enhance:13100000000000000000000000000001:extra','equipment_enhancement',11001,2501,12001,-1,NOW());")]
    public async Task IndexedValidationStillRejectsLedgerTamperingAtCommit(string change)
    {
        await WithSchema(async cs =>
        {
            await Execute(cs, Seed);
            await Execute(cs, Migration());
            var error=await Assert.ThrowsAsync<PostgresException>(()=>Execute(cs, "BEGIN;"+change+"COMMIT;"));
            Assert.Equal(PostgresErrorCodes.CheckViolation,error.SqlState);
            Assert.Equal(1L,await Scalar(cs,"SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=900000131;"));
            Assert.Equal(-1L,await Scalar(cs,"SELECT delta FROM player_asset_ledger WHERE user_id=900000131;"));
        });
    }

    [Fact]
    public async Task BothLookupDirectionsUseIndexesWithTwentyThousandHistoricalKeys()
    {
        await WithSchema(async cs =>
        {
            await Execute(cs, Seed);
            await Execute(cs, Migration());
            // Synthetic cardinality only: production writes never bypass triggers.
            // The complete accounting graph above separately exercises the guards.
            await Execute(cs,"""
                BEGIN;
                SET LOCAL session_replication_role='replica';
                INSERT INTO equipment_enhancement_v2_orders
                SELECT (jsonb_populate_record(NULL::equipment_enhancement_v2_orders,to_jsonb(o)||
                    jsonb_build_object('enhancement_id',md5('history-'||g)::uuid,
                        'growth_asset_operation_key','equipment_enhance:'||md5('history-'||g)))).*
                FROM equipment_enhancement_v2_orders o CROSS JOIN generate_series(1,20000) g
                WHERE o.enhancement_id='13100000-0000-0000-0000-000000000001';
                INSERT INTO player_asset_ledger(user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
                SELECT 900000131,'asset_transaction:equipment_enhance:'||md5('history-'||g)||':0',
                    'equipment_enhancement',11001,2501,12001,-1,NOW() FROM generate_series(1,20000) g;
                COMMIT;
                ANALYZE equipment_enhancement_v2_orders;
                ANALYZE player_asset_ledger;
                """);
            foreach(var query in new[] {
                "SELECT enhancement_id FROM equipment_enhancement_v2_orders WHERE user_id=900000131 AND growth_asset_operation_key=equipment_enhancement_ledger_operation_key('asset_transaction:equipment_enhance:13100000000000000000000000000001:0')",
                "SELECT ledger_id FROM player_asset_ledger WHERE user_id=900000131 AND source_kind='equipment_enhancement' AND assortment_type=2501 AND equipment_enhancement_ledger_operation_key(source_key)='equipment_enhance:13100000000000000000000000000001'" })
            {
                await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
                await using var q=new NpgsqlCommand("EXPLAIN (ANALYZE,FORMAT JSON) "+query,c);
                var plan=(string)(await q.ExecuteScalarAsync())!;
                Assert.Contains("Index",plan);
                Assert.DoesNotContain("Seq Scan",plan);
                Assert.Contains("\"Actual Rows\": 1",plan);
            }
        });
    }

    private static async Task WithSchema(Func<string,Task> action)
    {
        var setupDb=PostgresTestEnvironment.RequireConnectionString();
        var schema="enhancement_index_"+Guid.NewGuid().ToString("N");
        await Execute(setupDb,$"CREATE SCHEMA {schema};");
        try {
            var cs=new NpgsqlConnectionStringBuilder(setupDb){SearchPath=schema}.ConnectionString;
            var config=new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>{{"ConnectionStrings:LostFlag",cs}}).Build();
            await PostgresTestEnvironment.ApplyMigrationsThroughAsync(config,199,CancellationToken.None);
            await action(cs);
        } finally { await Execute(setupDb,$"DROP SCHEMA {schema} CASCADE;"); }
    }
    private static string Migration()
    {
        var a=typeof(PostgresSchemaMigrator).Assembly;
        var name=Assert.Single(a.GetManifestResourceNames(),n=>n.EndsWith(".0200__equipment_enhancement_indexed_validation.sql",StringComparison.Ordinal));
        using var stream=a.GetManifestResourceStream(name)!;using var reader=new StreamReader(stream);return reader.ReadToEnd();
    }
    private static async Task Execute(string cs,string sql)
    {
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        await using var cmd=new NpgsqlCommand(sql,c){CommandTimeout=90};await cmd.ExecuteNonQueryAsync();
    }
    private static async Task<long> Scalar(string cs,string sql)
    {
        await using var c=new NpgsqlConnection(cs);await c.OpenAsync();
        await using var cmd=new NpgsqlCommand(sql,c);return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
    private const string Seed="""

                INSERT INTO players
                    (user_id, device_uuid, alias_id, user_name, crypto_key,
                     access_token, session_id, is_created)
                VALUES
                    (900000131, 'enhance-growth-valid-device',
                     'enhance-growth-valid-alias', 'Enhance Growth Valid',
                     'key', 'token', 'session', TRUE);

                INSERT INTO player_equipments
                    (auth_id, user_id, equipment_id, status, level, exp,
                     extended_count, got_at, updated_at)
                    OVERRIDING SYSTEM VALUE
                VALUES
                    (131001, 900000131, 11001, 0, 2, 40, 0,
                     '2026-09-30T00:00:00Z', '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_balances
                    (user_id, assortment_type, asset_id, amount, updated_at)
                VALUES
                    (900000131, 2501, 12001, 0, '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_transactions
                    (transaction_id, user_id, operation_key, request_fingerprint,
                     source_kind, source_id, before_assets_json, after_assets_json,
                     response_json, created_at)
                VALUES
                    ('13100000-0000-0000-0000-000000000001', 900000131,
                     'equipment_enhance:13100000000000000000000000000001',
                     'growth-migration-valid', 'equipment_enhancement', 11001,
                     '{"GrowthEquipments":[{"EquipmentId":12001,"Amount":1}]}',
                     '{"GrowthEquipments":[{"EquipmentId":12001,"Amount":0}]}',
                     '{}', '2026-09-30T00:00:00Z');

                INSERT INTO player_asset_ledger
                    (user_id, source_key, ticket_id, source_kind, source_id,
                     assortment_type, asset_id, delta, created_at)
                VALUES
                    (900000131,
                     'asset_transaction:equipment_enhance:13100000000000000000000000000001:0',
                     NULL, 'equipment_enhancement', 11001, 2501, 12001, -1,
                     '2026-09-30T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_orders
                    (enhancement_id, user_id, operation_id, request_fingerprint,
                     growth_asset_operation_key, rule_revision, catalog_revision,
                     base_auth_id, target_equipment_id, material_auth_ids_json,
                     material_count, growth_material_count,
                     before_level, before_exp, before_extended_count,
                     after_level, after_exp, after_extended_count,
                     level_cap, cap_exp, offered_exp, applied_exp, overflow_exp,
                     response_json, requested_at, replay_until, completed_at)
                VALUES
                    ('13100000-0000-0000-0000-000000000001', 900000131, NULL,
                     'growth-migration-valid',
                     'equipment_enhance:13100000000000000000000000000001',
                     'lostflag-equipment-enhance-master-57701-levels/v2',
                     'equipment-progression-57701/v1', 131001, 11001, '[]'::jsonb,
                     0, 1, 1, 0, 0, 2, 40, 0, 10, 888, 40, 40, 0, '{}',
                     '2026-09-30T00:00:00Z', '2026-09-30T00:00:15Z',
                     '2026-09-30T00:00:00Z');

                INSERT INTO equipment_enhancement_v2_order_growth_materials
                    (enhancement_id, user_id, material_index, assortment_type,
                     equipment_id, before_num, consumed_num, after_num, material_exp)
                VALUES
                    ('13100000-0000-0000-0000-000000000001', 900000131, 1,
                     2501, 12001, 1, 1, 0, 40);

        """;
}
