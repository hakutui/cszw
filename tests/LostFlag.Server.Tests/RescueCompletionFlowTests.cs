using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RescueCompletionFlowTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FailedOrdinaryAttemptCanEditAndRetryWithoutReplayingOldState(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedUnitAsync(scope, requester.Id);
        await scope.ExecuteAsync("INSERT INTO player_equipments(user_id,equipment_id,level,extended_count,got_at,updated_at) VALUES(@user_id,31001,1,0,CURRENT_TIMESTAMP,CURRENT_TIMESTAMP);", requester.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var posted = await ExecuteAsync(flow, requester, "post_request", new JsonObject
            { ["target_event_id"] = 1, ["target_battle_category"] = 1, ["target_battle_id"] = 2001, ["target_battle_level"] = 3 }, "retry-post");
        var identity = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET requester_snapshot=jsonb_set(requester_snapshot,'{equipments,0,additional_parameters}','{\"max_hp\":\"0\",\"attack\":\"0\"}'::jsonb) WHERE requester_user_id=@user_id; " +
            "UPDATE player_equipments SET level=50 WHERE user_id=@user_id;", requester.Id);
        var accepted = await ExecuteAsync(flow, helper, "accept", identity, "retry-accept");
        Assert.Equal("7456", accepted["request_user_equipments"]![0]!["additional_parameters"]!["max_hp"]!.GetValue<string>());
        await scope.ExecuteAsync("UPDATE player_operations SET response_json=jsonb_set(response_json::jsonb,'{request_user_equipments,0,additional_parameters}','{\"max_hp\":\"0\",\"attack\":\"0\"}'::jsonb)::text WHERE user_id=@user_id AND route='rescue/accept';", helper.Id);
        var oldReceipt = await ExecuteAsync(flow, helper, "accept", identity, "retry-accept");
        Assert.Equal("7456", oldReceipt["request_user_equipments"]![0]!["additional_parameters"]!["max_hp"]!.GetValue<string>());
        var startup = await flow.BuildStartupProjectionAsync(helper.Id, CancellationToken.None);
        Assert.Equal("7456", startup["suspended_rescue_accept_info"]!["request_user_equipments"]![0]!["additional_parameters"]!["max_hp"]!.GetValue<string>());
        Task<JsonObject> Call(string route, JsonObject body, string operation) =>
            PostAsync(protocol, helper, prefix + "/rescue/" + route, body, operation);
        var first = await Call("battle_start", new JsonObject { ["deck_id"] = 1 }, "retry-start-first");
        var edit = new JsonObject { ["decks"] = first["decks"]!.DeepClone() };
        edit["decks"]![0]!["positions"]![0]!["pos"] = 2;
        Assert.Equal("rescue_deck_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            ExecuteAsync(flow, helper, "save_decks", edit, "retry-active-edit"))).Code);
        var loss = new JsonObject { ["battle_result_type"] = 2 };
        var failed = await Call("battle_finish", loss, "retry-finish-loss");
        var invalidEdit = edit.DeepClone().AsObject();
        invalidEdit["decks"]![0]!["positions"]![0]!["unit_id"] = 999999;
        await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "save_decks", invalidEdit, "retry-invalid-edit"));
        Assert.Equal(4L, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE accepted_user_id=@user_id;", helper.Id));
        var edits = await Task.WhenAll(Call("save_decks", edit, "retry-edit"), Call("save_decks", edit, "retry-edit"));
        Assert.True(JsonNode.DeepEquals(edits[0], edits[1]));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE accepted_user_id=@user_id;", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE accepted_user_id=@user_id AND battle_id IS NULL AND result_json IS NULL AND completed_at IS NULL AND NOT acceptor_snapshot ? 'active_deck_id';", helper.Id));
        var second = await Call("battle_start", new JsonObject { ["deck_id"] = 1 }, "retry-start-second");
        Assert.NotEqual(first["battle_id"]!.GetValue<string>(), second["battle_id"]!.GetValue<string>());
        Assert.Equal("2", second["decks"]![0]!["positions"]![0]!["pos"]!.GetValue<string>());
        var replayedLoss = await Call("battle_finish", loss, "retry-finish-loss");
        // The endpoint refreshes inventory counts on every response; the frozen
        // result and operation receipt must still be the original failed attempt.
        Assert.Equal(failed["rescue_info"]!.ToJsonString(), replayedLoss["rescue_info"]!.ToJsonString());
        Assert.Equal("2", replayedLoss["rescue_result_type"]!.GetValue<string>());
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='rescue/battle_finish';", helper.Id));
        Assert.Equal(2L, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE accepted_user_id=@user_id;", helper.Id));
        await Call("battle_finish", new JsonObject { ["battle_result_type"] = 1, ["units"] = new JsonArray(
            new JsonObject { ["pos"] = 2, ["unit_id"] = 101, ["hp"] = 1 }), ["summoned_units"] = new JsonArray() }, "retry-finish-win");
        Assert.Equal("rescue_deck_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            ExecuteAsync(flow, helper, "save_decks", edit, "retry-success-edit"))).Code);
        var report = await Call("commit_rescue_result", new JsonObject(), "retry-report");
        Assert.True(JsonNode.DeepEquals(report, await Call("commit_rescue_result", new JsonObject(), "retry-report")));
        Assert.Equal(100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=1040;", helper.Id));
    }

    [Fact]
    public async Task RequesterGuaranteeRequiresReportedSuccessAndCopiedDeck()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedUnitAsync(scope, requester.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,201) ON CONFLICT DO NOTHING; " +
            "INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,2) ON CONFLICT DO NOTHING; " +
            "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,2,1,201) ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=201;", requester.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var posted = await ExecuteAsync(flow, requester, "post_request", new JsonObject
            { ["target_event_id"] = 1, ["target_battle_category"] = 1, ["target_battle_id"] = 2001, ["target_battle_level"] = 3 }, "post");
        var auth = posted["auth_id"]!.GetValue<string>();
        await ExecuteAsync(flow, helper, "accept", new JsonObject { ["auth_id"] = auth }, "accept");
        var started = await ExecuteAsync(flow, helper, "battle_start", new JsonObject { ["deck_id"] = 1 }, "start");
        var body = new JsonObject
        {
            ["deck"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["equipments"] = new JsonArray(), ["mercenary"] = null }),
            ["rescue_info"] = new JsonObject { ["request_auth_id"] = auth, ["accept_user_id"] = helper.UserId, ["is_assured"] = 1 }
        };
        Assert.Equal("rescue_requester_result_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(requester.Id, 2001, body, CancellationToken.None))).Code);
        await ExecuteAsync(flow, helper, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }, "finish");
        Assert.Equal("rescue_requester_result_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(requester.Id, 2001, body, CancellationToken.None))).Code);
        await ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "report");
        var identity = await flow.ValidateRequesterStartAsync(requester.Id, 2001, body, CancellationToken.None);
        Assert.NotNull(identity); Assert.True(identity.IsAssured);
        Assert.Equal(helper.Id, identity.AcceptUserId);
        Assert.Equal("rescue_requester_result_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(stranger.Id, 2001, body, CancellationToken.None))).Code);
        Assert.Equal("rescue_requester_result_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(requester.Id, 2002, body, CancellationToken.None))).Code);
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET target_battle_category=2 WHERE requester_user_id=@user_id;", requester.Id);
        Assert.Equal("rescue_requester_result_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(requester.Id, 2001, body, CancellationToken.None))).Code);
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET target_battle_category=1 WHERE requester_user_id=@user_id;", requester.Id);
        body["deck"]![0]!["unit_id"] = 201;
        Assert.Equal("rescue_requester_deck_mismatch", (await Assert.ThrowsAsync<ProtocolException>(() => flow.ValidateRequesterStartAsync(requester.Id, 2001, body, CancellationToken.None))).Code);
        Assert.Equal(100L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type<>1040;", helper.Id));
        Assert.NotNull(started["decks"]);
    }

    [Fact]
    public void FinishCannotCreateOrReplaceFrozenRescueIdentity()
    {
        var info = new JsonObject { ["rescue_info"] = new JsonObject { ["request_auth_id"] = 10, ["accept_user_id"] = 20, ["is_assured"] = 1 } };
        var ordinary = new[] { new BattleDeckPositionSnapshot(1, 101) };
        Assert.Equal("rescue_requester_ticket_mismatch", Assert.Throws<ProtocolException>(() => RescueFlowService.ValidateRequesterFinish(ordinary, info)).Code);
        var rescued = new[] { ordinary[0] with { RescueCompletion = new(10, 20, true) } };
        Assert.True(RescueFlowService.ValidateRequesterFinish(rescued, info));
        info["rescue_info"]!["accept_user_id"] = 21;
        Assert.Equal("rescue_requester_ticket_mismatch", Assert.Throws<ProtocolException>(() => RescueFlowService.ValidateRequesterFinish(rescued, info)).Code);
        Assert.Equal("rescue_requester_ticket_mismatch", Assert.Throws<ProtocolException>(() => RescueFlowService.ValidateRequesterFinish(rescued, new JsonObject())).Code);
        Assert.False(RescueFlowService.ValidateRequesterFinish(ordinary, new JsonObject { ["rescue_info"] = null }));
    }

    [Fact]
    public async Task FrozenMercenarySurvivesDirtySaveAndRequesterSettlementAfterSupportReplacement()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("LostFlag:TutorialMode", "CompatibilitySkip");
            builder.UseSetting("Quest:EnablePublishedStages", "true");
            builder.UseSetting("Quest:PublishedStageIds:0", "110110101");
            builder.UseSetting("Quest:EnableBattleStartBridge", "true");
            builder.UseSetting("Quest:EnableBattleFinishBridge", "true");
            builder.UseSetting("Quest:EnableBattleSettlement", "true");
            builder.UseSetting("Quest:EnableSameSessionBattleRepeat", "true");
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedUnitAsync(scope, requester.Id);
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,level) VALUES(@user_id,201,20) ON CONFLICT(user_id,unit_id) DO UPDATE SET level=20; " +
            "INSERT INTO player_mercenary_supports(user_id,mercenary_id,unit_id,revision,updated_at) VALUES(@user_id,1,201,'mercenary-support-selection-local/v1',CURRENT_TIMESTAMP);", owner.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var posted = await ExecuteAsync(flow, requester, "post_request", new JsonObject
            { ["target_event_id"] = 1, ["target_battle_category"] = 1, ["target_battle_id"] = 110110101, ["target_battle_level"] = 3 }, "mercenary-post");
        var accepted = await ExecuteAsync(flow, helper, "accept", new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() }, "mercenary-accept");
        var list = await ExecuteAsync(flow, helper, "mercenary_list_for_accept", new JsonObject(), "mercenary-list");
        var support = Assert.Single(list["mercenaries"]!.AsArray().OfType<JsonObject>(), row => row["user_id"]!.GetValue<string>() == owner.UserId);
        Assert.Equal("20", support["mercenary_info"]!["level"]!.GetValue<string>());
        await scope.ExecuteAsync("UPDATE player_units SET level=21 WHERE user_id=@user_id AND unit_id=201;", owner.Id);
        var selected = new JsonObject
        {
            ["deck_id"] = "1", ["pos"] = "2", ["mercenary_id"] = support["mercenary_id"]!.DeepClone(), ["auth_id"] = support["auth_id"]!.DeepClone()
        };
        var saved = await ExecuteAsync(flow, helper, "save_decks", new JsonObject
            { ["decks"] = new JsonArray(accepted["decks"]![0]!.DeepClone()), ["mercenary"] = selected }, "mercenary-save");
        var dirty = new JsonArray(saved["decks"]![0]!.DeepClone());
        dirty[0]!["positions"]![0]!["level"] = "999";
        var resaved = await ExecuteAsync(flow, helper, "save_decks", new JsonObject { ["decks"] = dirty }, "mercenary-dirty-save");
        Assert.NotEqual("999", resaved["decks"]![0]!["positions"]![0]!["level"]!.GetValue<string>());
        var started = await ExecuteAsync(flow, helper, "battle_start", new JsonObject { ["deck_id"] = 1, ["decks"] = resaved["decks"]!.DeepClone() }, "mercenary-start");
        var guest = Assert.Single(started["decks"]![0]!["positions"]!.AsArray().OfType<JsonObject>(), row => row["mercenary"] is not null);
        Assert.Equal("0", guest["unit_id"]!.GetValue<string>());
        Assert.Equal("20", guest["level"]!.GetValue<string>());
        Assert.Equal(support["auth_id"]!.GetValue<string>(), guest["mercenary"]!["auth_id"]!.GetValue<string>());
        await ExecuteAsync(flow, helper, "battle_finish", new JsonObject
        {
            ["battle_result_type"] = 1,
            ["units"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["hp"] = 1 },
                new JsonObject { ["pos"] = 2, ["unit_id"] = 201, ["hp"] = 1 }),
            ["summoned_units"] = new JsonArray()
        }, "mercenary-finish");
        await ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "mercenary-report");
        await scope.ExecuteAsync("DELETE FROM player_mercenary_supports WHERE user_id=@user_id AND mercenary_id=1; " +
            "INSERT INTO player_mercenary_supports(user_id,mercenary_id,unit_id,revision,updated_at) VALUES(@user_id,1,101,'mercenary-support-selection-local/v1',CURRENT_TIMESTAMP); " +
            "UPDATE player_units SET level=50 WHERE user_id=@user_id AND unit_id=201;", owner.Id);
        Assert.NotEqual(long.Parse(support["auth_id"]!.GetValue<string>(), CultureInfo.InvariantCulture),
            await scope.ScalarAsync("SELECT auth_id FROM player_mercenary_supports WHERE user_id=@user_id AND mercenary_id=1;", owner.Id));
        var rescueInfo = new JsonObject
        {
            ["request_auth_id"] = posted["auth_id"]!.DeepClone(), ["accept_user_id"] = helper.Id, ["is_assured"] = 1
        };
        var requestStart = new JsonObject
        {
            ["user_id"] = requester.Id, ["uuid"] = requester.Uuid, ["stage_id"] = 110110101, ["prologue_unit_id"] = 101,
            ["deck"] = new JsonArray(
                new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["mercenary"] = null,
                    ["equipments"] = new JsonArray(Enumerable.Range(1, 4).Select(slot =>
                        new JsonObject { ["slot"] = slot, ["auth_id"] = 0 }).ToArray()) },
                new JsonObject { ["pos"] = 2, ["unit_id"] = 0, ["equipments"] = new JsonArray(),
                    ["mercenary"] = new JsonObject { ["user_id"] = checked((int)owner.Id), ["mercenary_id"] = 1,
                        ["auth_id"] = int.Parse(support["auth_id"]!.GetValue<string>(), CultureInfo.InvariantCulture),
                        ["mercenary_info"] = new JsonObject { ["unit_id"] = 201, ["level"] = 9999 } } }),
            ["rescue_info"] = rescueInfo.DeepClone()
        };
        var settlement = factory.Services.GetRequiredService<IBattleSettlementStore>();
        var beforeStamina = await settlement.GetStaminaAsync(requester.Id, CancellationToken.None);
        var ownedGuestCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=201;", requester.Id);
        var ownedGuestLevel = await scope.ScalarAsync("SELECT COALESCE(MAX(level),0) FROM player_units WHERE user_id=@user_id AND unit_id=201;", requester.Id);
        await PostAsync(protocol, requester, "/api/quest/battle_start", requestStart, "requester-start");
        var ticket = await settlement.GetTicketAsync(requester.Id, requester.SessionId, DateTimeOffset.UtcNow, CancellationToken.None);
        Assert.NotNull(ticket);
        var frozenGuest = Assert.Single(ticket.Deck, position => position.Mercenary is not null);
        Assert.Equal(20, frozenGuest.UnitState!.Level);
        Assert.Equal(int.Parse(support["auth_id"]!.GetValue<string>(), CultureInfo.InvariantCulture), frozenGuest.Mercenary!.AuthId);
        var finished = await PostAsync(protocol, requester, "/api/quest/battle_finish", new JsonObject
        {
            ["user_id"] = requester.Id, ["uuid"] = requester.Uuid, ["battle_result_type"] = 2,
            ["elapsed_time"] = 1, ["total_bring_damage"] = 0,
            ["units"] = new JsonArray(new JsonObject { ["unit_id"] = 101, ["pos"] = 1, ["hp"] = 0, ["life"] = 0 },
                new JsonObject { ["unit_id"] = 201, ["pos"] = 2, ["hp"] = 0, ["life"] = 0 }),
            ["enemies"] = new JsonArray(new JsonObject { ["pos"] = 1, ["hp"] = 1 }, new JsonObject { ["pos"] = 3, ["hp"] = 1 }),
            ["summoned_units"] = new JsonArray(), ["rescue_info"] = rescueInfo.DeepClone(), ["skip_stage_ids"] = new JsonArray()
        }, "requester-finish");
        Assert.Equal("1", finished["is_first_clear"]!.GetValue<string>());
        var afterStamina = await settlement.GetStaminaAsync(requester.Id, CancellationToken.None);
        Assert.Equal(0, ticket.StaminaCost);
        Assert.Equal(beforeStamina.CurrentStamina - ticket.StaminaCost, afterStamina.CurrentStamina);
        Assert.Equal(0, afterStamina.ReservedStamina);
        Assert.Equal(ownedGuestCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=201;", requester.Id));
        Assert.Equal(ownedGuestLevel, await scope.ScalarAsync("SELECT COALESCE(MAX(level),0) FROM player_units WHERE user_id=@user_id AND unit_id=201;", requester.Id));
        Assert.DoesNotContain(finished["user_units"]!.AsArray(), unit =>
            unit!["unit_id"]!.GetValue<string>() == "201" && unit["level"]!.GetValue<string>() == "20");
    }

    [Fact]
    public async Task RaidRequestsStayClosedWithoutExplicitCompatibilityFlag()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var requester = new FriendSession(1001, "token-1001", "session-1001", "device-1001");
        await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(
            requester,
            "post_request",
            new JsonObject
            {
                ["target_event_id"] = 0,
                ["target_battle_category"] = 2,
                ["target_battle_id"] = 1,
                ["target_battle_level"] = 1
            },
            "raid-post-closed",
            DateTimeOffset.UtcNow,
            CancellationToken.None));
    }

    [Fact]
    public async Task RaidOngoingUsesFrozenBossHpAndOneDeckPerAttempt()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
            builder.UseSetting("GameplayPublication:EnableRescueRaid", "true"));
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedUnitAsync(scope, requester.Id);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var catalog = factory.Services.GetRequiredService<RecoveredRaidCatalog>();
        Assert.Equal("rescue_battle_category_not_recovered", (await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, requester, "post_request", new JsonObject
            { ["target_battle_category"] = 3, ["target_battle_id"] = 1, ["target_battle_level"] = 1 }, "exploration-post"))).Code);
        var posted = await ExecuteAsync(flow, requester, "post_request", new JsonObject
            { ["target_battle_category"] = 2, ["target_battle_id"] = 1, ["target_battle_level"] = 11 }, "raid-post");
        await ExecuteAsync(flow, helper, "accept", new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() }, "raid-accept");
        var decks = new JsonArray(Enumerable.Range(1, 5).Select(id => (JsonNode)new JsonObject
        {
            ["deck_id"] = id, ["positions"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["equipments"] = new JsonArray() }), ["auto_settings"] = null
        }).ToArray());
        await ExecuteAsync(flow, helper, "save_decks", new JsonObject { ["decks"] = decks }, "raid-decks");
        var kaleidoscope = await ExecuteAsync(flow, helper, "save_raid_kaleidoscope", new JsonObject { ["piece_auth_ids"] = new JsonArray() }, "raid-pieces");
        Assert.Equal("30", kaleidoscope["kaleidoscope_info"]!["max_cost"]!.GetValue<string>());
        var start = new JsonObject { ["phase_no"] = 1, ["deck_id"] = 1 };
        var first = await ExecuteAsync(flow, helper, "battle_start_ongoing", start, "raid-start");
        var replay = await ExecuteAsync(flow, helper, "battle_start_ongoing", start, "raid-start");
        Assert.Equal(first.ToJsonString(), replay.ToJsonString());
        var phases = catalog.Resolve(1, 11).Phases;
        Assert.True(phases.Count > 1);
        var expected = catalog.Growth(catalog.Unit(phases[0].UnitId).GrowthGroupId).GrowthMaxHpValue;
        Assert.Equal(expected.ToString(CultureInfo.InvariantCulture), first["remaining_boss_hp"]!.GetValue<string>());
        Assert.Equal("rescue_battle_running", (await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "battle_start_ongoing", new JsonObject { ["phase_no"] = 1, ["deck_id"] = 2 }, "raid-concurrent"))).Code);
        Assert.Equal("rescue_deck_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "save_decks",
            new JsonObject { ["decks"] = decks.DeepClone() }, "raid-edit-running"))).Code);
        var finish = new JsonObject
        {
            ["battle_result_type"] = 2, ["boss_info"] = new JsonObject { ["hp"] = expected - 1 },
            ["units"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["hp"] = 0, ["life"] = 0 }), ["summoned_units"] = new JsonArray()
        };
        Assert.Empty(await ExecuteAsync(flow, helper, "battle_finish_ongoing", finish, "raid-finish"));
        var editedDecks = decks.DeepClone().AsArray();
        editedDecks[1]!["positions"]![0]!["pos"] = 2;
        var savedAfterDefeat = await ExecuteAsync(flow, helper, "save_decks",
            new JsonObject { ["decks"] = editedDecks }, "raid-edit-after-defeat");
        Assert.Equal("2", savedAfterDefeat["decks"]![1]!["positions"]![0]!["pos"]!.GetValue<string>());
        var savedReplay = await ExecuteAsync(flow, helper, "save_decks",
            new JsonObject { ["decks"] = editedDecks.DeepClone() }, "raid-edit-after-defeat");
        Assert.True(JsonNode.DeepEquals(savedAfterDefeat, savedReplay));
        var changedUsedDeck = editedDecks.DeepClone().AsArray();
        changedUsedDeck[0]!["positions"]![0]!["pos"] = 2;
        Assert.Equal("rescue_borrowed_deck_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "save_decks",
            new JsonObject { ["decks"] = changedUsedDeck }, "raid-edit-used-deck"))).Code);
        Assert.Equal("rescue_borrowed_deck_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "battle_start_ongoing", start, "raid-reuse"))).Code);
        var next = await ExecuteAsync(flow, helper, "battle_start_ongoing", new JsonObject { ["phase_no"] = 1, ["deck_id"] = 2 }, "raid-next");
        Assert.Equal((expected - 1).ToString(CultureInfo.InvariantCulture), next["remaining_boss_hp"]!.GetValue<string>());
        var victory = new JsonObject
        {
            ["battle_result_type"] = 1, ["rescue_result_type"] = 1, ["boss_info"] = new JsonObject { ["hp"] = 0 },
            ["units"] = new JsonArray(new JsonObject { ["pos"] = 1, ["unit_id"] = 101, ["hp"] = 1, ["life"] = 1 }), ["summoned_units"] = new JsonArray()
        };
        victory["units"]![0]!["pos"] = 2;
        Assert.Equal("invalid_rescue_result", (await Assert.ThrowsAsync<ProtocolException>(() => ExecuteAsync(flow, helper, "battle_finish", victory, "raid-premature-success"))).Code);
        Assert.Empty(await ExecuteAsync(flow, helper, "battle_finish_ongoing", victory, "raid-phase1-win"));
        victory["units"]![0]!["pos"] = 1;
        foreach (var phase in phases.Skip(1))
        {
            await ExecuteAsync(flow, helper, "battle_start_ongoing", new JsonObject { ["phase_no"] = phase.PhaseNo, ["deck_id"] = phase.PhaseNo + 1 }, "raid-phase" + phase.PhaseNo);
            Assert.Empty(await ExecuteAsync(flow, helper, "battle_finish_ongoing", victory, "raid-phase-win" + phase.PhaseNo));
        }
        await scope.ExecuteAsync("INSERT INTO player_battle_stamina(user_id,max_stamina,current_stamina,reserved_stamina,updated_at) " +
            "VALUES(@user_id,40,17,0,CURRENT_TIMESTAMP+INTERVAL '1 hour') ON CONFLICT(user_id) " +
            "DO UPDATE SET current_stamina=17,reserved_stamina=0,updated_at=EXCLUDED.updated_at;", helper.Id);
        var final = await ExecuteAsync(flow, helper, "battle_finish", victory, "raid-final");
        Assert.Equal("17", final["user_status"]!["stamina"]!.GetValue<string>());
        Assert.Equal(final.ToJsonString(), (await ExecuteAsync(flow, helper, "battle_finish", victory, "raid-final")).ToJsonString());
        var committed = await ExecuteAsync(flow, helper, "commit_rescue_result", new JsonObject(), "raid-report");
        Assert.Equal("100", committed["rewards"]![0]!["any_num"]!.GetValue<string>());
        var results = await ExecuteAsync(flow, requester, "request_result_list", new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() }, "raid-results");
        Assert.Equal(phases.Count + 1, results["rescue_results"]![0]!["battle_info"]!["committed_infos"]!.AsArray().Count);
    }

    private static Task<JsonObject> ExecuteAsync(RescueFlowService flow, SupportTestSession session, string route, JsonObject body, string operation) =>
        flow.ExecuteAsync(session.StoreSession, route, body.DeepClone().AsObject(), operation, DateTimeOffset.UtcNow, CancellationToken.None);

    private static async Task<JsonObject> PostAsync(ProtocolTestClient protocol, SupportTestSession session, string route, JsonObject body, string operation)
    {
        var response = await protocol.PostEncryptedAsync(route, session.Key, body, session.UserId, session.Token, session.SessionId, operationId: operation);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static Task SeedUnitAsync(MercenarySupportTestScope scope, long user) => scope.ExecuteAsync(
        "INSERT INTO player_units(user_id,unit_id) VALUES(@user_id,101) ON CONFLICT DO NOTHING; INSERT INTO player_decks(user_id,deck_id) VALUES(@user_id,1) ON CONFLICT DO NOTHING; " +
        "DELETE FROM player_deck_positions WHERE user_id=@user_id AND deck_id=1; " +
        "INSERT INTO player_deck_positions(user_id,deck_id,pos,unit_id) VALUES(@user_id,1,1,101) ON CONFLICT(user_id,deck_id,pos) DO UPDATE SET unit_id=101;", user);
}
