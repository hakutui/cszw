using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresSpecializedGameplayPieceTests
{
    [Fact]
    public async Task OverflowClearsPiecesAndCreditsOnlyWalletSpaceAcrossRetries()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        await SeedPieces(scope, session.Id);
        await SeedTotalWarPieces(scope, session.Id);
        var now = DateTimeOffset.UtcNow;
        await scope.ExecuteAsync("""
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,1101,0,999999949,NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;
            UPDATE player_totalwar_statuses SET another_point=99999979,total_another_point=99999979
                WHERE user_id=@user_id AND totalwar_id=5;
            """, session.Id);
        for (int i = 0; i < 2; i++)
        {
            var body = new JsonObject { ["raid_id"] = 17, ["auth_ids"] = new JsonArray(1300000011+i) };
            var sold = await Run(flow, session, "raid_dispose_raid_pieces", "cap"+i, now, body);
            Assert.Equal(i == 0 ? "950" : "1000", sold["sale_discarded"]!.ToString());
            Assert.Equal(sold.ToJsonString(), (await Run(flow, session, "raid_dispose_raid_pieces", "cap"+i, now, body)).ToJsonString());
        }
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=1001234567 WHERE user_id=@user_id AND assortment_type=1101;", session.Id);
        await Run(flow, session, "raid_dispose_raid_pieces", "over", now,
            new JsonObject { ["raid_id"] = 17, ["auth_ids"] = new JsonArray(1300000013) });
        Assert.Equal(1001234567, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101;",session.Id));
        Assert.Equal(3, await scope.ScalarAsync("SELECT count(*) FROM player_raid_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;",session.Id));
        Assert.Equal(50, await scope.ScalarAsync("SELECT SUM(delta) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-raid-piece';",session.Id));
        var preview = await Run(flow, session, "totalwar_bulk_dispose_preview", null, now, new JsonObject { ["totalwar_id"] = 5 });
        Assert.Equal("20", preview["reward"]!.ToString());
        // A separate credit after the preview leaves no space. The frozen pieces still clear.
        await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET another_point=99999999,total_another_point=99999999 WHERE user_id=@user_id;",session.Id);
        var confirmation = new JsonObject { ["totalwar_id"] = 5, ["preview_token"] = preview["preview_token"]!.DeepClone() };
        var complete = await Run(flow, session, "totalwar_bulk_dispose", null, now, confirmation);
        Assert.Equal("0", complete["reward"]!.ToString());
        Assert.Equal("1440", complete["sale_discarded"]!.ToString());
        Assert.Equal(5, await scope.ScalarAsync("SELECT count(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;",session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT count(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-totalwar-piece';",session.Id));
        Assert.Equal(99999999, await scope.ScalarAsync("SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;",session.Id));
    }

    [Fact]
    public async Task PieceOwnershipProtectionEditsAndReplaySurviveRestart()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        var now = DateTimeOffset.UtcNow;
        JsonObject saved;
        using (var factory = scope.Factory(SelectEvents))
        {
            using var client = factory.CreateClient();
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            await SeedPieces(scope, session.Id);
            var initialCoin = await scope.ScalarAsync("""
                SELECT COALESCE(SUM(amount),0) FROM player_asset_balances
                WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;
                """, session.Id);
            now = DateTimeOffset.UtcNow;
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            saved = await Run(flow, session, "raid_edit_kaleidoscope", "edit", now,
                new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray(1300000011, 1300000012) });
            Assert.Equal("20", saved["user_raid_kaleidoscope"]!["cost"]!.GetValue<string>());
            Assert.Equal("1", saved["user_raid_pieces"]!.AsArray()[0]!["is_in_kaleidoscope"]!.GetValue<string>());
            Assert.Equal("1", saved["user_raid_pieces"]!.AsArray()[0]!["status"]!.GetValue<string>());
            Assert.Equal("3", saved["user_raid_pieces"]!.AsArray()[0]!["assessment_score"]!.GetValue<string>());
            Assert.Equal(2, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
            var protectedError = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
                "raid_dispose_raid_pieces", "protected", now,
                new JsonObject { ["raid_id"] = 17, ["auth_ids"] = new JsonArray(1300000011) }));
            Assert.Equal("specialized_piece_protected", protectedError.Code);
            var foreignError = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
                "raid_lock_raid_pieces", "foreign", now,
                new JsonObject { ["raid_id"] = 17, ["lock_auth_ids"] = new JsonArray(1300000014),
                    ["unlock_auth_ids"] = new JsonArray() }));
            Assert.Equal("specialized_piece_not_owned", foreignError.Code);
            await Run(flow, session, "raid_lock_raid_pieces", "lock", now,
                new JsonObject { ["raid_id"] = 17, ["lock_auth_ids"] = new JsonArray(1300000013),
                    ["unlock_auth_ids"] = new JsonArray() });
            await Run(flow, session, "raid_lock_raid_pieces", "unlock", now,
                new JsonObject { ["raid_id"] = 17, ["lock_auth_ids"] = new JsonArray(),
                    ["unlock_auth_ids"] = new JsonArray(1300000013) });
            var disposeBody = new JsonObject { ["raid_id"] = 17, ["auth_ids"] = new JsonArray(1300000013) };
            var disposed = await Run(flow, session, "raid_dispose_raid_pieces", "dispose", now, disposeBody);
            var tombstone = Assert.Single(disposed["user_raid_pieces"]!.AsArray());
            Assert.Equal("1300000013", tombstone!["auth_id"]!.GetValue<string>());
            Assert.Equal("0", tombstone["status"]!.GetValue<string>());
            Assert.Equal(disposed.ToJsonString(), (await Run(flow, session,
                "raid_dispose_raid_pieces", "dispose", now, disposeBody)).ToJsonString());
            Assert.Equal(1000, await scope.ScalarAsync("""
                SELECT delta FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=1101
                    AND source_kind='specialized-raid-piece';
                """, session.Id));
            Assert.Equal(1, await scope.ScalarAsync("""
                SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id
                    AND source_kind='specialized-raid-piece';
                """, session.Id));
            Assert.Equal(initialCoin + 1000, await scope.ScalarAsync("""
                SELECT amount FROM player_asset_balances
                WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;
                """, session.Id));
        }
        using (var restarted = scope.Factory(SelectEvents))
        {
            var flow = restarted.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var replay = await Run(flow, session, "raid_edit_kaleidoscope", "edit", now.AddMinutes(1),
                new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray(1300000011, 1300000012) });
            Assert.Equal(saved.ToJsonString(), replay.ToJsonString());
            Assert.Equal(1, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;", session.Id));
        }
    }

    [Fact]
    public async Task CapacityAndRunningBattleFailuresLeavePiecesAndOperationClaimsUntouched()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedPieces(scope, session.Id);
        await scope.ExecuteAsync("UPDATE player_raid_pieces SET cost=31 WHERE user_id=@user_id AND auth_id=1300000011;", session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var body = new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray(1300000011) };
        var capacity = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
            "raid_edit_kaleidoscope", "capacity", DateTimeOffset.UtcNow, body));
        Assert.Equal("kaleidoscope_cost_exceeded", capacity.Code);
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,
                max_phase_no,remaining_boss_hp,revision,started_at,updated_at)
            VALUES('71000000-0000-0000-0000-000000000001',@user_id,17,1,1,1,1,100,'test',NOW(),NOW());
            """, session.Id);
        var running = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
            "raid_edit_kaleidoscope", "running", DateTimeOffset.UtcNow, body));
        Assert.Equal("specialized_battle_running", running.Code);
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", session.Id));
    }

    [Fact]
    public async Task RaidBoardStartsAtThirtyAndRecalculatesPurpleCapacityFromSelectedPieces()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var empty = await flow.ExecuteAsync(session.StoreSession, "raid_top", new JsonObject(), null,
            DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.Equal("30", empty["user_raid_kaleidoscope"]!["max_cost"]!.GetValue<string>());
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT 1300000100+n,@user_id,17,105,4,6,100106,720,1440,NOW(),NOW()
            FROM generate_series(1,8) n;
            INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT 1300000200+n,@user_id,17,100+n,4,6,100106,720,1440,NOW(),NOW()
            FROM generate_series(1,4) n;
            """, session.Id);
        var ids = new JsonArray(Enumerable.Range(1, 8).Select(n => (JsonNode)JsonValue.Create(1300000100+n)!).ToArray());
        var equipped = await Run(flow, session, "raid_edit_kaleidoscope", "purple", DateTimeOffset.UtcNow,
            new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = ids });
        Assert.Equal("50", equipped["user_raid_kaleidoscope"]!["max_cost"]!.GetValue<string>());
        Assert.Equal("48", equipped["user_raid_kaleidoscope"]!["cost"]!.GetValue<string>());
        var reduced = await Run(flow, session, "raid_edit_kaleidoscope", "remove-purple", DateTimeOffset.UtcNow,
            new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray(ids.Take(7).Select(n => n!.DeepClone()).ToArray()) });
        Assert.Equal("42", reduced["user_raid_kaleidoscope"]!["max_cost"]!.GetValue<string>());
        Assert.Equal("42", reduced["user_raid_kaleidoscope"]!["cost"]!.GetValue<string>());
        var mixed = new JsonArray(1300000101, 1300000102, 1300000201, 1300000202, 1300000203, 1300000204);
        var overCapacity = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
            "raid_edit_kaleidoscope", "mixed-over-capacity", DateTimeOffset.UtcNow,
            new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = mixed }));
        Assert.Equal("kaleidoscope_cost_exceeded", overCapacity.Code);
        Assert.Equal(7, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
        var cleared = await Run(flow, session, "raid_edit_kaleidoscope", "clear-board", DateTimeOffset.UtcNow,
            new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray() });
        Assert.Equal("30", cleared["user_raid_kaleidoscope"]!["max_cost"]!.GetValue<string>());
        Assert.Equal("0", cleared["user_raid_kaleidoscope"]!["cost"]!.GetValue<string>());
    }

    [Fact]
    public async Task TotalWarNativeLockDisposalAndRewardReplaySurviveRestart()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        var now = DateTimeOffset.UtcNow;
        JsonObject disposed;
        var disposeBody = new JsonObject { ["totalwar_id"] = 5,
            ["auth_ids"] = new JsonArray(1400000011, 1400000012, 1400000013, 1400000014, 1400000015) };
        using (var factory = scope.Factory(SelectEvents))
        {
            using var client = factory.CreateClient();
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            await SeedTotalWarPieces(scope, session.Id);
            now = DateTimeOffset.UtcNow;
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var locked = await Run(flow, session, "totalwar_lock_totalwar_pieces", "tw-lock", now,
                new JsonObject { ["totalwar_id"] = 5, ["lock_auth_ids"] = new JsonArray(1400000011),
                    ["unlock_auth_ids"] = new JsonArray() });
            Assert.False(locked.ContainsKey("user_totalwar_pieces"));
            Assert.False(locked.ContainsKey("user_totalwar_piece"));
            var lockRow = Assert.Single(locked["updated_user_data"]!["user_totalwar_pieces"]!.AsArray())!;
            Assert.Equal("1", lockRow["status"]!.GetValue<string>());
            Assert.Equal("1", lockRow["is_locked"]!.GetValue<string>());
            Assert.Equal(1, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_locked;", session.Id));
            var unlocked = await Run(flow, session, "totalwar_lock_totalwar_pieces", "tw-unlock", now,
                new JsonObject { ["totalwar_id"] = 5, ["lock_auth_ids"] = new JsonArray(),
                    ["unlock_auth_ids"] = new JsonArray(1400000011) });
            Assert.Equal("0", Assert.Single(unlocked["updated_user_data"]!["user_totalwar_pieces"]!.AsArray())!
                ["is_locked"]!.GetValue<string>());
            disposed = await Run(flow, session, "totalwar_dispose_totalwar_pieces", "tw-dispose", now, disposeBody);
            Assert.False(disposed.ContainsKey("user_totalwar_piece"));
            Assert.False(disposed.ContainsKey("user_totalwar_pieces"));
            var updated = disposed["updated_user_data"]!.AsObject();
            Assert.Equal(5, updated["user_totalwar_pieces"]!.AsArray().Count);
            Assert.All(updated["user_totalwar_pieces"]!.AsArray(), row =>
                Assert.Equal("0", row!["status"]!.GetValue<string>()));
            Assert.Equal("11", updated["user_totalwar_status"]!["totalwar_point"]!.GetValue<string>());
            Assert.Equal("21", updated["user_totalwar_status"]!["total_totalwar_point"]!.GetValue<string>());
            Assert.Equal("1517", updated["user_totalwar_status"]!["another_point"]!.GetValue<string>());
            Assert.Equal("1528", updated["user_totalwar_status"]!["total_another_point"]!.GetValue<string>());
            Assert.Equal(5, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL AND status=0;", session.Id));
            Assert.True(JsonNode.DeepEquals(disposed, await Run(flow, session,
                "totalwar_dispose_totalwar_pieces", "tw-dispose", now, disposeBody)));
            var duplicate = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
                "totalwar_dispose_totalwar_pieces", "tw-dispose-again", now, disposeBody));
            Assert.Equal("specialized_piece_not_owned", duplicate.Code);
        }
        using (var factory = scope.Factory(SelectEvents))
        {
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            Assert.True(JsonNode.DeepEquals(disposed, await Run(flow, session,
                "totalwar_dispose_totalwar_pieces", "tw-dispose", now.AddMinutes(1), disposeBody)));
            Assert.Equal(11, await scope.ScalarAsync(
                "SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(1517, await scope.ScalarAsync(
                "SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(1, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-totalwar-piece' AND assortment_type=1033 AND asset_id=0 AND delta=1440;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=11001;", session.Id));
        }
    }

    [Fact]
    public async Task TotalWarInvalidDisposalBatchesRollbackPiecesPointsLedgerAndClaims()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedTotalWarPieces(scope, session.Id);
        await scope.ExecuteAsync("""
            UPDATE player_totalwar_pieces SET is_locked=TRUE WHERE user_id=@user_id AND auth_id=1400000012;
            UPDATE player_totalwar_pieces SET is_in_kaleidoscope=TRUE WHERE user_id=@user_id AND auth_id=1400000013;
            """, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        foreach (var (auth, code) in new[] { (1400000016, "specialized_piece_not_owned"),
                     (1400000012, "specialized_piece_protected"), (1400000013, "specialized_piece_protected") })
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
                "totalwar_dispose_totalwar_pieces", "tw-invalid-" + auth, DateTimeOffset.UtcNow,
                new JsonObject { ["totalwar_id"] = 5, ["auth_ids"] = new JsonArray(1400000011, auth) }));
            Assert.Equal(code, error.Code);
            Assert.Equal(0, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;", session.Id));
            Assert.Equal(11, await scope.ScalarAsync(
                "SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", session.Id));
        }
        var foreignLock = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
            "totalwar_lock_totalwar_pieces", "tw-foreign-lock", DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5, ["lock_auth_ids"] = new JsonArray(1400000011, 1400000016),
                ["unlock_auth_ids"] = new JsonArray() }));
        Assert.Equal("specialized_piece_not_owned", foreignLock.Code);
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND auth_id=1400000011 AND is_locked;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", session.Id));
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,started_at,updated_at)
            VALUES('73000000-0000-0000-0000-000000000001',@user_id,5,1,1,1,NOW(),NOW());
            """, session.Id);
        var running = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
            "totalwar_dispose_totalwar_pieces", "tw-running", DateTimeOffset.UtcNow,
            new JsonObject { ["totalwar_id"] = 5, ["auth_ids"] = new JsonArray(1400000011) }));
        Assert.Equal("specialized_battle_running", running.Code);
        Assert.Equal(0, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;", session.Id));
        Assert.Equal(11, await scope.ScalarAsync(
            "SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RaidRankingsUsePersistedVictoriesAndHistoricalDecks(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,
                max_phase_no,remaining_boss_hp,revision,result_json,started_at,updated_at,completed_at,outcome)
            VALUES('72000000-0000-0000-0000-000000000001',@user_id,17,10,1,1,1,0,'test',
                '{"ranking_decks":[{"deck_id":"1","strength":"100","effective_boosted_strength":"100","positions":[{"pos":"1",
                    "unit_id":"101","unit_level":"2","unit_rank":"1","unit_promotion_level":"0","equipments":[
                        {"pos":"1","equipment_id":"501","level":"42","extended_count":"3"},
                        {"pos":"2","equipment_id":"502","level":"1","extended_count":"0",
                            "equipment_level":"57","equipment_extended_count":"4"}]}]}]}'::jsonb,
                NOW()-INTERVAL '2 minutes',NOW(),NOW(),'finished');
            """, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        async Task<JsonObject> Ranking(string route)
        {
            var response = await protocol.PostEncryptedAsync($"{prefix}/raid/{route}", session.Key,
                RankBody(), session.UserId, session.Token, session.SessionId);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            return protocol.DecryptResponseBody(response, session.Key);
        }
        var list = await Ranking("max_level_ranking_list");
        Assert.Equal("1", list["max_level_ranking"]!["record_num"]!.GetValue<string>());
        Assert.Equal("10", list["max_level_ranking"]!["records"]!.AsArray()[0]!["max_level"]!.GetValue<string>());
        Assert.Equal(session.UserId, list["ranking_user_infos"]!.AsArray()[0]!["user_id"]!.GetValue<string>());
        var detail = await Ranking("max_level_ranking_detail");
        var position = detail["max_level_ranking"]!["records"]!.AsArray()[0]!["deck_infos"]!.AsArray()[0]!["positions"]!.AsArray()[0]!;
        Assert.Equal("2", position["unit_level"]!.GetValue<string>());
        var ownMercenary = Assert.IsType<JsonObject>(position["mercenary"]);
        Assert.Null(ownMercenary["mercenary_info"]);
        Assert.Null(ownMercenary["original_mercenary_info"]);
        var equipments = position["equipments"]!.AsArray();
        Assert.Equal(2, equipments.Count);
        Assert.Equal("501", equipments[0]!["equipment_id"]!.GetValue<string>());
        Assert.Equal("42", equipments[0]!["equipment_level"]!.GetValue<string>());
        Assert.Equal("3", equipments[0]!["equipment_extended_count"]!.GetValue<string>());
        Assert.Equal("502", equipments[1]!["equipment_id"]!.GetValue<string>());
        Assert.Equal("57", equipments[1]!["equipment_level"]!.GetValue<string>());
        Assert.Equal("4", equipments[1]!["equipment_extended_count"]!.GetValue<string>());
        Assert.All(equipments.OfType<JsonObject>(), equipment =>
        {
            Assert.False(equipment.ContainsKey("level"));
            Assert.False(equipment.ContainsKey("extended_count"));
        });
        Assert.Equal(1L, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id
                AND result_json#>>'{ranking_decks,0,positions,0,equipments,0,level}'='42'
                AND result_json#>>'{ranking_decks,0,positions,0,equipments,0,extended_count}'='3'
                AND NOT (result_json#>'{ranking_decks,0,positions,0,equipments,0}' ? 'equipment_level')
                AND NOT (result_json#>'{ranking_decks,0,positions,0,equipments,0}' ? 'equipment_extended_count')
                AND NOT (result_json#>'{ranking_decks,0,positions,0}' ? 'mercenary')
                AND result_json#>>'{ranking_decks,0,positions,0,equipments,1,level}'='1'
                AND result_json#>>'{ranking_decks,0,positions,0,equipments,1,extended_count}'='0'
                AND result_json#>>'{ranking_decks,0,positions,0,equipments,1,equipment_level}'='57'
                AND result_json#>>'{ranking_decks,0,positions,0,equipments,1,equipment_extended_count}'='4';
            """, session.Id));
        var wins = await Ranking("win_count_ranking_list");
        Assert.Equal("1", wins["win_count_ranking"]!["records"]!.AsArray()[0]!["win_count"]!.GetValue<string>());
        var winDetail = await Ranking("win_count_ranking_detail");
        Assert.Equal(session.UserId, Assert.Single(winDetail["ranking_user_infos"]!.AsArray())!["user_id"]!.GetValue<string>());
        Assert.False(winDetail.ContainsKey("win_count_ranking"));
        await scope.ExecuteAsync("UPDATE player_raid_boss_battles SET result_json='{}'::jsonb WHERE user_id=@user_id;", session.Id);
        var missing = await Assert.ThrowsAsync<ProtocolException>(() => Run(flow, session,
            "raid_max_level_ranking_detail", null, DateTimeOffset.UtcNow, RankBody()));
        Assert.Equal("raid_ranking_detail_not_recovered", missing.Code);
    }

    private static JsonObject RankBody() => new() { ["raid_id"] = 17, ["rank_top"] = 1, ["rank_bottom"] = 100 };

    private static Task<JsonObject> Run(SpecializedGameplayFlowService flow, SupportTestSession session,
        string route, string? operation, DateTimeOffset now, JsonObject body) =>
        flow.ExecuteAsync(session.StoreSession, route, body, operation, now, CancellationToken.None);

    private static void SelectEvents(IWebHostBuilder builder)
    {
        builder.UseSetting("GameplayPublication:RaidId", "17");
        builder.UseSetting("GameplayPublication:TotalWarId", "5");
    }

    private static Task SeedPieces(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        INSERT INTO player_raid_kaleidoscopes(user_id,raid_id,max_cost,created_at,updated_at)
        VALUES(@user_id,17,60,NOW(),NOW());
        INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
            raid_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
        VALUES(1300000011,@user_id,17,1,3,10,1,1,10,5,NOW(),NOW()),
            (1300000012,@user_id,17,1,3,10,1,1,20,5,NOW(),NOW()),
            (1300000013,@user_id,17,1,3,10,1,1,30,5,NOW(),NOW()),
            (1300000014,@user_id,16,1,3,10,1,1,30,5,NOW(),NOW());
        """, user);

    private static Task SeedTotalWarPieces(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
            another_point,total_another_point,created_at,updated_at)
        VALUES(@user_id,5,11,21,77,88,NOW(),NOW());
        INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
            totalwar_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
        VALUES(1400000011,@user_id,5,1,2,10,1,1,10,2,NOW(),NOW()),
            (1400000012,@user_id,5,1,3,10,1,1,10,3,NOW(),NOW()),
            (1400000013,@user_id,5,1,4,10,1,1,10,4,NOW(),NOW()),
            (1400000014,@user_id,5,1,5,10,1,1,10,5,NOW(),NOW()),
            (1400000015,@user_id,5,1,1,10,1,1,10,1,NOW(),NOW()),
            (1400000016,@user_id,4,1,3,10,1,1,10,3,NOW(),NOW());
        """, user);
}
