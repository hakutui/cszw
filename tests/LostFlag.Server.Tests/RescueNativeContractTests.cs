using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueNativeContractTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeAcceptDetailBattleAndEmptyCommitPersistWithReplay(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var publicationStart = DateTimeOffset.UtcNow.AddDays(-1);
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", publicationStart.ToString("O"));
            builder.UseSetting("GameplayPublication:EndsAtUtc", publicationStart.AddMonths(1).ToString("O"));
            builder.UseSetting("GameplayPublication:EnableRescue", "true");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var profileFlow = factory.Services.GetRequiredService<RescueFlowService>();
        var emptyProfile = await profileFlow.ReadProfileAsync(requester.Id, CancellationToken.None);
        Assert.Equal(string.Empty, emptyProfile["last_reward_received_time"]!.GetValue<string>());
        Assert.Equal(string.Empty, emptyProfile["last_requested_time"]!.GetValue<string>());
        await SeedDeckAsync(scope, requester);
        var posted = await PostOkAsync(protocol, prefix, requester, "post_request", PostBody(), "post");
        var requestedProfile = await profileFlow.ReadProfileAsync(requester.Id, CancellationToken.None);
        Assert.True(ProtocolTime.TryParse(requestedProfile["last_requested_time"]!.GetValue<string>(), out _));
        Assert.Equal("1", requestedProfile["requested_count"]!.GetValue<string>());
        Assert.Equal(string.Empty, requestedProfile["last_reward_received_time"]!.GetValue<string>());
        var auth = posted["auth_id"]!.GetValue<string>();
        Assert.Equal("10", posted["rescue_request"]!["status"]!.GetValue<string>());
        var identity = NativeIdentity(requester, auth);

        var available = await PostOkAsync(protocol, prefix, helper, "search_request",
            new JsonObject { ["rescue_code"] = posted["rescue_code"]!.DeepClone() });
        var avatar = Assert.Single(available["request_user_infos"]!.AsArray())!;
        Assert.Equal(posted["rescue_request"]!["favorite_unit_id"]!.ToString(), avatar["favorite_unit_id"]!.ToString());
        Assert.NotEqual("0", avatar["favorite_unit_id"]!.ToString());
        Assert.NotNull(avatar["is_view_promotion"]);

        var accepted = await PostOkAsync(protocol, prefix, helper, "accept", identity, "accept");
        Assert.Equal("20", accepted["status"]!.GetValue<string>());
        Assert.Equal(requester.UserId, accepted["request_user_info"]!["user_id"]!.GetValue<string>());
        Assert.Equal("1", accepted["request_info"]!["public_type"]!.GetValue<string>());
        var detail = await PostOkAsync(protocol, prefix, helper, "accepted_request_detail", identity);
        Assert.Equal(auth, detail["rescue_request"]!["auth_id"]!.GetValue<string>());
        var denied = await PostAsync(protocol, prefix, stranger, "accepted_request_detail", identity);
        AssertError(denied, "rescue_accepted_request_detail_not_captured");

        var start = new JsonObject { ["stage_id"] = 2001, ["deck_id"] = 1 };
        var starts = await Task.WhenAll(
            PostOkAsync(protocol, prefix, helper, "battle_start", start, "start"),
            PostOkAsync(protocol, prefix, helper, "battle_start", start, "start"));
        Assert.Equal(starts[0].ToJsonString(), starts[1].ToJsonString());
        Assert.Equal(auth, starts[0]["auth_id"]!.GetValue<string>());
        var finished = await PostOkAsync(protocol, prefix, helper, "battle_finish",
            new JsonObject { ["battle_result_type"] = 1, ["units"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["hp"] = 1, ["life"] = 1 }), ["summoned_units"] = new JsonArray(), ["boss_info"] = new JsonObject() }, "finish");
        Assert.Equal(auth, finished["auth_id"]!.GetValue<string>());
        Assert.Equal("1", finished["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "90")!["data"]![0]!["count"]!.ToString());
        var committed = await PostOkAsync(protocol, prefix, helper, "commit_rescue_result", new JsonObject(), "commit");
        Assert.Equal("0", committed["notifications"]!.AsArray().Single(row => row!["type"]!.ToString() == "90")!["data"]![0]!["count"]!.ToString());
        var replay = await PostOkAsync(protocol, prefix, helper, "commit_rescue_result", new JsonObject(), "commit");
        Assert.Equal(committed.ToJsonString(), replay.ToJsonString());
        var rewardedProfile = committed["user_rescue_status"]!.AsObject();
        Assert.True(ProtocolTime.TryParse(rewardedProfile["last_reward_received_time"]!.GetValue<string>(), out _));
        Assert.Equal("1", rewardedProfile["reward_received_count"]!.GetValue<string>());
        Assert.Equal(string.Empty, rewardedProfile["last_requested_time"]!.GetValue<string>());
        Assert.Equal("1", committed["reward_accept_point"]!.GetValue<string>());
        Assert.Equal(1L, await scope.ScalarAsync("SELECT accept_point FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        Assert.Equal("1040", committed["rewards"]![0]!["any_type"]!.GetValue<string>());
        Assert.Equal("100", committed["rewards"]![0]!["any_num"]!.GetValue<string>());
        Assert.Equal(100L, await scope.ScalarAsync("SELECT rescue_point FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        var assets = factory.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        Assert.Equal(100L, (await assets.GetAssetsAsync(helper.Id, CancellationToken.None)).RescuePoint);
        var unrelatedGrant = await assets.TransactAsync(new PlayerAssetTransactionCommand(
            helper.Id, "rescue-point-preservation", "rescue-point-preservation-v1", "test", 1,
            [new PlayerAssetMutation(2201, 30000006, 1)], "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, unrelatedGrant.Status);
        Assert.Equal(100L, unrelatedGrant.AfterAssets.RescuePoint);
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/commit_rescue_result';", helper.Id));
        var alreadyCommitted = await PostOkAsync(protocol, prefix, helper, "commit_rescue_result", new JsonObject { ["auth_id"] = auth }, "commit-again");
        Assert.Equal("0", alreadyCommitted["reward_accept_point"]!.GetValue<string>());
        Assert.Equal(100L, await scope.ScalarAsync("SELECT rescue_point FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));

        var relogged = await MercenarySupportTestScope.LoginAsync(protocol, prefix, requester.Uuid);
        var persisted = await PostOkAsync(protocol, prefix, relogged, "requested_request_detail", new JsonObject { ["auth_ids"] = new JsonArray(auth) });
        Assert.Equal("50", persisted["rescue_requests"]![0]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task EmptyCancelReopensOnlyCallersAcceptedRequestAndAllowsReaccept()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = CreateFlow(scope);
        var auth = (await ExecuteAsync(flow, requester, "post_request", PostBody(), "post"))["auth_id"]!.GetValue<string>();
        await ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, auth), "accept");
        var missing = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, stranger, "cancel_accept", new JsonObject(), "cancel"));
        Assert.Equal("rescue_request_missing", missing.Code);
        var cancelled = await ExecuteAsync(flow, helper, "cancel_accept", new JsonObject(), "cancel");
        Assert.Empty(cancelled);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE accepted_user_id=@user_id;", helper.Id));
        var accepted = await ExecuteAsync(flow, stranger, "accept", NativeIdentity(requester, auth), "accept");
        Assert.Equal("20", accepted["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task RequestedDetailsPreserveOrderDuplicatesAndOwnership()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = CreateFlow(scope);
        async Task<string> SeedRequestAsync(long userId, string code) {
            await scope.ExecuteAsync($"""
                INSERT INTO player_rescue_requests
                    (rescue_code,requester_user_id,target_event_id,target_battle_category,target_battle_id,
                     target_battle_level,public_type,rescue_battle_type,status,requester_snapshot,created_at,updated_at)
                VALUES ('{code}',{userId},1,1,2001,3,1,2,0,jsonb_build_object(),CURRENT_TIMESTAMP,CURRENT_TIMESTAMP);
            """, userId);
            return (await scope.ScalarAsync($"SELECT auth_id FROM player_rescue_requests WHERE rescue_code='{code}' AND requester_user_id=@user_id;", userId)).ToString(CultureInfo.InvariantCulture);
        }
        var firstId = await SeedRequestAsync(requester.Id, $"first-{Guid.NewGuid():N}");
        var secondId = await SeedRequestAsync(requester.Id, $"second-{Guid.NewGuid():N}");
        var other = await SeedRequestAsync(stranger.Id, $"other-{Guid.NewGuid():N}");

        var list = (await ExecuteAsync(flow, requester, "request_list", new JsonObject()))["rescue_requests"]!.AsArray();
        Assert.Equal(new[] { secondId, firstId }, list.Select(row => row!["auth_id"]!.GetValue<string>()));
        var details = (await ExecuteAsync(flow, requester, "requested_request_detail", new JsonObject
        {
            ["auth_ids"] = new JsonArray(secondId, other, "0", firstId, secondId)
        }))["rescue_requests"]!.AsArray();
        Assert.Equal(new[] { secondId, firstId, secondId }, details.Select(row => row!["auth_id"]!.GetValue<string>()));
        Assert.Empty((await ExecuteAsync(flow, requester, "requested_request_detail", new JsonObject { ["auth_ids"] = new JsonArray() }))["rescue_requests"]!.AsArray());
        var invalid = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, requester, "requested_request_detail", new JsonObject { ["auth_ids"] = new JsonArray(-1) }));
        Assert.Equal("invalid_requested_request_detail_body", invalid.Code);

        await ExecuteAsync(flow, requester, "cancel_request", new JsonObject { ["auth_id"] = firstId }, "cancel-first");
        var remaining = (await ExecuteAsync(flow, requester, "request_list", new JsonObject()))["rescue_requests"]!.AsArray();
        Assert.Equal(secondId, Assert.Single(remaining)!["auth_id"]!.GetValue<string>());
        var cancelled = (await ExecuteAsync(flow, requester, "requested_request_detail", new JsonObject { ["auth_ids"] = new JsonArray(firstId) }))["rescue_requests"]!.AsArray();
        Assert.Equal("5", Assert.Single(cancelled)!["database_status"]!.GetValue<string>());
    }

    [Fact]
    public async Task NativeIdentityAndFiltersRejectMismatchesAndEnforceFriendVisibility()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = CreateFlow(scope);
        var auth = (await ExecuteAsync(flow, requester, "post_request", PostBody(publicType: 2), "friend-post"))["auth_id"]!.GetValue<string>();
        var mismatch = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "accept", NativeIdentity(helper, auth), "bad-identity"));
        Assert.Equal("rescue_request_identity_mismatch", mismatch.Code);
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, auth), "not-friend"));
        Assert.Equal("rescue_request_unavailable", denied.Code);
        Assert.Empty((await ExecuteAsync(flow, helper, "acceptable_request_list", FilterBody(1, 1, 2)))["rescue_requests"]!.AsArray());
        var low = Math.Min(requester.Id, helper.Id).ToString(CultureInfo.InvariantCulture);
        var high = Math.Max(requester.Id, helper.Id).ToString(CultureInfo.InvariantCulture);
        await scope.ExecuteAsync($"INSERT INTO friend_relationships(low_user_id,high_user_id,is_friend,revision) VALUES({low},{high},TRUE,'friend-relationships-local/v1');", requester.Id);
        Assert.Single((await ExecuteAsync(flow, helper, "acceptable_request_list", FilterBody(1, 1, 2)))["rescue_requests"]!.AsArray());
        Assert.Empty((await ExecuteAsync(flow, helper, "acceptable_request_list", FilterBody(0, 1, 2)))["rescue_requests"]!.AsArray());
        Assert.Empty((await ExecuteAsync(flow, helper, "acceptable_request_list", FilterBody(1, 3, 2)))["rescue_requests"]!.AsArray());
        Assert.Empty((await ExecuteAsync(flow, helper, "acceptable_request_list", FilterBody(1, 1, 1)))["rescue_requests"]!.AsArray());
        var invalid = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "acceptable_request_list", FilterBody(-1, 1, 2)));
        Assert.Equal("invalid_rescue_acceptable_request_list_body", invalid.Code);
        var accepted = await ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, auth), "accept");
        Assert.Equal("20", accepted["status"]!.GetValue<string>());
        var second = (await ExecuteAsync(flow, requester, "post_request", PostBody(), "second"))["auth_id"]!.GetValue<string>();
        var busy = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, second), "second-accept"));
        Assert.Equal("rescue_accept_in_progress", busy.Code);
    }

    [Fact]
    public async Task NestedNativeRescueIdentityIsAuthorizedAndFailureCommitAwardsNoPoints()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = CreateFlow(scope);
        await SeedDeckAsync(scope, requester);
        var auth = (await ExecuteAsync(flow, requester, "post_request", PostBody(), "post"))["auth_id"]!.GetValue<string>();
        await ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, auth), "accept");
        var start = new JsonObject { ["stage_id"] = 2001, ["deck_id"] = 1, ["rescue_info"] = new JsonObject { ["request_auth_id"] = auth, ["accept_user_id"] = requester.UserId, ["is_assured"] = 0 } };
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "battle_start", start, "bad-start"));
        Assert.Equal("rescue_not_owner", denied.Code);
        start["rescue_info"]!["accept_user_id"] = helper.UserId;
        Assert.Equal(auth, (await ExecuteAsync(flow, helper, "battle_start", start, "start"))["auth_id"]!.GetValue<string>());
        await ExecuteAsync(flow, helper, "battle_finish", new JsonObject { ["rescue_info"] = start["rescue_info"]!.DeepClone(), ["rescue_result_type"] = 2, ["battle_result_type"] = 2 }, "finish");
        var committed = await ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "commit");
        Assert.Equal("0", committed["reward_accept_point"]!.GetValue<string>());
        Assert.Empty(committed["rewards"]!.AsArray());
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        var next = (await ExecuteAsync(flow, requester, "post_request", PostBody(), "next"))["auth_id"]!.GetValue<string>();
        await ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, next), "next-accept");
    }

    [Fact]
    public async Task FirstStageRewardRollsBackThenConcurrentReportsGrantOnceAcrossRequestsAndEvents()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedDeckAsync(scope, requester);
        var flow = CreateFlow(scope);
        var auth = await CompleteAsync(flow, requester, helper, PostBody(), "first");
        await scope.ExecuteAsync("CREATE FUNCTION reject_rescue_balance() RETURNS trigger LANGUAGE plpgsql AS $$ BEGIN " +
            "IF NEW.assortment_type=1040 THEN RAISE EXCEPTION 'forced rollback'; END IF; RETURN NEW; END $$; " +
            "CREATE TRIGGER reject_rescue_balance BEFORE INSERT OR UPDATE ON player_asset_balances FOR EACH ROW EXECUTE FUNCTION reject_rescue_balance();", helper.Id);
        await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "rollback"));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='rollback';", helper.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_rescue_balance ON player_asset_balances; DROP FUNCTION reject_rescue_balance();", helper.Id);
        var commits = await Task.WhenAll(
            ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject { ["auth_id"] = auth }, "commit-a"),
            ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject { ["auth_id"] = auth }, "commit-b"));
        Assert.Equal(1, commits.Count(result => result["rewards"]!.AsArray().Count == 1));
        var anotherEvent = PostBody(); anotherEvent["target_event_id"] = 999;
        await CompleteAsync(flow, requester, helper, anotherEvent, "repeat");
        Assert.Empty((await ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "repeat-commit"))["rewards"]!.AsArray());
        Assert.Equal(100L, await scope.ScalarAsync("SELECT rescue_point FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(2L, await scope.ScalarAsync("SELECT accept_point FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(2L, await scope.ScalarAsync("SELECT total_rescue_count FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='rescue_stage';", helper.Id));
    }

    [Fact]
    public async Task BorrowedDeckContainsFrozenRequesterUnitsMirrorsAndAutoSettings()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var mirrors = await scope.SeedAsync(requester.Id);
        await SeedDeckAsync(scope, requester);
        await scope.ExecuteAsync("INSERT INTO player_deck_position_equipments(user_id,deck_id,pos,slot,equipment_auth_id) VALUES(@user_id,1,1,1,@auth_id);", requester.Id, mirrors[0]);
        await scope.ExecuteAsync("UPDATE player_units SET level=7 WHERE user_id=@user_id AND unit_id=101;", requester.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var auth = (await ExecuteAsync(flow, requester, "post_request", PostBody(), "post"))["auth_id"]!.GetValue<string>();
        await scope.ExecuteAsync("UPDATE player_units SET level=8 WHERE user_id=@user_id AND unit_id=101; " +
            "UPDATE player_equipments SET level=2 WHERE user_id=@user_id AND auth_id=@auth_id;", requester.Id, mirrors[0]);
        var accepted = await ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, auth), "accept");
        var unit = accepted["request_user_units"]!.AsArray().Single(row => row!["unit_id"]!.GetValue<string>() == "101")!;
        Assert.Equal("7", unit["level"]!.GetValue<string>());
        var borrowed = accepted["decks"]![0]!["positions"]![0]!;
        Assert.Equal("7", borrowed["level"]!.GetValue<string>());
        Assert.Equal("1", borrowed["equipments"]![0]!["level"]!.GetValue<string>());
        Assert.NotNull(borrowed["equipments"]![0]!["skills"]);
        Assert.Equal("0", borrowed["equipments"]![1]!["auth_id"]!.GetValue<string>());
        var auto = new JsonObject
        {
            ["auto_loop_start"] = 1, ["auto_loop_end"] = 24, ["auto_timeline_skip_setting"] = 0,
            ["auto_timeline"] = new JsonArray(Enumerable.Range(1, 24).Select(i => (JsonNode?)new JsonObject { ["id"] = i, ["pos"] = 1, ["auto_setting"] = 10 }).ToArray())
        };
        JsonObject SaveBody(int unitId) => new()
        {
            ["user_decks"] = new JsonArray(new JsonObject { ["deck_id"] = 1, ["ruin_id"] = 0, ["auto_settings"] = auto.DeepClone(),
                ["positions"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = unitId,
                    ["equipments"] = new JsonArray(new JsonObject { ["slot"] = 1, ["auth_id"] = mirrors[0] }) }) })
        };
        var rejected = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "save_decks", SaveBody(999999), "forged-deck"));
        Assert.Equal("rescue_borrowed_unit_unavailable", rejected.Code);
        var unknownMirror = SaveBody(101);
        unknownMirror["user_decks"]![0]!["positions"]![0]!["equipments"]![0]!["auth_id"] = int.MaxValue;
        var unknownMirrorError = await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "save_decks", unknownMirror, "forged-mirror"));
        Assert.Equal("rescue_borrowed_equipment_unavailable", unknownMirrorError.Code);
        var saved = await ExecuteAsync(flow, helper, "save_decks", SaveBody(101), "save-deck");
        var started = await ExecuteAsync(flow, helper, "battle_start", new JsonObject(), "start");
        Assert.True(JsonNode.DeepEquals(saved["decks"], started["decks"]));
        Assert.Equal(24, started["decks"]![0]!["auto_settings"]!["auto_timeline"]!.AsArray().Count);
        await ExecuteAsync(flow, helper, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }, "finish");
        await ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "report");
        var report = await ExecuteAsync(flow, requester, "request_result_list", new JsonObject { ["auth_id"] = auth });
        var displayed = report["rescue_results"]![0]!["deck_info"]!["decks"]!.AsArray();
        var expected = saved["decks"]!.DeepClone().AsArray();
        foreach (var deck in expected.OfType<JsonObject>())
        foreach (var position in deck["positions"]!.AsArray().OfType<JsonObject>())
        foreach (var gear in position["equipments"]!.AsArray().OfType<JsonObject>())
            if (gear["auth_id"]!.ToString() == "0")
                gear["additional_parameters"] = new JsonObject { ["max_hp"] = "0", ["attack"] = "0" };
        foreach (var deck in displayed.OfType<JsonObject>())
        {
            var positions = deck["positions"]!.AsArray();
            Assert.Equal(9, positions.Count);
            foreach (var empty in positions.OfType<JsonObject>().Where(p => p["unit_id"]!.ToString() == "0"))
            {
                Assert.Empty(empty["equipments"]!.AsArray());
                Assert.Equal("0", empty["level"]!.ToString());
            }
            deck["positions"] = new JsonArray(positions.OfType<JsonObject>()
                .Where(p => p["unit_id"]!.ToString() != "0").Select(p => p.DeepClone()).ToArray());
        }
        Assert.True(JsonNode.DeepEquals(expected, displayed));
        Assert.Equal(helper.UserId, report["accept_user_infos"]![0]!["user_id"]!.GetValue<string>());
    }

    private static async Task SeedDeckAsync(MercenarySupportTestScope scope, SupportTestSession requester)
    {
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,101) ON CONFLICT DO NOTHING; " +
            "INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1) ON CONFLICT DO NOTHING; " +
            "DELETE FROM player_deck_positions WHERE user_id=@user_id AND deck_id=1; " +
            "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101) ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=101;", requester.Id);
    }

    private static async Task<string> CompleteAsync(RescueFlowService flow, SupportTestSession requester, SupportTestSession helper, JsonObject body, string operation)
    {
        var auth = (await ExecuteAsync(flow, requester, "post_request", body, operation + "-post"))["auth_id"]!.GetValue<string>();
        await ExecuteAsync(flow, helper, "accept", NativeIdentity(requester, auth), operation + "-accept");
        await ExecuteAsync(flow, helper, "battle_start", new JsonObject(), operation + "-start");
        await ExecuteAsync(flow, helper, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }, operation + "-finish");
        return auth;
    }

    private static RescueFlowService CreateFlow(MercenarySupportTestScope scope) => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Storage:Provider"] = "Postgres", ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build());

    private static Task<JsonObject> ExecuteAsync(RescueFlowService flow, SupportTestSession session, string route, JsonObject body, string? operation = null) =>
        flow.ExecuteAsync(session.StoreSession, route, body.DeepClone().AsObject(), operation, DateTimeOffset.UtcNow, CancellationToken.None);

    private static JsonObject PostBody(int publicType = 1) => new()
    {
        ["target_event_id"] = 1, ["target_battle_category"] = 1,
        ["target_battle_id"] = 2001, ["target_battle_level"] = 3, ["public_type"] = publicType
    };

    private static JsonObject NativeIdentity(SupportTestSession requester, string auth) => new()
    {
        ["request_auth_id"] = int.Parse(auth, CultureInfo.InvariantCulture), ["request_user_id"] = requester.Id
    };

    private static JsonObject FilterBody(int eventId, int category, int publicType) => new()
    {
        ["target_event_id"] = eventId, ["target_battle_category"] = category,
        ["filter_condition"] = new JsonObject { ["public_types"] = new JsonArray(publicType), ["rescue_request_setting_ids"] = new JsonArray() }
    };

    private static Task<ProtocolHttpResponse> PostAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session, string route, JsonObject body, string? operation = null) =>
        protocol.PostEncryptedAsync($"{prefix}/rescue/{route}", session.Key, body.DeepClone().AsObject(), session.UserId, session.Token, session.SessionId, operationId: operation);

    private static async Task<JsonObject> PostOkAsync(ProtocolTestClient protocol, string prefix, SupportTestSession session, string route, JsonObject body, string? operation = null)
    {
        var response = await PostAsync(protocol, prefix, session, route, body, operation);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static void AssertError(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }
}
