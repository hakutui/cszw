using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresKaleidoscopeAssessmentTests
{
    [Theory]
    [InlineData("/api", 59)]
    [InlineData("/api0000", 59)]
    [InlineData("/api", 61)]
    [InlineData("/api0000", 61)]
    public async Task RejectedTotalWarSavePreservesRunningBattlePendingResultAndExistingBoard(string prefix, int ageMinutes)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => builder.UseSetting("GameplayPublication:TotalWarId", "1"));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var piece = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>().CreatePiece(102024, _ => 0);
        await scope.ExecuteAsync($"""
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            VALUES(1400030001,@user_id,1,{piece.ElementId},{piece.Rarity},{piece.Cost},
                {piece.EffectId},{piece.EffectSize},{piece.EffectValue},NOW(),NOW());
            """, session.Id);
        var saved = await Post(new JsonArray(1400030001));
        Assert.Null(saved.Envelope["error"]);
        await scope.ExecuteAsync($"""
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                started_at,updated_at,completed_at,outcome,score_12_1,result_json)
            VALUES('76000000-0000-0000-0000-000000000001',@user_id,1,1,1,1,
                NOW()-INTERVAL '2 hours',NOW(),NOW(),'finished',17,
                jsonb_build_object('reward_committed',false,'boost_drop_box_num',3,
                    'in_battle_detail',jsonb_build_object('remaining_time_limit',30,'mvp_unit_id',101),
                    'stage_deck',jsonb_build_object('deck_id','1','positions',jsonb_build_array())));
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,
                started_at,updated_at)
            VALUES('76000000-0000-0000-0000-000000000002',@user_id,5,1,2,1,
                NOW()-INTERVAL '{ageMinutes} minutes',NOW());
            """, session.Id);
        var before = await ReadState();
        var pending = JsonNode.Parse(before)!["battles"]!.AsArray()
            .Single(b => b!["battle_id"]!.GetValue<string>() == "76000000-0000-0000-0000-000000000001")!;
        Assert.Equal("finished", pending["outcome"]!.GetValue<string>());
        Assert.False(pending["result_json"]!["reward_committed"]!.GetValue<bool>());
        Assert.Equal(17, pending["score_12_1"]!.GetValue<decimal>());
        Assert.Equal(3, pending["result_json"]!["boost_drop_box_num"]!.GetValue<int>());
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var rejected = await Post(new JsonArray());
            Assert.Equal(System.Net.HttpStatusCode.OK, rejected.StatusCode);
            var error = rejected.Envelope["error"]!;
            Assert.Equal("4200", error["code"]!.ToString());
            Assert.Equal("specialized_battle_running", error["reason"]!.ToString());
            Assert.Equal("50", Assert.Single(error["btns"]!.AsArray())!["type"]!.ToString());
            Assert.Equal(before, await ReadState());
        }

        Task<ProtocolHttpResponse> Post(JsonArray ids) => protocol.PostEncryptedAsync(
            prefix + "/totalwar/edit_kaleidoscope", session.Key,
            new JsonObject { ["totalwar_id"] = 1, ["piece_auth_ids"] = ids },
            session.UserId, session.Token, session.SessionId);

        async Task<string> ReadState()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT jsonb_build_object(
                    'battles',(SELECT jsonb_agg(to_jsonb(b) ORDER BY battle_id) FROM player_totalwar_battles b WHERE user_id=@user),
                    'pieces',(SELECT jsonb_agg(to_jsonb(p) ORDER BY auth_id) FROM player_totalwar_pieces p WHERE user_id=@user),
                    'board',(SELECT jsonb_agg(to_jsonb(k) ORDER BY totalwar_id) FROM player_totalwar_kaleidoscopes k WHERE user_id=@user),
                    'status',(SELECT jsonb_agg(to_jsonb(s) ORDER BY totalwar_id) FROM player_totalwar_statuses s WHERE user_id=@user),
                    'balances',(SELECT jsonb_agg(to_jsonb(a) ORDER BY assortment_type,asset_id) FROM player_asset_balances a WHERE user_id=@user),
                    'stamina',(SELECT jsonb_agg(to_jsonb(s)) FROM player_battle_stamina s WHERE user_id=@user),
                    'ledger',(SELECT jsonb_agg(to_jsonb(l) ORDER BY ledger_id) FROM player_asset_ledger l WHERE user_id=@user),
                    'operations',(SELECT jsonb_agg(to_jsonb(o) ORDER BY route,operation_id) FROM player_operations o WHERE user_id=@user)
                )::text;
                """, connection);
            command.Parameters.AddWithValue("user", session.Id);
            return (string)(await command.ExecuteScalarAsync())!;
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarNativePieceCapacityEffectAllowsThirtyOneAndRemainsOnReload(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => builder.UseSetting("GameplayPublication:TotalWarId", "1"));
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var capacity = catalog.CreatePiece(101054, _ => 1);
        var filler = catalog.CreatePiece(102024, _ => 0);
        Assert.Equal(210014, capacity.EffectId);
        Assert.Equal(1, capacity.Cost);
        Assert.Equal(1, capacity.EffectValue);
        await scope.ExecuteAsync($"""
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            VALUES(1400020001,@user_id,1,{capacity.ElementId},{capacity.Rarity},{capacity.Cost},
                {capacity.EffectId},{capacity.EffectSize},{capacity.EffectValue},NOW(),NOW());
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT 1400020000+n,@user_id,1,{filler.ElementId},{filler.Rarity},{filler.Cost},
                {filler.EffectId},{filler.EffectSize},{filler.EffectValue},NOW(),NOW()
            FROM generate_series(2,32) n;
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT 1400020000+n,@user_id,1,{capacity.ElementId},{capacity.Rarity},{capacity.Cost},
                {capacity.EffectId},{capacity.EffectSize},{capacity.EffectValue},NOW(),NOW()
            FROM generate_series(33,34) n;
            """, session.Id);
        var body = new JsonObject { ["totalwar_id"] = 1,
            ["piece_auth_ids"] = new JsonArray(Enumerable.Range(1400020001, 31)
                .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()) };
        var saved = await protocol.PostEncryptedAsync(prefix + "/totalwar/edit_kaleidoscope", session.Key,
            body, session.UserId, session.Token, session.SessionId);
        Assert.True(saved.Envelope["error"] is null, saved.Envelope["error"]?.ToJsonString());
        var board = protocol.DecryptResponseBody(saved, session.Key);
        Assert.Equal("31", board["cost"]!.ToString());
        Assert.Equal("31", board["max_cost"]!.ToString());
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var top = await RunAsync(flow, session, "totalwar_top", null, new JsonObject { ["totalwar_id"] = 1 });
        Assert.Equal("31", top["user_totalwar_kaleidoscope"]!["max_cost"]!.ToString());
        var repeated = await protocol.PostEncryptedAsync(prefix + "/totalwar/edit_kaleidoscope", session.Key,
            body, session.UserId, session.Token, session.SessionId);
        Assert.Null(repeated.Envelope["error"]);
        Assert.True(JsonNode.DeepEquals(board, protocol.DecryptResponseBody(repeated, session.Key)));
        var overCapacity = await Assert.ThrowsAsync<ProtocolException>(() => RunAsync(flow, session,
            "totalwar_edit_kaleidoscope", "without-capacity-piece", new JsonObject { ["totalwar_id"] = 1,
                ["piece_auth_ids"] = new JsonArray(Enumerable.Range(1400020002, 31)
                    .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()) }));
        Assert.Equal("kaleidoscope_cost_exceeded", overCapacity.Code);
        Assert.Equal(31, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
        var linked = await RunAsync(flow, session, "totalwar_edit_kaleidoscope", "capacity-piece-and-link",
            new JsonObject { ["totalwar_id"] = 1, ["piece_auth_ids"] = new JsonArray(
                Enumerable.Range(1400020001, 29).Concat(new[] { 1400020033, 1400020034 })
                    .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray()) });
        // Native slot-1 capacity link replaces the three individual +1 effects.
        Assert.Equal("38", linked["max_cost"]!.ToString());
        Assert.Equal("31", linked["cost"]!.ToString());
        var cleared = await RunAsync(flow, session, "totalwar_edit_kaleidoscope", "clear-capacity-piece",
            new JsonObject { ["totalwar_id"] = 1, ["piece_auth_ids"] = new JsonArray() });
        Assert.Equal("30", cleared["max_cost"]!.ToString());
        Assert.Equal("0", cleared["cost"]!.ToString());
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarNativeSaveThenFullInventoryLockSupportsMoreThanOneThousandPieces(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,is_locked,got_at,updated_at)
            SELECT 1400010000+n,@user_id,5,101,1,1,110001,1,1,n=2,NOW(),NOW()
            FROM generate_series(1,1002) n;
            """, session.Id);
        var edit = await protocol.PostEncryptedAsync(prefix + "/totalwar/edit_kaleidoscope", session.Key,
            new JsonObject { ["totalwar_id"] = 5, ["piece_auth_ids"] = new JsonArray(1400010001) },
            session.UserId, session.Token, session.SessionId);
        Assert.Null(edit.Envelope["error"]);
        Assert.Equal("1", protocol.DecryptResponseBody(edit, session.Key)["cost"]!.ToString());

        // Native LockRaidPieces sends the complete locked/unlocked partition after saving.
        var body = new JsonObject
        {
            ["totalwar_id"] = 5, ["lock_auth_ids"] = new JsonArray(1400010001),
            ["unlock_auth_ids"] = new JsonArray(Enumerable.Range(1400010002, 1001)
                .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
        };
        var locked = await protocol.PostEncryptedAsync(prefix + "/totalwar/lock_totalwar_pieces", session.Key,
            body, session.UserId, session.Token, session.SessionId);
        Assert.Equal(System.Net.HttpStatusCode.OK, locked.StatusCode);
        Assert.Null(locked.Envelope["error"]);
        Assert.Equal(1002, protocol.DecryptResponseBody(locked, session.Key)
            ["updated_user_data"]!["user_totalwar_pieces"]!.AsArray().Count);
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_locked;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync(
            "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND auth_id=1400010001 AND is_locked AND is_in_kaleidoscope;", session.Id));
        var replay = await protocol.PostEncryptedAsync(prefix + "/totalwar/lock_totalwar_pieces", session.Key,
            body, session.UserId, session.Token, session.SessionId);
        Assert.Null(replay.Envelope["error"]);
        Assert.True(JsonNode.DeepEquals(protocol.DecryptResponseBody(locked, session.Key),
            protocol.DecryptResponseBody(replay, session.Key)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarNativeDecorationPreloadSaveClearAndReloginKeepCapacityAndEffects(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject saved;
        using (var factory = scope.Factory(SelectEvents))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            var preload = await protocol.PostEncryptedAsync($"{prefix}/user/preload", session.Key,
                new JsonObject(), session.UserId, session.Token, session.SessionId);
            Assert.Equal(System.Net.HttpStatusCode.OK, preload.StatusCode);
            var settings = protocol.DecryptResponseBody(preload, session.Key)["game_settings"]!.AsArray();
            var capacity = Assert.Single(settings, row => row!["key_category"]!.ToString() == "raid_kaleidoscope_max_cost"
                && row["key_id"]!.ToString() == "0");
            Assert.Equal("30", capacity!["value"]!.ToString());
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var empty = await RunAsync(flow, session, "totalwar_top", null, new JsonObject { ["totalwar_id"] = 5 });
            Assert.Equal("30", empty["user_totalwar_kaleidoscope"]!["max_cost"]!.ToString());
            await SeedBoardAsync(scope, session.Id, "totalwar");
            var body = new JsonObject
            {
                ["totalwar_id"] = 5,
                ["piece_auth_ids"] = new JsonArray(Enumerable.Range(1400000801, 8)
                    .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
            };
            var response = await protocol.PostEncryptedAsync($"{prefix}/totalwar/edit_kaleidoscope", session.Key,
                body, session.UserId, session.Token, session.SessionId);
            Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
            saved = protocol.DecryptResponseBody(response, session.Key);
            // The protocol envelope appends common event navigation data.
            saved.Remove("opened_event_ids");
            var cacheUpdate = Assert.IsType<JsonObject>(saved["updated_user_data"]);
            Assert.Equal("8", cacheUpdate["user_totalwar_kaleidoscope"]!["cost"]!.ToString());
            Assert.Equal(8, cacheUpdate["user_totalwar_pieces"]!.AsArray().Count);
            saved.Remove("updated_user_data");
            Assert.Equal("30", saved["max_cost"]!.ToString());
            Assert.Equal("8", saved["cost"]!.ToString());
            Assert.Equal("8", Assert.Single(saved["piece_effects"]!.AsArray())!["effect_value"]!.ToString());
            Assert.NotEmpty(saved["combination_effects"]!.AsArray());
            Assert.Equal(8, await scope.ScalarAsync(
                "SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND is_in_kaleidoscope;", session.Id));
            var top = await RunAsync(flow, session, "totalwar_top", null, new JsonObject { ["totalwar_id"] = 5 });
            Assert.True(JsonNode.DeepEquals(saved, top["user_totalwar_kaleidoscope"]));
        }
        using (var factory = scope.Factory(SelectEvents))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var top = await RunAsync(flow, session, "totalwar_top", null, new JsonObject { ["totalwar_id"] = 5 });
            Assert.True(JsonNode.DeepEquals(saved, top["user_totalwar_kaleidoscope"]));
            var cleared = await RunAsync(flow, session, "totalwar_edit_kaleidoscope", "clear-native-board",
                new JsonObject { ["totalwar_id"] = 5, ["piece_auth_ids"] = new JsonArray() });
            Assert.Equal("30", cleared["max_cost"]!.ToString());
            Assert.Equal("0", cleared["cost"]!.ToString());
            Assert.Empty(cleared["piece_effects"]!.AsArray());
            Assert.Empty(cleared["combination_effects"]!.AsArray());
        }
    }

    [Fact]
    public async Task TotalWarCapacityLinkPermitsThirtyOneAndShrinksAfterRemovingLink()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(factory.CreateClient()), "/api");
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
            SELECT 1400001000+n,@user_id,5,105,4,2,1,1,1,4,NOW(),NOW() FROM generate_series(1,15) n;
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
            VALUES(1400001016,@user_id,5,101,4,1,1,1,1,4,NOW(),NOW());
            """,session.Id);
        var flow=factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var body=new JsonObject { ["totalwar_id"]=5,["piece_auth_ids"]=new JsonArray(Enumerable.Range(1400001001,16).Select(i=>(JsonNode)JsonValue.Create(i)!).ToArray()) };
        var board=await RunAsync(flow,session,"totalwar_edit_kaleidoscope","capacity-link",body);
        Assert.Equal("31",board["cost"]!.ToString());
        Assert.Equal("50",board["max_cost"]!.ToString());
        body["piece_auth_ids"]=new JsonArray(1400001016);
        board=await RunAsync(flow,session,"totalwar_edit_kaleidoscope","remove-capacity-link",body);
        Assert.Equal("30",board["max_cost"]!.ToString());
        Assert.Equal("1",board["cost"]!.ToString());
    }

    [Fact]
    public async Task RaidAssessmentUsesNativeScoreAndCurrencyExactlyOnceAndReplaysAcrossRestart()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject saved;
        int score;
        using (var factory = scope.Factory(SelectEvents))
        {
            using var client = factory.CreateClient();
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            await SeedBoardAsync(scope, session.Id, "raid");
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            score = await DecorateAsync(flow, session, "raid");
            Assert.True(score > 32);
            await scope.ExecuteAsync("""
                UPDATE player_raid_statuses SET raid_point=17,total_raid_point=27 WHERE user_id=@user_id;
                INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
                    raid_piece_effect_id,is_locked,got_at,updated_at)
                VALUES(1300000911,@user_id,16,101,1,3,100101,TRUE,NOW(),NOW());
                """, session.Id);
            saved = await AssessAsync(flow, session, "raid", "raid-assess");
            Assert.Equal(new[] { "user_raid_status" }, saved.Select(row => row.Key).ToArray());
            var status = saved["user_raid_status"]!;
            Assert.Equal("50", status["status"]!.GetValue<string>());
            Assert.Equal((17 + score).ToString(CultureInfo.InvariantCulture), status["raid_point"]!.GetValue<string>());
            Assert.Equal((27 + score).ToString(CultureInfo.InvariantCulture), status["total_raid_point"]!.GetValue<string>());
            Assert.Equal(score, await scope.ScalarAsync("""
                SELECT delta FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=7001
                    AND source_kind='specialized-kaleidoscope';
                """, session.Id));
            Assert.Equal(8, await scope.ScalarAsync("""
                SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17
                    AND auth_id BETWEEN 1300000801 AND 1300000808 AND disposed_at IS NOT NULL AND status=0;
                """, session.Id));
            Assert.Equal(1, await scope.ScalarAsync("""
                SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=16
                    AND disposed_at IS NULL AND is_locked;
                """, session.Id));
            var second = await Assert.ThrowsAsync<ProtocolException>(() => AssessAsync(flow, session, "raid", "raid-assess-again"));
            Assert.Equal("kaleidoscope_already_assessed", second.Code);
            var edit = await Assert.ThrowsAsync<ProtocolException>(() => RunAsync(flow, session, "raid_edit_kaleidoscope",
                "raid-edit-after", new JsonObject { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray() }));
            Assert.Equal("kaleidoscope_already_assessed", edit.Code);
            foreach (var route in new[] { "raid_battle_start", "raid_battle_skip" })
            {
                var battle = await Assert.ThrowsAsync<ProtocolException>(() => RunAsync(flow, session, route,
                    route + "-after-assess", new JsonObject
                    {
                        ["raid_id"] = 17, ["raid_level"] = 1, ["deck_id"] = 1,
                        ["phase_no"] = 1, ["skip_num"] = 1
                    }));
                Assert.Equal("kaleidoscope_already_assessed", battle.Code);
            }
            await scope.ExecuteAsync("UPDATE player_raid_statuses SET raid_point=raid_point-1 WHERE user_id=@user_id;", session.Id);
        }
        using (var factory = scope.Factory(SelectEvents))
        {
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            Assert.Equal(saved.ToJsonString(), (await AssessAsync(flow, session, "raid", "raid-assess")).ToJsonString());
            Assert.Equal(16 + score, await scope.ScalarAsync(
                "SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id=17;", session.Id));
            Assert.Equal(1, await ReceiptCountAsync(scope, session.Id));
            Assert.Equal(1, await scope.ScalarAsync("""
                SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id
                    AND mode='raid' AND event_id=17 AND assessment_score=reward_amount
                    AND reward_assortment_type=7001 AND disposal_reward=0 AND disposed_count=8
                    AND jsonb_array_length(pieces_json)=8;
                """, session.Id));
            Assert.Equal(1, await AssessmentLedgerCountAsync(scope, session.Id));
        }
    }

    [Fact]
    public async Task TotalWarAssessmentSeparatesPerfumeFromDustAndAutomaticallyDisposesLockedUndecoratedPieces()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedBoardAsync(scope, session.Id, "totalwar");
        await SeedUndecoratedTotalWarAsync(scope, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var score = await DecorateAsync(flow, session, "totalwar");
        var before = await RunAsync(flow, session, "totalwar_top", null, new JsonObject { ["totalwar_id"] = 5 });
        var response = await AssessAsync(flow, session, "totalwar", "tw-assess");
        Assert.Equal(new[] { "user_totalwar_status" }, response.Select(row => row.Key).ToArray());
        var status = response["user_totalwar_status"]!;
        Assert.Equal("50", status["status"]!.GetValue<string>());
        Assert.Equal("1517", status["another_point"]!.GetValue<string>());
        Assert.Equal("1528", status["total_another_point"]!.GetValue<string>());
        Assert.Equal((11 + score).ToString(CultureInfo.InvariantCulture), status["totalwar_point"]!.GetValue<string>());
        Assert.Equal((21 + score).ToString(CultureInfo.InvariantCulture), status["total_totalwar_point"]!.GetValue<string>());
        Assert.Equal(score, await scope.ScalarAsync("""
            SELECT delta FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=11001
                AND source_kind='specialized-kaleidoscope';
            """, session.Id));
        Assert.Equal(1440, await scope.ScalarAsync("""
            SELECT delta FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=1033
                AND source_kind='specialized-kaleidoscope';
            """, session.Id));
        Assert.Equal(5, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=5
                AND auth_id BETWEEN 1400000901 AND 1400000905 AND disposed_at IS NOT NULL AND status=0;
            """, session.Id));
        Assert.Equal(2, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=5
                AND is_locked AND auth_id BETWEEN 1400000901 AND 1400000905 AND disposed_at IS NOT NULL;
            """, session.Id));
        Assert.Equal(8, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=5
                AND auth_id BETWEEN 1400000801 AND 1400000808 AND disposed_at IS NOT NULL AND status=0;
            """, session.Id));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND auth_id=1400000911
                AND totalwar_id=4 AND disposed_at IS NULL AND is_locked;
            """, session.Id));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='totalwar'
                AND reward_assortment_type=11001 AND disposal_assortment_type=1033 AND disposal_reward=1440
                AND disposed_count=13 AND jsonb_array_length(pieces_json)=13;
            """, session.Id));
        Assert.Equal(response.ToJsonString(), (await AssessAsync(flow, session, "totalwar", "tw-assess")).ToJsonString());
        var after = await RunAsync(flow, session, "totalwar_top", null, new JsonObject { ["totalwar_id"] = 5 });
        Assert.True(JsonNode.DeepEquals(before["user_totalwar_kaleidoscope"], after["user_totalwar_kaleidoscope"]));
        Assert.Equal(8, after["user_totalwar_pieces"]!.AsArray().Count);
        Assert.All(after["user_totalwar_pieces"]!.AsArray(), piece => Assert.Equal("1", piece!["is_in_kaleidoscope"]!.ToString()));
        // The archived view must never make a consumed piece owned again.
        var disposeArchived = await Assert.ThrowsAsync<ProtocolException>(() => RunAsync(flow, session,
            "totalwar_dispose_totalwar_pieces", "dispose-archived", new JsonObject
            { ["totalwar_id"] = 5, ["auth_ids"] = new JsonArray(1400000801) }));
        Assert.Equal("specialized_piece_not_owned", disposeArchived.Code);
        Assert.Equal(2, await AssessmentLedgerCountAsync(scope, session.Id));
        var skip = await Assert.ThrowsAsync<ProtocolException>(() => RunAsync(flow, session,
            "totalwar_commit_score_skip", "tw-skip-after-assess", new JsonObject
            {
                ["totalwar_id"] = 5, ["event_phase"] = 1, ["skip_num"] = 1
            }));
        Assert.Equal("kaleidoscope_already_assessed", skip.Code);
        Assert.Equal(2, await AssessmentLedgerCountAsync(scope, session.Id));
    }

    [Theory]
    [InlineData("/api", "raid")]
    [InlineData("/api0000", "raid")]
    [InlineData("/api", "totalwar")]
    [InlineData("/api0000", "totalwar")]
    public async Task AssessedBoardAndDecoratedPiecesRemainVisibleAcrossRestart(string prefix, string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject before;
        var eventId = mode == "raid" ? 17 : 5;
        var boardKey = "user_" + mode + "_kaleidoscope";
        var piecesKey = "user_" + mode + "_pieces";
        using (var factory = scope.Factory(SelectEvents))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await SeedBoardAsync(scope, session.Id, mode);
            if (mode == "raid") await SeedUndecoratedRaidAsync(scope, session.Id);
            else await SeedUndecoratedTotalWarAsync(scope, session.Id);
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            await DecorateAsync(flow, session, mode);
            before = await RunAsync(flow, session, mode + "_top", null, new JsonObject { [mode + "_id"] = eventId });
            await AssessAsync(flow, session, mode, "archive-assess");
        }
        using (var factory = scope.Factory(SelectEvents))
        {
            var protocol = new ProtocolTestClient(factory.CreateClient());
            var response = await protocol.PostEncryptedAsync(prefix + "/" + mode + "/top", session.Key,
                new JsonObject { [mode + "_id"] = eventId }, session.UserId, session.Token, session.SessionId);
            Assert.Null(response.Envelope["error"]);
            var after = protocol.DecryptResponseBody(response, session.Key);
            Assert.True(JsonNode.DeepEquals(before[boardKey], after[boardKey]));
            var expected = before[piecesKey]!.AsArray().Where(p => p!["is_in_kaleidoscope"]!.ToString() == "1")
                .Select(p => p!.DeepClone()).ToArray();
            Assert.Equal(8, after[piecesKey]!.AsArray().Count);
            Assert.True(JsonNode.DeepEquals(new JsonArray(expected), after[piecesKey]));
            Assert.Equal("50", after["user_" + mode + "_status"]!["status"]!.ToString());
            Assert.Equal(0, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_{mode}_pieces WHERE user_id=@user_id AND {mode}_id={eventId} AND disposed_at IS NULL;", session.Id));
            var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
            var duplicate = await Assert.ThrowsAsync<ProtocolException>(() => AssessAsync(flow, session, mode, "archive-reassess"));
            Assert.Equal("kaleidoscope_already_assessed", duplicate.Code);
            Assert.Equal(1, await ReceiptCountAsync(scope, session.Id));
            Assert.Equal(2, await AssessmentLedgerCountAsync(scope, session.Id));
        }
    }

    [Theory]
    [InlineData("raid", true)]
    [InlineData("raid", false)]
    [InlineData("totalwar", true)]
    [InlineData("totalwar", false)]
    public async Task ConcurrentOperationsGrantOneAssessment(string mode, bool sameOperation)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedBoardAsync(scope, session.Id, mode);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var score = await DecorateAsync(flow, session, mode);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(n =>
            AttemptAsync(flow, session, mode, sameOperation ? "concurrent" : "concurrent-" + n)));
        if (sameOperation)
        {
            Assert.All(attempts, result => Assert.Null(result.Error));
            Assert.Equal(attempts[0].Response!.ToJsonString(), attempts[1].Response!.ToJsonString());
        }
        else
        {
            Assert.Single(attempts, result => result.Response is not null);
            Assert.Equal("kaleidoscope_already_assessed", Assert.Single(attempts, result => result.Error is not null).Error);
        }
        Assert.Equal(1, await ReceiptCountAsync(scope, session.Id));
        Assert.Equal(1, await AssessmentLedgerCountAsync(scope, session.Id));
        Assert.Equal(score + (mode == "raid" ? 17 : 11), await scope.ScalarAsync($"""
            SELECT {(mode == "raid" ? "raid_point" : "totalwar_point")}
            FROM player_{mode}_statuses WHERE user_id=@user_id;
            """, session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND state='pending';", session.Id));
    }

    [Theory]
    [InlineData("raid")]
    [InlineData("totalwar")]
    public async Task ReceiptFailureRollsBackPointsDisposalLedgerAndOperationAndAllowsSameIdRetry(string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedBoardAsync(scope, session.Id, mode);
        if (mode == "totalwar") await SeedUndecoratedTotalWarAsync(scope, session.Id);
        else await SeedUndecoratedRaidAsync(scope, session.Id);
        var initialCoin = await CoinBalanceAsync(scope, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        await DecorateAsync(flow, session, mode);
        await scope.ExecuteAsync("""
            CREATE FUNCTION reject_assessment_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'assessment fixture fault' USING ERRCODE='23514'; END $$;
            CREATE TRIGGER reject_assessment_receipt BEFORE INSERT ON player_kaleidoscope_assessments
                FOR EACH ROW EXECUTE FUNCTION reject_assessment_receipt();
            """, session.Id);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => AssessAsync(flow, session, mode, "receipt-fault"));
        Assert.Equal("23514", failure.SqlState);
        Assert.Equal(0, await ReceiptCountAsync(scope, session.Id));
        Assert.Equal(0, await AssessmentLedgerCountAsync(scope, session.Id));
        Assert.Equal(initialCoin, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(0, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_{mode}_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync($"SELECT status FROM player_{mode}_statuses WHERE user_id=@user_id;", session.Id));
        Assert.Equal(mode == "raid" ? 17 : 11, await scope.ScalarAsync($"""
            SELECT {(mode == "raid" ? "raid_point" : "totalwar_point")}
            FROM player_{mode}_statuses WHERE user_id=@user_id;
            """, session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='receipt-fault';", session.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_assessment_receipt ON player_kaleidoscope_assessments;", session.Id);
        await AssessAsync(flow, session, mode, "receipt-fault");
        Assert.Equal(1, await ReceiptCountAsync(scope, session.Id));
        Assert.Equal(initialCoin + (mode == "raid" ? 14400 : 0), await CoinBalanceAsync(scope, session.Id));
    }

    [Theory]
    [InlineData("raid")]
    [InlineData("totalwar")]
    public async Task RunningBattlesAndLegacyAssessedStatusesCannotAssess(string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedBoardAsync(scope, session.Id, mode);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        await DecorateAsync(flow, session, mode);
        await scope.ExecuteAsync(mode == "raid" ? """
            INSERT INTO player_raid_boss_battles(battle_id,user_id,raid_id,raid_level,level_zone_id,current_phase_no,
                max_phase_no,remaining_boss_hp,revision,started_at,updated_at)
            VALUES('75000000-0000-0000-0000-000000000001',@user_id,17,1,1,1,1,100,'fixture',NOW(),NOW());
            """ : """
            INSERT INTO player_totalwar_battles(battle_id,user_id,totalwar_id,event_phase,stage_id,boss_level,started_at,updated_at)
            VALUES('75000000-0000-0000-0000-000000000001',@user_id,5,1,1,1,NOW(),NOW());
            """, session.Id);
        var running = await Assert.ThrowsAsync<ProtocolException>(() => AssessAsync(flow, session, mode, "running"));
        Assert.Equal("specialized_battle_running", running.Code);
        var table = mode == "raid" ? "player_raid_boss_battles" : "player_totalwar_battles";
        await scope.ExecuteAsync($"""
            UPDATE {table} SET completed_at=NOW(),outcome='retired' WHERE user_id=@user_id;
            UPDATE player_{mode}_statuses SET status=50 WHERE user_id=@user_id;
            """, session.Id);
        var assessed = await Assert.ThrowsAsync<ProtocolException>(() => AssessAsync(flow, session, mode, "legacy-assessed"));
        Assert.Equal("kaleidoscope_already_assessed", assessed.Code);
        Assert.Equal(0, await ReceiptCountAsync(scope, session.Id));
        Assert.Equal(0, await AssessmentLedgerCountAsync(scope, session.Id));
        Assert.Equal(0, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id
                AND operation_id IN ('running','legacy-assessed');
            """, session.Id));
    }

    [Fact]
    public async Task NativeOperationIdReplaySellsEveryUndecoratedRaidRarityExactlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedBoardAsync(scope, session.Id, "raid");
        await SeedUndecoratedRaidAsync(scope, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var score = await DecorateAsync(flow, session, "raid");
        var initialCoin = await CoinBalanceAsync(scope, session.Id);
        Assert.Equal(0, await ReceiptCountAsync(scope, session.Id));
        Assert.Equal(0, await AssessmentLedgerCountAsync(scope, session.Id));
        Assert.Equal(initialCoin, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(17, await scope.ScalarAsync("SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND disposed_at IS NOT NULL;", session.Id));
        var assessed = await AssessAsync(flow, session, "raid", null);
        Assert.Equal((17 + score).ToString(CultureInfo.InvariantCulture), assessed["user_raid_status"]!["raid_point"]!.GetValue<string>());
        Assert.Equal(initialCoin + 14400, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(14400, await scope.ScalarAsync("""
            SELECT delta FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=1101
                AND source_kind='specialized-kaleidoscope';
            """, session.Id));
        Assert.Equal(5, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17
                AND auth_id BETWEEN 1300000901 AND 1300000905 AND disposed_at IS NOT NULL AND status=0;
            """, session.Id));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17
                AND auth_id BETWEEN 1300000901 AND 1300000905 AND is_locked AND disposed_at IS NOT NULL;
            """, session.Id));
        Assert.Equal(8, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND raid_id=17
                AND auth_id BETWEEN 1300000801 AND 1300000808 AND disposed_at IS NOT NULL;
            """, session.Id));
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='raid'
                AND disposal_assortment_type=1101 AND disposal_reward=14400 AND disposed_count=13
                AND jsonb_array_length(pieces_json)=13;
            """, session.Id));
        Assert.Equal(assessed.ToJsonString(), (await AssessAsync(flow, session, "raid", null)).ToJsonString());
        Assert.Equal(initialCoin + 14400, await CoinBalanceAsync(scope, session.Id));
        Assert.Equal(2, await AssessmentLedgerCountAsync(scope, session.Id));
    }

    [Fact]
    public async Task DecoratedTotalWarRarityOneIsScoredAndConsumedWithoutDisposalReward()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectEvents);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        await SeedBoardAsync(scope, session.Id, "totalwar");
        await SeedUndecoratedTotalWarAsync(scope, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayFlowService>();
        var score = await DecorateAsync(flow, session, "totalwar");
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,is_locked,got_at,updated_at)
            VALUES(1400000991,@user_id,5,102,1,1,1,TRUE,NOW(),NOW());
            """, session.Id);
        await RunAsync(flow, session, "totalwar_edit_kaleidoscope", "decorate-one-star", new JsonObject
        {
            ["totalwar_id"] = 5,
            ["piece_auth_ids"] = new JsonArray(Enumerable.Range(1400000801, 8).Append(1400000991)
                .Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
        });
        var assessed = await AssessAsync(flow, session, "totalwar", "one-star");
        Assert.Equal((12 + score).ToString(CultureInfo.InvariantCulture), assessed["user_totalwar_status"]!["totalwar_point"]!.GetValue<string>());
        Assert.Equal("1517", assessed["user_totalwar_status"]!["another_point"]!.GetValue<string>());
        Assert.Equal(1, await scope.ScalarAsync("""
            SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND auth_id=1400000991
                AND disposed_at IS NOT NULL AND status=0 AND NOT is_in_kaleidoscope AND is_locked;
            """, session.Id));
    }

    private static async Task<int> DecorateAsync(SpecializedGameplayFlowService flow, SupportTestSession session, string mode)
    {
        var start = mode == "raid" ? 1300000801 : 1400000801;
        var response = await RunAsync(flow, session, mode + "_edit_kaleidoscope", "decorate", new JsonObject
        {
            [mode + "_id"] = mode == "raid" ? 17 : 5,
            ["piece_auth_ids"] = new JsonArray(Enumerable.Range(start, 8).Select(id => (JsonNode)JsonValue.Create(id)!).ToArray())
        });
        var board = mode == "raid" ? response["user_raid_kaleidoscope"]! : response;
        return int.Parse(board["assessment_score"]!.GetValue<string>(), CultureInfo.InvariantCulture);
    }

    private static Task<JsonObject> AssessAsync(SpecializedGameplayFlowService flow, SupportTestSession session,
        string mode, string? operation) => RunAsync(flow, session, mode + "_assess_kaleidoscope", operation,
            new JsonObject { [mode + "_id"] = mode == "raid" ? 17 : 5 });

    private static Task<JsonObject> RunAsync(SpecializedGameplayFlowService flow, SupportTestSession session,
        string route, string? operation, JsonObject body) => flow.ExecuteAsync(session.StoreSession, route, body,
            operation, DateTimeOffset.UtcNow, CancellationToken.None);

    private static async Task<AssessmentAttempt> AttemptAsync(SpecializedGameplayFlowService flow,
        SupportTestSession session, string mode, string operation)
    {
        try { return new AssessmentAttempt(await AssessAsync(flow, session, mode, operation), null); }
        catch (ProtocolException exception) { return new AssessmentAttempt(null, exception.Code); }
    }

    private static Task<long> ReceiptCountAsync(MercenarySupportTestScope scope, long user) => scope.ScalarAsync(
        "SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id;", user);

    private static Task<long> AssessmentLedgerCountAsync(MercenarySupportTestScope scope, long user) => scope.ScalarAsync(
        "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized-kaleidoscope';", user);

    private static Task<long> CoinBalanceAsync(MercenarySupportTestScope scope, long user) => scope.ScalarAsync(
        "SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1101 AND asset_id=0;", user);

    private static Task SeedBoardAsync(MercenarySupportTestScope scope, long user, string mode) => scope.ExecuteAsync(mode == "raid" ? """
        INSERT INTO player_raid_statuses(user_id,raid_id,raid_point,total_raid_point,created_at,updated_at)
        VALUES(@user_id,17,17,27,NOW(),NOW());
        INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
            raid_piece_effect_id,effect_size,effect_value,assessment_score,is_locked,got_at,updated_at)
        SELECT 1300000800+n,@user_id,17,105,4,1,100106,720,720,999,n=1,NOW(),NOW()
        FROM generate_series(1,8) n;
        """ : """
        INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
            another_point,total_another_point,created_at,updated_at)
        VALUES(@user_id,5,11,21,77,88,NOW(),NOW());
        INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
            totalwar_piece_effect_id,effect_size,effect_value,assessment_score,is_locked,got_at,updated_at)
        SELECT 1400000800+n,@user_id,5,101,4,1,1,1,1,999,n=1,NOW(),NOW()
        FROM generate_series(1,8) n;
        """, user);

    private static Task SeedUndecoratedTotalWarAsync(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        INSERT INTO player_totalwar_pieces(auth_id,user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
            totalwar_piece_effect_id,is_locked,got_at,updated_at)
        VALUES(1400000902,@user_id,5,102,2,1,1,FALSE,NOW(),NOW()),
            (1400000901,@user_id,5,102,1,1,1,TRUE,NOW(),NOW()),
            (1400000903,@user_id,5,102,3,1,1,TRUE,NOW(),NOW()),
            (1400000904,@user_id,5,102,4,1,1,FALSE,NOW(),NOW()),
            (1400000905,@user_id,5,102,5,1,1,FALSE,NOW(),NOW()),
            (1400000911,@user_id,4,102,1,3,1,TRUE,NOW(),NOW());
        """, user);

    private static Task SeedUndecoratedRaidAsync(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync("""
        INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
            raid_piece_effect_id,is_locked,got_at,updated_at)
        SELECT 1300000900+n,@user_id,17,101,n,1,100101,n=3,NOW(),NOW()
        FROM generate_series(1,5) n;
        """, user);

    private static void SelectEvents(IWebHostBuilder builder)
    {
        builder.UseSetting("GameplayPublication:RaidId", "17");
        builder.UseSetting("GameplayPublication:TotalWarId", "5");
    }

    private sealed record AssessmentAttempt(JsonObject? Response, string? Error);
}
