using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinRescueTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeStageZeroCompletesAllDeepRuinCommissionsWithRequesterRewardsAndBothLoginStates(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            Enable(builder);
            // Exercise all ruins in one isolated day without consuming the
            // unrelated production daily borrowing quota in this fixture.
            builder.UseSetting("Mercenary:EnableDailyBorrowLimit", "false");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient(), clientVersion: 221);
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var lender = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Seed(scope, owner);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES" +
            "(@user_id,301,5,50),(@user_id,401,5,50),(@user_id,501,5,50);", owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_decks(user_id,deck_id) SELECT @user_id,id " +
            "FROM generate_series(2,7)id ON CONFLICT DO NOTHING;", owner.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,12001,5,50);", lender.Id);
        await PostgresGameplayMercenaryTests.Save(factory.Services, lender, 12001);
        await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) " +
            $"VALUES({Math.Min(owner.Id,lender.Id)},{Math.Max(owner.Id,lender.Id)},TRUE,'friend-relationships-local/v1');", owner.Id);
        var sequence = 0;
        async Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, user.Key, body,
                user.UserId, user.Token, user.SessionId, operationId: operation ?? "fullflow-" + ++sequence);
            Assert.True(response.StatusCode == System.Net.HttpStatusCode.OK, route + " " + response.Envelope.ToJsonString());
            Assert.True(response.Envelope["error"] is null, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, user.Key);
        }
        var initialPreload = await Run(owner, "user/preload", new());
        Assert.True(initialPreload.ContainsKey("running_user_ruins"),
            "Preload keys: " + string.Join(",", initialPreload.Select(field => field.Key)));
        var missing = await protocol.PostEncryptedAsync(prefix + "/rescue/battle_start", helper.Key,
            new() { ["stage_id"] = 0, ["deck_id"] = 1 }, helper.UserId, helper.Token, helper.SessionId);
        Assert.Equal("rescue_request_missing", missing.Envelope["error"]!["code"]!.ToString());
        var targets = NativeRescueRequestSettingCatalog.Instance.PublishedSettings(false, true)
            .Where(row => row.BattleCategory == 3 && row.LevelMin <= 51 && row.LevelMax >= 51 &&
                factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>().IsDeep(row.BattleId, 51)).ToArray();
        Assert.Equal(16, targets.Length);
        var ordinal = 0;
        foreach (var target in targets)
        {
            ordinal++;
            var post = Post(51); post["target_battle_id"] = target.BattleId; post["target_event_id"] = target.EventId;
            var posted = await Run(owner, "rescue/post_request", post);
            var auth = posted["auth_id"]!.ToString();
            var identity = new JsonObject { ["auth_id"] = auth };
            var defaultBoard = await Run(helper, "rescue/acceptable_request_list", new()
            {
                ["target_event_id"] = 1, ["target_battle_category"] = 1,
                ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(1,2),
                    ["rescue_request_setting_ids"] = new JsonArray() }
            });
            Assert.Equal(auth, Assert.Single(defaultBoard["rescue_requests"]!.AsArray())!["auth_id"]!.ToString());
            if (ordinal == 1)
            {
                var ordinary = NativeRescueRequestSettingCatalog.Instance.Settings.First(row => row.BattleCategory == 1 &&
                    !NativeRescueRequestSettingCatalog.CompatibilityInstance.Settings.Any(local => local.EventId == row.EventId));
                await scope.ExecuteAsync($"INSERT INTO player_rescue_requests(rescue_code,native_rescue_code,requester_user_id," +
                    "target_event_id,target_battle_category,target_battle_id,target_battle_level,public_type,rescue_battle_type," +
                    "status,requester_snapshot,created_at,updated_at) SELECT '888888882','888888882',requester_user_id," +
                    $"{ordinary.EventId},1,{ordinary.BattleId},0,1,2,0,requester_snapshot,NOW(),NOW() " +
                    $"FROM player_rescue_requests WHERE auth_id={auth};", owner.Id);
                var mixedFilter = new JsonObject
                {
                    ["target_event_id"] = ordinary.EventId, ["target_battle_category"] = 1,
                    ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(1, 2),
                        ["rescue_request_setting_ids"] = new JsonArray() }
                };
                var mixed = await Run(helper, "rescue/acceptable_request_list", mixedFilter);
                Assert.Equal(2, mixed["rescue_requests"]!.AsArray().Count);
                Assert.Single(mixed["rescue_requests"]!.AsArray(), row => row!["target_battle_category"]!.ToString() == "1");
                Assert.Single(mixed["rescue_requests"]!.AsArray(), row => row!["auth_id"]!.ToString() == auth);
                var legacy = new ProtocolTestClient(factory.CreateClient(), clientVersion: 219);
                var response = await legacy.PostEncryptedAsync(prefix + "/rescue/acceptable_request_list", helper.Key,
                    mixedFilter, helper.UserId, helper.Token, helper.SessionId);
                var oldBoard = legacy.DecryptResponseBody(response, helper.Key);
                Assert.Equal("1", Assert.Single(oldBoard["rescue_requests"]!.AsArray())!["target_battle_category"]!.ToString());
                await Run(owner, "rescue/cancel_request", new() { ["rescue_code"] = "888888882" });
            }
            var list = await Run(helper, "rescue/acceptable_request_list", new()
            {
                ["target_event_id"] = target.BattleId <= 6 ? 0 : 9_000_001 + target.BattleId * 10,
                ["target_battle_category"] = 3,
                ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(2),
                    ["rescue_request_setting_ids"] = new JsonArray(target.Id) }
            });
            Assert.Equal(auth, Assert.Single(list["rescue_requests"]!.AsArray())!["auth_id"]!.ToString());
            await Run(helper, "rescue/accept", identity);
            if (ordinal == 1)
            {
                var foreign = await protocol.PostEncryptedAsync(prefix + "/rescue/battle_start", lender.Key,
                    new() { ["auth_id"] = auth, ["stage_id"] = 0, ["deck_id"] = 1 },
                    lender.UserId, lender.Token, lender.SessionId);
                Assert.Equal("rescue_battle_unavailable", foreign.Envelope["error"]!["code"]!.ToString());
            }
            JsonObject? guest = null;
            if (ordinal % 2 == 0)
            {
                var supports = await Run(helper, "rescue/mercenary_list_for_accept", new());
                var support = supports["mercenaries"]!.AsArray().OfType<JsonObject>()
                    .Single(row => row["mercenary_info"]!["unit_id"]!.ToString() == "12001");
                guest = new JsonObject { ["deck_id"] = 1, ["pos"] = 6,
                    ["auth_id"] = support["auth_id"]!.DeepClone(), ["mercenary_id"] = support["mercenary_id"]!.DeepClone() };
            }
            var nativeDecks = NativeRuinDecks(target.BattleId);
            var saveBody = new JsonObject { ["decks"] = nativeDecks.DeepClone(), ["is_not_recalculate"] = false };
            if (guest is not null) saveBody["mercenary"] = guest.DeepClone();
            var saved = await Run(helper, "rescue/save_decks", saveBody);
            AssertNativeTimelines(saved["decks"]!.AsArray());
            var startBody = new JsonObject { ["stage_id"] = 0, ["deck_id"] = 1, ["prologue_unit_id"] = 201,
                ["decks"] = nativeDecks.DeepClone() };
            if (guest is not null) startBody["mercenary"] = guest.DeepClone();
            var startOperation = "native-start-" + ordinal;
            var opening = await Run(helper, "rescue/battle_start", startBody, startOperation);
            Assert.Equal(auth, opening["auth_id"]!.ToString());
            Assert.Equal("201", opening["prologues"]!["ally"]!["unit_id"]!.ToString());
            Assert.True(JsonNode.DeepEquals(opening, await Run(helper, "rescue/battle_start", startBody, startOperation)));
            var activeHome = await Run(helper, "user/home", new());
            Assert.Equal("30", activeHome["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!["status"]!.ToString());
            Assert.Equal(auth, activeHome["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!["request_auth_id"]!.ToString());
            if (ordinal is 1 or 8 or 16)
            {
                owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix, owner.Uuid);
                helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
                var resumed = await Run(helper, "rescue/battle_start", startBody);
                Assert.Equal(opening["battle_id"]!.ToString(), resumed["battle_id"]!.ToString());
                Assert.True(JsonNode.DeepEquals(opening["prologues"], resumed["prologues"]));
            }
            var resultUnits = new JsonArray(NativeOwnedUnitIds.Select((unit, index) => (JsonNode)new JsonObject
                { ["pos"] = index + 1, ["unit_id"] = unit, ["hp"] = 100, ["life"] = 1 }).ToArray());
            if (guest is not null) resultUnits.Add(new JsonObject { ["pos"] = 6, ["unit_id"] = 12001, ["hp"] = 100, ["life"] = 1 });
            var finishBody = new JsonObject { ["battle_result_type"] = 1, ["rescue_result_type"] = 1, ["units"] = resultUnits,
                ["summoned_units"] = new JsonArray(), ["boss_info"] = new JsonObject() };
            var finishOperation = "native-finish-" + ordinal;
            var victory = await Run(helper, "rescue/battle_finish", finishBody, finishOperation);
            Assert.Equal("1", victory["rescue_result_type"]!.ToString());
            Assert.True(JsonNode.DeepEquals(victory, await Run(helper, "rescue/battle_finish", finishBody, finishOperation)));
            Assert.Equal(51, await scope.ScalarAsync($"SELECT max_level FROM player_ruin_progress WHERE user_id=@user_id AND ruin_id={target.BattleId};", owner.Id));
            Assert.Equal(51, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id AND ruin_id={target.BattleId};", owner.Id));
            Assert.Equal(5, await scope.ScalarAsync($"SELECT jsonb_array_length(deck_json->'units') FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id={target.BattleId};", owner.Id));
            for (var index = 0; index < NativeOwnedUnitIds.Length; index++)
                Assert.Equal(NativeOwnedUnitIds[index], await scope.ScalarAsync($"SELECT (deck_json->'units'->{index}->>'unit_id')::bigint FROM player_ruin_explorations WHERE user_id=@user_id AND ruin_id={target.BattleId};", owner.Id));
            var catalog = factory.Services.GetRequiredService<RecoveredRuinExplorationCatalog>();
            var expectedGrants = RuinSynonymRewardPolicy.WithSlotUnlockItems(Enumerable.Range(1,51)
                .SelectMany(level => catalog.Resolve(target.BattleId,level).FirstRewards).ToArray())
                .GroupBy(grant => (grant.AssortmentType, grant.AssetId));
            foreach (var grants in expectedGrants)
                Assert.Equal(grants.Sum(grant => grant.Delta), await scope.ScalarAsync(
                    $"SELECT COALESCE(SUM(delta),0) FROM player_asset_ledger WHERE user_id=@user_id " +
                    $"AND source_kind='ruin' AND source_id={target.BattleId} " +
                    $"AND assortment_type={grants.Key.AssortmentType} AND asset_id={grants.Key.AssetId};", owner.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_progress WHERE user_id=@user_id;", helper.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id;", helper.Id));
            Assert.Equal(1, await scope.ScalarAsync($"SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND snapshot->>'rescue_auth_id'='{auth}' AND result_type=1 AND exploration_started_at IS NOT NULL;", owner.Id));
            Assert.Equal(ordinal, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester' AND assortment_type=1002 AND amount=500 AND state='pending';", owner.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", owner.Id));
            var result = await Run(owner, "rescue/request_result_list", identity);
            var clear = Assert.Single(result["rescue_results"]!.AsArray())!;
            Assert.Equal(auth, clear["request_auth_id"]!.ToString());
            AssertNativeTimelines(clear["deck_info"]!["decks"]!.AsArray(), 1);
            Assert.All(clear["deck_info"]!["decks"]!.AsArray(), deck => Assert.Equal(9, deck!["positions"]!.AsArray().Count));
            var pendingHome = await Run(helper, "user/home", new());
            Assert.Equal("51", pendingHome["suspended_rescue_accept_info"]!["user_rescue_accept_status"]!["status"]!.ToString());
            var commit = await Run(helper, "rescue/commit_rescue_result", new(), "native-commit-" + ordinal);
            Assert.Equal("1", commit["reward_committed"]!.ToString());
            Assert.True(JsonNode.DeepEquals(commit, await Run(helper, "rescue/commit_rescue_result", new(), "native-commit-" + ordinal)));
            await Run(helper, "rescue/commit_rescue_result", identity);
            Assert.Equal(Math.Min(ordinal, 3) * 100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
            var ownerState = await Run(owner, "rescue/requested_request_detail", new() { ["auth_ids"] = new JsonArray(auth) });
            Assert.Equal("50", Assert.Single(ownerState["rescue_requests"]!.AsArray())!["status"]!.ToString());
            var helperHome = await Run(helper, "user/home", new());
            Assert.Null(helperHome["suspended_rescue_accept_info"]);
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));
        }
        owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix, owner.Uuid);
        helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix, helper.Uuid);
        var ownerPreload = await Run(owner, "user/preload", new());
        Assert.Equal(16, ownerPreload["running_user_ruins"]!.AsArray().Count);
        Assert.Null((await Run(helper, "user/home", new()))["suspended_rescue_accept_info"]);
        Assert.Equal(816, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_first_reward_claims WHERE user_id=@user_id;", owner.Id));
        Assert.Equal(8, await scope.ScalarAsync("SELECT COUNT(*) FROM mercenary_gameplay_uses WHERE borrower_user_id=@user_id AND mode='ruin' AND settled_at IS NOT NULL;", owner.Id));
        var now = DateTimeOffset.UtcNow;
        var gifts = await factory.Services.GetRequiredService<IPresentboxStore>()
            .ListAsync(owner.Id, 0, false, "requester-deep-gifts", now, default);
        var rewards = gifts.Items.Where(gift => gift.SourceKind == "rescue_requester").ToArray();
        Assert.Equal(16, rewards.Length);
        var receiveBody = new JsonObject
        {
            ["slots"] = new JsonArray(rewards.Select(gift => JsonValue.Create(gift.SlotId)).ToArray()),
            ["posted_time_latest"] = PresentboxPolicy.FormatProtocolTime(now)
        };
        var received = await Run(owner, "presentbox/receive", receiveBody, "claim-deep-gifts");
        Assert.Equal(16, received["received_slots"]!.AsArray().Count);
        Assert.True(JsonNode.DeepEquals(received, await Run(owner, "presentbox/receive", receiveBody, "claim-deep-gifts")));
        await Run(owner, "presentbox/receive", receiveBody);
        Assert.Equal(8000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1002 AND asset_id=0;", owner.Id));
        Assert.Equal(16, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester' AND state='received';", owner.Id));
    }

    private static readonly int[] NativeOwnedUnitIds = [201, 101, 301, 401, 501];

    private static JsonArray NativeRuinDecks(int ruin) => new(new JsonObject
    {
        ["deck_id"] = 1, ["ruin_id"] = ruin,
        ["auto_settings"] = new JsonObject
        {
            ["auto_loop_start"] = 1, ["auto_loop_end"] = 6, ["auto_timeline_skip_setting"] = 0,
            ["auto_timeline"] = new JsonArray(Enumerable.Range(1,24).Select(id => (JsonNode)new JsonObject
            { ["id"] = id, ["pos"] = id <= 6 ? id : 0, ["auto_setting"] = id <= 6 ? 14 : 10 }).ToArray())
        },
        ["positions"] = new JsonArray(Enumerable.Range(1,6).Select(pos => (JsonNode)new JsonObject
        {
            ["pos"] = pos, ["unit_id"] = pos <= NativeOwnedUnitIds.Length ? NativeOwnedUnitIds[pos - 1] : 0,
            ["equipments"] = new JsonArray(Enumerable.Range(1,4).Select(slot => (JsonNode)new JsonObject
            { ["slot"] = slot, ["auth_id"] = 0 }).ToArray())
        }).ToArray())
    });
}
