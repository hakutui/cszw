using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresTotalWarAllPeriodsTests
{
    private static readonly DateTimeOffset StartsAtUtc = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(1, "/api")]
    [InlineData(1, "/api0000")]
    [InlineData(2, "/api")]
    [InlineData(2, "/api0000")]
    [InlineData(3, "/api")]
    [InlineData(3, "/api0000")]
    [InlineData(4, "/api")]
    [InlineData(4, "/api0000")]
    [InlineData(5, "/api")]
    [InlineData(5, "/api0000")]
    public async Task EveryPeriodCompletesItsNativeStagesEconomyShopAndPersistentState(int period, string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new TestClock();
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, EnableTotalWar = true, TotalWarId = period,
            StartsAtUtc = StartsAtUtc, EndsAtUtc = StartsAtUtc.AddMonths(1),
            SequenceStartAtUtc = StartsAtUtc.AddMonths(1 - period)
        };
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:EnableTotalWarScorePhases", "false");
            builder.UseSetting("GameplayPublication:StartsAtUtc", options.StartsAtUtc.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", options.EndsAtUtc.ToString("O"));
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", options.SequenceStartAtUtc.ToString("O"));
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", period.ToString(CultureInfo.InvariantCulture));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredTotalWarCatalog>();
        var missions = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var shops = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>();
        var definition = catalog.TotalWar(period);
        var phases = catalog.Phases(period);
        Assert.Equal(3, phases.Count);
        Assert.Equal(period == 1 ? 11 : 10, catalog.StageIds(period).Count);
        Assert.Equal(391, missions.Missions.Count(m => m.Mode == GameplayMode.TotalWar));

        // Legal rank-31 stamina fixture. Refill current stamina at each phase boundary;
        // never inflate the player's maximum to make a settlement pass.
        await scope.ExecuteAsync("""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step,level)
            VALUES(@user_id,101,4,3,40),(@user_id,201,4,3,40),(@user_id,301,4,3,40),
                (@user_id,401,4,3,40),(@user_id,501,4,3,40)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3,level=40;
            INSERT INTO player_unit_skills(user_id,unit_id,learning_type,skill_slot,skill_id,skill_level,updated_at)
            VALUES(@user_id,101,0,1,400010101,2,NOW())
            ON CONFLICT(user_id,unit_id,learning_type,skill_slot) DO UPDATE SET skill_id=400010101,skill_level=2;
            INSERT INTO player_equipments(user_id,auth_id,equipment_id,level,extended_count,got_at,updated_at)
            OVERRIDING SYSTEM VALUE VALUES(@user_id,991001,11001,10,1,NOW(),NOW());
            INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at)
            VALUES(@user_id,100,100,0,'2026-10-01T00:00:00Z')
            ON CONFLICT(user_id) DO UPDATE SET max_stamina=100,current_stamina=100,reserved_stamina=0,
                updated_at='2026-10-01T00:00:00Z';
            """, session.Id);

        var frozen = new Dictionary<int, JsonObject>();
        foreach (var phase in phases)
        {
            clock.Now = StartsAtUtc.AddDays((phase.EventPhase - 1) * 7); // Native day 1 / 8 / 15.
            await scope.ExecuteAsync($"UPDATE player_battle_stamina SET current_stamina=100,reserved_stamina=0,updated_at='{clock.Now:O}' WHERE user_id=@user_id;", session.Id);
            var top = await Ok("totalwar/top");
            Assert.Equal(period, Number(top["user_totalwar_status"]!, "totalwar_id"));
            Assert.Equal(phase.EventPhase, Number(top["totalwar_info"]!, "event_phase"));
            await AssertCurrentMissions();
            if (period >= 3)
            {
                Assert.Equal(24, phase.ScoreCommitCost);
                Assert.Equal(new[] { 60, 90, 150 }[phase.EventPhase - 1], phase.RewardEventPoint);
            }
            for (var slot = 0; slot < phase.StageIds.Count; slot++)
            {
                var stageId = phase.StageIds[slot];
                var unitId = (slot + 1) * 100 + 1;
                var deck = ExpeditionDeckPolicyTests.Deck(slot + 1, unitId, slot == 0 ? 991001 : 0);
                await Ok("deck/save_totalwar_decks", new JsonObject { ["decks"] = new JsonArray(deck.DeepClone()) });
                deck.Remove("ruin_id");
                var identity = Identity(period, phase.EventPhase, stageId);
                var start = identity.DeepClone().AsObject();
                start["deck"] = deck;
                var level = await Scalar($"SELECT level FROM player_units WHERE user_id=@user_id AND unit_id={unitId};");
                if (slot == 0)
                {
                    var beforeReturn = await Economy();
                    await Ok("totalwar/battle_start", start);
                    var returned = await Ok("totalwar/battle_return", identity);
                    AssertNumericStrings(returned["user_totalwar_stage"]!, "totalwar_id", "event_phase", "stage_id", "status");
                    Assert.Equal(period, Number(returned["user_totalwar_stage"]!, "totalwar_id"));
                    Assert.Equal(phase.EventPhase, Number(returned["user_totalwar_stage"]!, "event_phase"));
                    Assert.Equal(stageId, Number(returned["user_totalwar_stage"]!, "stage_id"));
                    Assert.Equal(90, Number(returned["user_totalwar_stage"]!, "status"));
                    Assert.True(JsonNode.DeepEquals(returned, await Ok("totalwar/battle_return", identity)));
                    Assert.Equal(beforeReturn, await Economy());
                }
                await Ok("totalwar/battle_start", start);
                await Ok("totalwar/battle_start", start);
                if (phase.EventPhase == 1 && slot == 0)
                    await scope.ExecuteAsync("UPDATE player_units SET level=41 WHERE user_id=@user_id AND unit_id=101;", session.Id);
                var score = new JsonObject { ["chunk_36_25"] = 0L, ["chunk_24_13"] = 0L, ["chunk_12_1"] = 15000000L };
                var finishBody = identity.DeepClone().AsObject();
                finishBody["score"] = score.DeepClone();
                finishBody["boss_level"] = 1;
                finishBody["in_battle_detail"] = new JsonObject
                {
                    ["score"] = score, ["boss_level"] = 1, ["used_cost"] = 0,
                    ["remaining_time_limit"] = 0, ["mvp_unit_id"] = unitId
                };
                var finish = await Ok("totalwar/battle_finish", finishBody);
                Assert.True(JsonNode.DeepEquals(finish, await Ok("totalwar/battle_finish", finishBody)));
                var row = finish["user_totalwar_stage_deck_info"]!.AsObject();
                AssertStageDeck(row, period, phase.EventPhase, stageId);
                var position = Assert.Single(row["deck"]!["positions"]!.AsArray())!;
                Assert.Equal(level, Number(position, "level"));
                Assert.Equal(4, Number(position, "rank"));
                Assert.Equal(3, Number(position, "skill_max_step"));
                Assert.Equal(unitId, Number(row["result_info"]!, "mvp_unit_id"));
                Assert.Equal(1, Number(row["reward_info"]!, "drop_box_rank"));
                Assert.Equal(catalog.Stage(stageId).RewardDropNum, Number(row["reward_info"]!, "drop_box_num"));
                if (slot == 0)
                {
                    var equipment = Assert.Single(position["equipments"]!.AsArray())!;
                    Assert.Equal(991001, Number(equipment, "auth_id"));
                    Assert.Equal(11001, Number(equipment, "equipment_id"));
                    Assert.Equal(10, Number(equipment, "level"));
                    var skill = position["skills"]!.AsArray().Single(s => Number(s!, "id") == 400010101);
                    Assert.Equal(2, Number(skill!, "level"));
                }
                frozen.Add(stageId, row.DeepClone().AsObject());
            }
            await Settle("totalwar/commit_score", Identity(period, phase.EventPhase), phase);
            var skip = Identity(period, phase.EventPhase);
            skip["skip_num"] = 1;
            await Settle("totalwar/commit_score_skip", skip, phase);
            if (phase.EventPhase == 1)
            {
                var firstMission = missions.Missions.Single(m => m.ConditionType == 1702 &&
                    m.ConditionId == period && m.Target == 1 && m.PrerequisiteMissionId is null &&
                    SpecializedGameplayMissionCatalog.IsAvailable(m, options, clock.Now));
                var beforeClaim = await Assets();
                var claimBody = new JsonObject { ["mission_ids"] = new JsonArray(firstMission.MissionId) };
                var claim = await Ok("mission/reward_gain", claimBody, $"period-{period}-first-mission");
                var afterClaim = await Assets();
                foreach (var reward in firstMission.Rewards)
                    Assert.Equal(beforeClaim.GetValueOrDefault((reward.AnyType, reward.AnyId)) + reward.Amount,
                        afterClaim.GetValueOrDefault((reward.AnyType, reward.AnyId)));
                Assert.True(JsonNode.DeepEquals(claim,
                    await Ok("mission/reward_gain", claimBody, $"period-{period}-first-mission")));
                Assert.Equal(1, await Scalar($"SELECT COUNT(*) FROM specialized_gameplay_mission_claims WHERE user_id=@user_id AND mission_id={firstMission.MissionId};"));
            }
            await AssertCurrentMissions();
            await AssertRankings(phase.EventPhase);
        }

        // All real battle/commit/skip income is verified above, before any shop-only funding.
        Assert.Equal(catalog.StageIds(period).Count + 3, await Scalar("SELECT COUNT(*) FROM player_totalwar_battles WHERE user_id=@user_id;"));
        Assert.Equal(6, await Scalar($"SELECT SUM(commit_count) FROM player_totalwar_mission_commits WHERE user_id=@user_id AND totalwar_id={period};"));
        Assert.Equal(0, await Scalar($"SELECT COUNT(*) FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id<>{period};"));
        await scope.ExecuteAsync($"""
            UPDATE player_event_progress SET event_point=20000,total_event_point=GREATEST(total_event_point,20000)
                WHERE user_id=@user_id AND event_group_id={definition.EventGroupId};
            UPDATE player_totalwar_statuses SET totalwar_point=20000,total_totalwar_point=GREATEST(total_totalwar_point,20000),
                another_point=20000,total_another_point=GREATEST(total_another_point,20000)
                WHERE user_id=@user_id AND totalwar_id={period};
            """, session.Id);
        var shopBefore = await Ok("totalwar/shop_list", new JsonObject { ["totalwar_id"] = period });
        var listedItems = shopBefore["shop"]!["items"]!.AsArray();
        Assert.Equal(new long[] { 301, 302, 303 }, listedItems.Select(i => Number(i!, "shop_category")).Distinct().Order().ToArray());
        Assert.All(listedItems, item => Assert.Equal(period, Number(item!, "totalwar_id")));
        Assert.All(listedItems, item =>
        {
            Assert.Equal(definition.EventGroupId, Number(item!, "event_group_id"));
            if (Number(item!, "use_item_type") == 1032)
            {
                // Native ShopHelper resolves contribution balance using use_item_id.
                var balance = Assert.Single(shopBefore["user_events"]!.AsArray(),
                    row => Number(row!, "event_group_id") == Number(item!, "use_item_id"))!;
                Assert.Equal(20000, Number(balance, "event_point"));
            }
        });
        var enabledBefore = shopBefore["shop"]!["enable_item_ids"]!.AsArray().Select(i => i!.GetValue<string>()).ToHashSet();
        var secondContributionMirror = shops.ForTotalWar(period).Single(o => o.ShopCategory == 301 &&
            o.ShopItemId < 970000000 && o.RequiresItemId.HasValue);
        Assert.DoesNotContain(secondContributionMirror.ShopItemId.ToString(CultureInfo.InvariantCulture), enabledBefore);
        var purchases = new List<(JsonObject Body, string Operation, JsonObject Response)>();
        foreach (var category in new[] { 301, 302, 303 })
        {
            var offer = shops.ForTotalWar(period).Where(o => o.ShopCategory == category && o.RewardType == 2501 &&
                    enabledBefore.Contains(o.ShopItemId.ToString(CultureInfo.InvariantCulture)))
                .OrderBy(o => o.ShopItemId).First();
            // Native enum: 302 incense=11001; 303 dust=1033. Do not swap these.
            Assert.Equal(category == 301 ? 1032 : category == 302 ? 11001 : 1033,
                SpecializedGameplayShopCatalog.CurrencyForCategory(category));
            var currency = category == 301 ? $"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={definition.EventGroupId};"
                : $"SELECT {(category == 302 ? "totalwar_point" : "another_point")} FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};";
            var beforeBalance = await Scalar(currency);
            var isGrowth = PlayerAssetPolicy.IsSupported(offer.RewardType, offer.EquipmentId);
            var inventorySql = isGrowth
                ? $"SELECT COALESCE((SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id={offer.EquipmentId}),0);"
                : $"SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id={offer.EquipmentId};";
            var beforeItems = await Scalar(inventorySql);
            var body = new JsonObject { ["totalwar_id"] = period, ["totalwar_shop_item_id"] = offer.ShopItemId, ["purchase_num"] = 1 };
            var operation = $"all-period-{period}-shop-{category}";
            var bought = await Ok("totalwar/shop_buy_item", body, operation);
            Assert.Equal(offer.EquipmentId, Number(bought["shop_item"]!, "sale_any_id"));
            Assert.Equal(1, Number(bought["shop_item"]!, "purchase_count"));
            Assert.Equal(beforeBalance - offer.Price, await Scalar(currency));
            Assert.Equal(beforeItems + offer.RewardAmount, await Scalar(inventorySql));
            var projectedInventory = bought[isGrowth ? "user_growth_equipments" : "user_equipments"]!.AsArray();
            var granted = Assert.Single(projectedInventory, row => Number(row!, "equipment_id") == offer.EquipmentId)!;
            if (isGrowth) Assert.Equal(beforeItems + offer.RewardAmount, Number(granted, "num"));
            else Assert.Equal(1, await Scalar($"SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND auth_id={Number(granted, "auth_id")} AND equipment_id={offer.EquipmentId};"));
            Assert.True(JsonNode.DeepEquals(bought, await Ok("totalwar/shop_buy_item", body, operation)));
            Assert.Equal(beforeBalance - offer.Price, await Scalar(currency));
            Assert.Equal(beforeItems + offer.RewardAmount, await Scalar(inventorySql));
            purchases.Add((body, operation, bought));
        }
        // Buy two native element-105 four-star pieces after the real economy assertions.
        // Their recovered fixed profiles cost 1/2, so the lock/edit fixture cannot
        // depend on random battle drops producing a piece that fits capacity 30.
        var pieceOffer = shops.ForTotalWar(period).Single(o => o.RewardType == 11012 &&
            o.EquipmentId == period * 100000 + 105 * 10 + 4);
        var pieceBalance = await Scalar($"SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};");
        var pieceCount = await Scalar($"SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id={period};");
        var pieceBody = new JsonObject { ["totalwar_id"] = period, ["totalwar_shop_item_id"] = pieceOffer.ShopItemId, ["purchase_num"] = 2 };
        var piecePurchase = await Ok("totalwar/shop_buy_item", pieceBody);
        Assert.True(JsonNode.DeepEquals(piecePurchase, await Ok("totalwar/shop_buy_item", pieceBody)));
        Assert.Equal(pieceBalance - pieceOffer.Price * 2, await Scalar($"SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};"));
        Assert.Equal(pieceCount + 2, await Scalar($"SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id={period};"));
        Assert.Equal(2, piecePurchase["user_totalwar_pieces"]!.AsArray().Count);
        foreach (var piece in piecePurchase["user_totalwar_pieces"]!.AsArray())
        {
            AssertPiece(piece!, period);
            Assert.Equal(105, Number(piece!, "totalwar_piece_element_id"));
            Assert.Equal(4, Number(piece!, "rarity"));
            Assert.InRange(Number(piece!, "cost"), 1L, 2L);
        }
        var shopAfter = await Ok("totalwar/shop_list", new JsonObject { ["totalwar_id"] = period });
        Assert.Contains(secondContributionMirror.ShopItemId.ToString(CultureInfo.InvariantCulture),
            shopAfter["shop"]!["enable_item_ids"]!.AsArray().Select(i => i!.GetValue<string>()));
        foreach (var purchase in purchases)
        {
            var id = Number(purchase.Response["shop_item"]!, "id");
            var offer = shops.ForTotalWar(period).Single(o => o.ShopItemId == id);
            var limit = shopAfter["shop"]!["user_limit_items"]!.AsArray().Single(i => Number(i!, "totalwar_shop_item_id") == id)!;
            Assert.Equal(1, Number(limit, "count"));
            Assert.Equal(offer.Limit, Number(purchase.Response["shop_item"]!, "limit_count"));
            var enabled = shopAfter["shop"]!["enable_item_ids"]!.AsArray().Select(i => i!.GetValue<string>()).ToArray();
            if (offer.Limit == 1) Assert.DoesNotContain(id.ToString(CultureInfo.InvariantCulture), enabled);
            else Assert.Contains(id.ToString(CultureInfo.InvariantCulture), enabled);
        }

        var pieces = (await Ok("totalwar/top"))["user_totalwar_pieces"]!.AsArray();
        Assert.True(pieces.Count >= 2);
        Assert.All(pieces, piece => AssertPiece(piece!, period));
        var keep = pieces.First(p => Number(p!, "cost") <= 30)!;
        var keepId = checked((int)Number(keep, "auth_id"));
        var lockBody = new JsonObject { ["totalwar_id"] = period, ["lock_auth_ids"] = new JsonArray(keepId), ["unlock_auth_ids"] = new JsonArray() };
        var locked = await Ok("totalwar/lock_totalwar_pieces", lockBody);
        Assert.True(JsonNode.DeepEquals(locked, await Ok("totalwar/lock_totalwar_pieces", lockBody)));
        var editBody = new JsonObject { ["totalwar_id"] = period, ["piece_auth_ids"] = new JsonArray(keepId) };
        var edited = await Ok("totalwar/edit_kaleidoscope", editBody);
        AssertNumericStrings(edited, "totalwar_id", "max_cost", "cost", "assessment_score");
        Assert.Equal(Number(keep, "cost"), Number(edited, "cost"));
        Assert.Equal(period, Number(edited, "totalwar_id"));
        foreach (var effect in edited["piece_effects"]!.AsArray())
            AssertNumericStrings(effect!, "totalwar_piece_effect_id", "effect_value");
        foreach (var combination in edited["combination_effects"]!.AsArray())
        {
            AssertNumericStrings(combination!, "totalwar_piece_element_id", "priority");
            foreach (var effect in combination!["effects"]!.AsArray())
                AssertNumericStrings(effect!, "totalwar_piece_effect_id", "effect_value");
        }
        Assert.True(JsonNode.DeepEquals(edited, await Ok("totalwar/edit_kaleidoscope", editBody)));
        var discarded = pieces.Where(p => Number(p!, "auth_id") != keepId).ToArray();
        var expectedDust = discarded.Sum(p => SpecializedGameplayFlowService.TotalWarPieceSaleValue(checked((int)Number(p!, "rarity"))));
        var dustBefore = await Scalar($"SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};");
        var incenseBefore = await Scalar($"SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};");
        var dispose = new JsonObject { ["totalwar_id"] = period,
            ["auth_ids"] = new JsonArray(discarded.Select(p => (JsonNode?)JsonValue.Create(checked((int)Number(p!, "auth_id")))).ToArray()) };
        var disposed = await Ok("totalwar/dispose_totalwar_pieces", dispose);
        Assert.True(JsonNode.DeepEquals(disposed, await Ok("totalwar/dispose_totalwar_pieces", dispose)));
        Assert.Equal(dustBefore + expectedDust, await Scalar($"SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};"));
        Assert.Equal(incenseBefore, await Scalar($"SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id={period};"));
        Assert.Equal(discarded.Length, await Scalar($"SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id={period} AND disposed_at IS NOT NULL;"));

        var persistentTop = await Ok("totalwar/top");
        var retained = Assert.Single(persistentTop["user_totalwar_pieces"]!.AsArray())!;
        Assert.Equal(keepId, Number(retained, "auth_id"));
        Assert.Equal(1, Number(retained, "is_locked"));
        Assert.Equal(1, Number(retained, "is_in_kaleidoscope"));
        var editedBoard = edited.DeepClone().AsObject();
        editedBoard.Remove("opened_event_ids"); // Common response envelope data is not part of the board.
        Assert.True(JsonNode.DeepEquals(editedBoard, persistentTop["user_totalwar_kaleidoscope"]));
        var beforeLogin = await Economy();
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        foreach (var purchase in purchases)
            Assert.True(JsonNode.DeepEquals(purchase.Response, await Ok("totalwar/shop_buy_item", purchase.Body, purchase.Operation)));
        Assert.Equal(beforeLogin, await Economy());
        var restoredShop = await Ok("totalwar/shop_list", new JsonObject { ["totalwar_id"] = period });
        Assert.True(JsonNode.DeepEquals(shopAfter["shop"], restoredShop["shop"]));
        Assert.True(JsonNode.DeepEquals(persistentTop["user_totalwar_status"], restoredShop["user_totalwar_status"]));
        Assert.Equal(await Scalar($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={definition.EventGroupId};"),
            Number(Assert.Single(restoredShop["user_events"]!.AsArray())!, "event_point"));
        var restored = await Ok("totalwar/top");
        foreach (var key in new[] { "user_totalwar_status", "user_totalwar_pieces", "user_totalwar_kaleidoscope", "user_totalwar_stage_deck_infos" })
            Assert.True(JsonNode.DeepEquals(persistentTop[key], restored[key]), key);
        Assert.Equal(frozen.Count * 2, restored["user_totalwar_stage_deck_infos"]!.AsArray().Count);
        foreach (var row in restored["user_totalwar_stage_deck_infos"]!.AsArray())
        {
            var expected = frozen[checked((int)Number(row!, "stage_id"))].DeepClone().AsObject();
            Assert.Contains(Number(row!, "deck_type"), new long[] { 1, 2 });
            expected["deck_type"] = row!["deck_type"]!.DeepClone();
            Assert.True(JsonNode.DeepEquals(expected, row));
        }
        await AssertCurrentMissions();
        await AssertRankings(3);

        Task<long> Scalar(string sql) => scope.ScalarAsync(sql, session.Id);

        async Task<string> Economy()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT jsonb_build_object(
                    'stamina',(SELECT jsonb_build_array(max_stamina,current_stamina,reserved_stamina) FROM player_battle_stamina WHERE user_id=@user),
                    'exp',(SELECT user_exp FROM players WHERE user_id=@user),
                    'units',COALESCE((SELECT jsonb_agg(jsonb_build_array(unit_id,level,exp) ORDER BY unit_id) FROM player_units WHERE user_id=@user),'[]'),
                    'assets',COALESCE((SELECT jsonb_agg(jsonb_build_array(assortment_type,asset_id,amount) ORDER BY assortment_type,asset_id) FROM player_asset_balances WHERE user_id=@user),'[]'),
                    'events',COALESCE((SELECT jsonb_agg(jsonb_build_array(event_group_id,event_point,total_event_point) ORDER BY event_group_id) FROM player_event_progress WHERE user_id=@user),'[]'),
                    'statuses',COALESCE((SELECT jsonb_agg(jsonb_build_array(totalwar_id,totalwar_point,another_point,total_score_36_25,total_score_24_13,total_score_12_1) ORDER BY totalwar_id) FROM player_totalwar_statuses WHERE user_id=@user),'[]'),
                    'pieces',COALESCE((SELECT jsonb_agg(jsonb_build_array(auth_id,totalwar_id,status,is_locked,is_in_kaleidoscope) ORDER BY auth_id) FROM player_totalwar_pieces WHERE user_id=@user),'[]'),
                    'equipments',COALESCE((SELECT jsonb_agg(jsonb_build_array(auth_id,equipment_id) ORDER BY auth_id) FROM player_equipments WHERE user_id=@user),'[]'),
                    'drawings',COALESCE((SELECT jsonb_agg(jsonb_build_array(auth_id,drawing_item_id) ORDER BY auth_id) FROM player_expeditions WHERE user_id=@user),'[]'))::text;
                """, connection);
            command.Parameters.AddWithValue("user", session.Id);
            return (string)(await command.ExecuteScalarAsync())!;
        }

        async Task<Dictionary<(int Type, long Id), long>> Assets()
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT assortment_type,asset_id,amount FROM player_asset_balances WHERE user_id=@user;", connection);
            command.Parameters.AddWithValue("user", session.Id);
            await using var reader = await command.ExecuteReaderAsync();
            var values = new Dictionary<(int, long), long>();
            while (await reader.ReadAsync()) values.Add((reader.GetInt32(0), reader.GetInt64(1)), reader.GetInt64(2));
            return values;
        }

        async Task Settle(string route, JsonObject body, TotalWarEventPhase phase)
        {
            var balances = await Assets();
            var staminaBefore = await Scalar("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;");
            var expBefore = await Scalar("SELECT user_exp FROM players WHERE user_id=@user_id;");
            var pointsBefore = await Scalar($"SELECT COALESCE((SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={definition.EventGroupId}),0);");
            var piecesBefore = await Scalar($"SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id={period};");
            var unitExpBefore = new Dictionary<int, long>();
            for (var slot = 0; slot < phase.StageIds.Count; slot++)
                unitExpBefore.Add((slot + 1) * 100 + 1, await Scalar($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={(slot + 1) * 100 + 1};"));
            var response = await Ok(route, body);
            var point = period <= 2 ? 100 : phase.RewardEventPoint;
            var userExp = phase.StageIds.Sum(id => catalog.Stage(id).RewardUserExp);
            Assert.Equal(userExp, Number(response["reward"]!, "user_exp"));
            Assert.Equal(phase.RewardSkillPoint, Number(response["reward"]!, "skill_point"));
            Assert.Equal(point, Number(response["extends_rewards"]!, "base_reward"));
            Assert.Equal(0, Number(response["extends_rewards"]!, "effective_reward"));
            Assert.Equal(staminaBefore - 24, await Scalar("SELECT current_stamina FROM player_battle_stamina WHERE user_id=@user_id;"));
            Assert.Equal(expBefore + userExp, await Scalar("SELECT user_exp FROM players WHERE user_id=@user_id;"));
            Assert.Equal(pointsBefore + point, await Scalar($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={definition.EventGroupId};"));
            var eventBalance = Assert.Single(response["user_events"]!.AsArray())!;
            Assert.Equal(definition.EventGroupId, Number(eventBalance, "event_group_id"));
            Assert.Equal(pointsBefore + point, Number(eventBalance, "event_point"));
            Assert.Equal(pointsBefore + point, await Scalar($"SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={definition.EventGroupId};"));
            var expected = new Dictionary<(int Type, long Id), long> { [(3201, 0)] = phase.RewardSkillPoint };
            foreach (var reward in response["rewards"]!.AsArray())
            {
                AssertNumericStrings(reward!, "any_type", "any_id", "any_num", "added_num", "reward_type");
                var type = checked((int)Number(reward!, "any_type"));
                var id = Number(reward!, "any_id");
                if (type is 11012 or 2202) continue;
                expected[(type, id)] = expected.GetValueOrDefault((type, id)) + Number(reward!, "any_num");
            }
            var after = await Assets();
            foreach (var key in balances.Keys.Union(after.Keys).Union(expected.Keys))
                Assert.Equal(balances.GetValueOrDefault(key) + expected.GetValueOrDefault(key), after.GetValueOrDefault(key));
            var grantedPieces = response["updated_user_data"]!["user_totalwar_pieces"]!.AsArray();
            Assert.Equal(piecesBefore + grantedPieces.Count, await Scalar($"SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id={period};"));
            foreach (var piece in grantedPieces)
            {
                AssertPiece(piece!, period);
                Assert.Equal(1, await Scalar($"SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id={period} AND auth_id={Number(piece!, "auth_id")};"));
            }
            Assert.Equal(grantedPieces.Count, response["rewards"]!.AsArray().Where(r => Number(r!, "any_type") == 11012).Sum(r => Number(r!, "any_num")));
            var byStage = response["rewards_by_stage_id"]!.AsArray();
            Assert.Equal(phase.StageIds.Order().ToArray(), byStage.Select(r => checked((int)Number(r!, "stage_id"))).Order().ToArray());
            foreach (var stageRewards in byStage)
            {
                var stage = checked((int)Number(stageRewards!, "stage_id"));
                var preview = catalog.DropPreview(stage, 1, RecoveredTotalWarCatalog.NormalDropType);
                foreach (var item in stageRewards!["rewards"]!.AsArray())
                {
                    var type = checked((int)Number(item!, "any_type"));
                    var id = Number(item!, "any_id");
                    if (type == 2202)
                    {
                        Assert.Equal(1, await Scalar($"SELECT COUNT(*) FROM player_expeditions WHERE user_id=@user_id AND auth_id={id};"));
                        var drawing = await Scalar($"SELECT drawing_item_id FROM player_expeditions WHERE user_id=@user_id AND auth_id={id};");
                        Assert.Contains(preview, p => p.ElementType == type && p.ElementId == drawing);
                    }
                    else Assert.Contains(preview, p => p.ElementType == type && p.ElementId == id);
                }
            }
            for (var slot = 0; slot < phase.StageIds.Count; slot++)
            {
                var unit = (slot + 1) * 100 + 1;
                Assert.Equal(unitExpBefore[unit] + catalog.Stage(phase.StageIds[slot]).RewardUnitExp,
                    await Scalar($"SELECT exp FROM player_units WHERE user_id=@user_id AND unit_id={unit};"));
            }
            var ordinary = response["updated_user_data"]!["user_units"]!.AsArray().Single(u => Number(u!, "unit_id") == 101)!;
            var ordinarySkill = ordinary["skills"]!.AsArray().Single(s => Number(s!, "skill_id") == 400010101)!;
            Assert.Equal(2, Number(ordinarySkill, "skill_level"));
            var settledEconomy = await Economy();
            Assert.True(JsonNode.DeepEquals(response, await Ok(route, body)));
            Assert.Equal(settledEconomy, await Economy());
        }

        async Task AssertCurrentMissions()
        {
            var response = await Ok("mission/list");
            var totalWarMissionIds = missions.Missions.Where(m => m.Mode == GameplayMode.TotalWar).Select(m => m.MissionId).ToHashSet();
            var listed = response["missions"]!.AsObject().SelectMany(pair => pair.Value!.AsArray())
                .Where(m => totalWarMissionIds.Contains(checked((int)Number(m!, "mission_id"))))
                .Select(m => checked((int)Number(m!, "mission_id"))).Order().ToArray();
            var claimed = response["missions"]!.AsObject().SelectMany(pair => pair.Value!.AsArray())
                .Where(m => Number(m!, "status") == 3).Select(m => checked((int)Number(m!, "mission_id"))).ToHashSet();
            var expected = missions.Missions.Where(m => m.Mode == GameplayMode.TotalWar &&
                SpecializedGameplayMissionCatalog.IsAvailable(m, options, clock.Now) &&
                SpecializedGameplayMissionCatalog.IsForTotalWar(m, definition) &&
                (m.PrerequisiteMissionId is not int prior || claimed.Contains(prior))).Select(m => m.MissionId).Order().ToArray();
            Assert.NotEmpty(expected);
            Assert.Equal(expected, listed);
            foreach (var id in listed)
            {
                var mission = missions.Missions.Single(m => m.MissionId == id);
                Assert.True(SpecializedGameplayMissionCatalog.IsForTotalWar(mission, definition));
                Assert.All(mission.Rewards.Where(r => r.AnyType == 1032), r => Assert.Equal(definition.EventGroupId, r.AnyId));
                Assert.All(mission.Rewards.Where(r => r.AnyType == 1033), r => Assert.Equal(period, r.AnyId));
            }
        }

        async Task AssertRankings(int eventPhase)
        {
            var body = new JsonObject { ["totalwar_id"] = period, ["event_phase"] = eventPhase,
                ["last_viewed_time"] = "", ["rank_top"] = 1, ["rank_bottom"] = 10, ["is_self_record"] = 1 };
            foreach (var kind in new[] { "high_score", "total_score" })
            {
                var response = await Ok($"totalwar/{kind}_ranking_list", body);
                var ranking = response[kind + "_ranking"]!;
                AssertNumericStrings(ranking, "record_num", "overflow_record_num");
                var record = ranking["records"]!.AsArray().Single(r => Number(r!, "user_id") == session.Id)!;
                Assert.Equal(1, Number(record, "rank"));
                AssertNumericStrings(record["score"]!, "chunk_36_25", "chunk_24_13", "chunk_12_1");
                Assert.Equal(0, Number(record["score"]!, "chunk_36_25"));
                Assert.Equal(0, Number(record["score"]!, "chunk_24_13"));
                var publishedPhases = phases.Where(p => p.EventPhase <= eventPhase).ToArray();
                var expectedScore = kind == "high_score"
                    ? publishedPhases.Max(p => p.StageIds.Count) * 15000000L
                    : publishedPhases.Sum(p => p.StageIds.Count) * 2 * 15000000L;
                Assert.Equal(expectedScore, Number(record["score"]!, "chunk_12_1"));
                var detailBody = body.DeepClone().AsObject();
                detailBody.Remove("is_self_record");
                var detail = await Ok($"totalwar/{kind}_ranking_detail", detailBody);
                Assert.NotEmpty(detail["ranking_user_infos"]!.AsArray());
                if (kind == "high_score")
                {
                    var self = detail["high_score_ranking"]!["records"]!.AsArray().Single(r => Number(r!, "user_id") == session.Id)!;
                    Assert.NotEmpty(self["deck_infos"]!.AsArray());
                    foreach (var deck in self["deck_infos"]!.AsArray()) AssertDeck(deck!);
                }
            }
        }

        async Task<JsonObject> Ok(string route, JsonObject? body = null, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key,
                body ?? new JsonObject(), session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, route + ": " + response.Envelope["error"]?.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    private static JsonObject Identity(int period, int phase, int? stage = null)
    {
        var body = new JsonObject { ["totalwar_id"] = period, ["event_phase"] = phase };
        if (stage.HasValue) body["stage_id"] = stage.Value;
        return body;
    }

    private static void AssertStageDeck(JsonNode row, int period, int phase, int stage)
    {
        AssertNumericStrings(row, "totalwar_id", "event_phase", "stage_id", "deck_type");
        Assert.Equal(period, Number(row, "totalwar_id"));
        Assert.Equal(phase, Number(row, "event_phase"));
        Assert.Equal(stage, Number(row, "stage_id"));
        AssertNumericStrings(row["score"]!, "chunk_36_25", "chunk_24_13", "chunk_12_1");
        AssertNumericStrings(row["result_info"]!, "boss_level", "remaining_time_limit", "mvp_unit_id");
        AssertNumericStrings(row["reward_info"]!, "drop_box_rank", "drop_box_num", "boost_drop_box_num");
        AssertDeck(row["deck"]!);
    }

    private static void AssertDeck(JsonNode deck)
    {
        AssertNumericStrings(deck, "deck_id", "strength", "effective_boosted_strength");
        Assert.True(deck.AsObject().ContainsKey("auto_settings"));
        Assert.NotEmpty(deck["positions"]!.AsArray());
        foreach (var position in deck["positions"]!.AsArray())
        {
            AssertNumericStrings(position!, "pos", "unit_id", "level", "rank", "promotion_level",
                "skill_max_step", "equipment_slot_num", "synonym_max_hp", "synonym_attack");
            Assert.True(position!.AsObject().ContainsKey("mercenary"));
            foreach (var skill in position["skills"]!.AsArray()) AssertNumericStrings(skill!, "slot", "id", "level");
            foreach (var synonym in position["synonyms"]!.AsArray()) AssertNumericStrings(synonym!, "slot", "level", "max_hp", "attack", "synonym_id");
            foreach (var equipment in position["equipments"]!.AsArray())
            {
                AssertNumericStrings(equipment!, "slot", "auth_id", "equipment_id", "level", "extended_count");
                AssertNumericStrings(equipment!["additional_parameters"]!, "max_hp", "attack");
                Assert.Empty(equipment["skills"]!.AsArray());
            }
        }
    }

    private static void AssertPiece(JsonNode piece, int period)
    {
        AssertNumericStrings(piece, "auth_id", "totalwar_id", "status", "is_locked", "is_in_kaleidoscope",
            "totalwar_piece_element_id", "rarity", "cost", "totalwar_piece_effect_id", "effect_size", "effect_value", "assessment_score");
        Assert.Equal(period, Number(piece, "totalwar_id"));
    }

    private static void AssertNumericStrings(JsonNode row, params string[] fields)
    {
        foreach (var field in fields) _ = Number(row, field);
    }

    private static long Number(JsonNode row, string field)
    {
        var value = Assert.IsAssignableFrom<JsonValue>(row[field]);
        Assert.True(value.TryGetValue<string>(out var text), $"{field} must be a native numeric string: {value}");
        Assert.True(long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number), $"{field}: {text}");
        return number;
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = StartsAtUtc;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
