using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresRaidEntryAuditTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task AllSeventeenPeriodsExposeNativeEntryAndReadContracts(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:RaidId", "1");
            b.UseSetting("Events:EnableReadOnlyEventTop", "true");
            b.UseSetting("Events:EnablePublishedEvents", "true");
            b.UseSetting("GameplayPublication:EnforceWindow", "true");
            b.UseSetting("GameplayPublication:EnableRaid", "true");
            var start = new DateTimeOffset(DateTimeOffset.UtcNow.UtcDateTime.Date, TimeSpan.Zero).AddDays(-1);
            b.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            b.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var config = factory.Services.GetRequiredService<IConfiguration>();
        var options = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        var catalog = factory.Services.GetRequiredService<RecoveredRaidCatalog>();
        foreach (var id in catalog.RaidIds)
        {
            config["GameplayPublication:RaidId"] = id.ToString();
            options.RaidId = id;
            var top = await Ok("raid/top");
            Assert.Equal(id.ToString(), top["raid_info"]!["id"]!.ToString());
            Assert.NotNull(top["user_raid_status"]);
            Assert.NotNull(top["user_raid_kaleidoscope"]);
            await Ok("event/top", new() { ["event_top_group_id"] = catalog.Raid(id).EventGroupId * 100 + 1,
                ["user_id"] = session.Id, ["uuid"] = session.Uuid });
            await Ok("raid/shop_list", new() { ["raid_id"] = id });
            foreach (var route in new[] { "max_level_ranking_list", "max_level_ranking_detail",
                "win_count_ranking_list", "win_count_ranking_detail" })
                await Ok("raid/" + route, new() { ["raid_id"] = id, ["rank_top"] = 1, ["rank_bottom"] = 100 });
            await Ok("raid/edit_kaleidoscope", new() { ["raid_id"] = id, ["piece_auth_ids"] = new JsonArray() });
            await Ok("raid/lock_raid_pieces", new() { ["raid_id"] = id,
                ["lock_auth_ids"] = new JsonArray(), ["unlock_auth_ids"] = new JsonArray() });
            await scope.ExecuteAsync($"INSERT INTO player_raid_jackpots(user_id,raid_id,step,result_type,achieved_at) VALUES(@user_id,{id},1,1,NOW());", session.Id);
            await Ok("raid/jackpot_result_checked", new() { ["raid_id"] = id, ["steps"] = new JsonArray(1) });
        }
        async Task<JsonObject> Ok(string route, JsonObject? body = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key,
                body ?? new(), session.UserId, session.Token, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {response.Envelope.ToJsonString()}");
            Assert.True(response.Envelope["error"] is null, $"{route}: {response.Envelope.ToJsonString()}");
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task NativeMutationRoutesPersistAndReplayOnBothProtocols(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        // Exercise the current compatibility contract. The missing native
        // assessment calendar remains an explicit publication blocker.
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:RaidId", "17");
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            UPDATE players SET user_rank=31,user_exp=145000 WHERE user_id=@user_id;
            INSERT INTO player_units(user_id,unit_id,unit_rank,skill_max_step)
            VALUES(@user_id,101,4,3),(@user_id,201,4,3),(@user_id,301,4,3),
                (@user_id,401,4,3),(@user_id,501,4,3)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=4,skill_max_step=3;
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,2201,19000941,5,NOW()),(@user_id,2201,30000006,2,NOW());
            INSERT INTO player_raid_statuses(user_id,raid_id,raid_point,total_raid_point,created_at,updated_at)
            VALUES(@user_id,17,5000,5000,NOW(),NOW());
            """, session.Id);
        var bought = await Ok("raid/shop_buy_item", new()
            { ["raid_id"] = 17, ["raid_shop_item_id"] = 970170004, ["purchase_num"] = 1 }, "buy");
        Assert.Equal("4970", bought["user_raid_status"]!["raid_point"]!.ToString());
        Assert.True(JsonNode.DeepEquals(bought, await Ok("raid/shop_buy_item", new()
            { ["raid_id"] = 17, ["raid_shop_item_id"] = 970170004, ["purchase_num"] = 1 }, "buy")));
        var decks = new JsonArray(Enumerable.Range(1, 5).Select(id =>
            (JsonNode)ExpeditionDeckPolicyTests.Deck(id, id * 100 + 1)).ToArray());
        await Ok("deck/save_raid_decks", new() { ["deck_group_id"] = 1, ["decks"] = decks.DeepClone() }, "decks");
        foreach (var deck in decks.OfType<JsonObject>())
        {
            deck.Remove("ruin_id");
            for (var pos = 2; pos <= 5; pos++)
                deck["positions"]!.AsArray().Add(new JsonObject
                    { ["pos"] = pos, ["unit_id"] = 0, ["equipments"] = new JsonArray() });
        }
        for (var phase = 1; phase <= 3; phase++)
        {
            await Ok("raidboss/battle_start", Start(phase), $"start-{phase}");
            var finish = await Ok("raidboss/battle_finish", new()
            {
                ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
                ["boss_info"] = new JsonObject { ["hp"] = 0, ["berserk_level"] = 0,
                    ["berserk_gauge"] = 0, ["skill_power"] = 0, ["buff_debuff_info"] = new JsonArray() }
            }, $"finish-{phase}");
            Assert.Equal(phase == 3 ? "30" : "20", finish["user_raid_boss_battle"]!["status"]!.ToString());
        }
        var skipBody = new JsonObject { ["raid_id"] = 17, ["raid_level"] = 1, ["deck_id"] = 1, ["skip_num"] = 1 };
        var skip = await Ok("raidboss/battle_skip", skipBody, "skip");
        Assert.True(JsonNode.DeepEquals(skip, await Ok("raidboss/battle_skip", skipBody, "skip")));
        Assert.Equal(3, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=19000941;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND asset_id=30000006;", session.Id));
        await Ok("raidboss/battle_start", Start(1), "practice-start");
        var retireBody = new JsonObject { ["raid_id"] = 17, ["is_use_ticket"] = 0 };
        var retired = await Ok("raidboss/battle_retire", retireBody, "retire");
        Assert.Null(retired["user_raid_boss_battle"]);
        Assert.True(JsonNode.DeepEquals(retired, await Ok("raidboss/battle_retire", retireBody, "retire")));
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_pieces(auth_id,user_id,raid_id,raid_piece_element_id,rarity,cost,
                raid_piece_effect_id,effect_size,effect_value,assessment_score,got_at,updated_at)
            VALUES(1300000011,@user_id,17,1,3,10,1,1,10,3,NOW(),NOW()),
                (1300000012,@user_id,17,1,3,10,1,1,20,3,NOW(),NOW());
            """, session.Id);
        await Ok("raid/edit_kaleidoscope", new() { ["raid_id"] = 17, ["piece_auth_ids"] = new JsonArray(1300000011) }, "edit");
        await Ok("raid/lock_raid_pieces", new() { ["raid_id"] = 17,
            ["lock_auth_ids"] = new JsonArray(1300000012), ["unlock_auth_ids"] = new JsonArray() }, "lock");
        await Ok("raid/lock_raid_pieces", new() { ["raid_id"] = 17,
            ["lock_auth_ids"] = new JsonArray(), ["unlock_auth_ids"] = new JsonArray(1300000012) }, "unlock");
        var disposeBody = new JsonObject { ["raid_id"] = 17, ["auth_ids"] = new JsonArray(1300000012) };
        var disposed = await Ok("raid/dispose_raid_pieces", disposeBody, "dispose");
        Assert.True(JsonNode.DeepEquals(disposed, await Ok("raid/dispose_raid_pieces", disposeBody, "dispose")));
        var assessBody = new JsonObject { ["raid_id"] = 17 };
        var assessed = await Ok("raid/assess_kaleidoscope", assessBody, "assess");
        Assert.Equal("50", assessed["user_raid_status"]!["status"]!.ToString());
        Assert.True(JsonNode.DeepEquals(assessed, await Ok("raid/assess_kaleidoscope", assessBody, "assess")));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_pieces WHERE user_id=@user_id AND disposed_at IS NULL;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_kaleidoscope_assessments WHERE user_id=@user_id AND mode='raid' AND event_id=17;", session.Id));

        JsonObject Start(int phase) => new()
        {
            ["raid_id"] = 17, ["raid_level"] = 1, ["phase_no"] = phase,
            ["deck"] = new JsonObject { ["deck_id"] = phase, ["deck_group_id"] = 1 }, ["decks"] = decks.DeepClone(),
            ["mercenary_use_info"] = new JsonObject
                { ["user_id"] = 0, ["mercenary_id"] = 0, ["auth_id"] = 0, ["pos"] = 0 }
        };
        async Task<JsonObject> Ok(string route, JsonObject body, string operation)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/" + route, session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{route}: {response.Envelope.ToJsonString()}");
            Assert.Null(response.Envelope["error"]);
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }

    [Theory]
    [InlineData("/api", -1, true)]
    [InlineData("/api0000", -1, true)]
    [InlineData("/api", 0, false)]
    [InlineData("/api0000", 0, false)]
    [InlineData("/api", 1, true)]
    [InlineData("/api0000", 1, true)]
    public async Task ClosedRaidSkipRejectsBeforeAnyBattleOrAssetMutation(string prefix, int period, bool enabled)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            var start = period < 0 ? DateTimeOffset.UtcNow.AddDays(2)
                : period > 0 ? DateTimeOffset.UtcNow.AddMonths(-2) : DateTimeOffset.UtcNow.AddDays(-2);
            b.UseSetting("GameplayPublication:EnforceWindow", "true");
            b.UseSetting("GameplayPublication:EnableRaid", enabled.ToString());
            b.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            b.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            b.UseSetting("GameplayPublication:RaidId", "1");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var before = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id;", session.Id);
        var response = await protocol.PostEncryptedAsync(prefix + "/raidboss/battle_skip", session.Key,
            new() { ["raid_id"] = 1, ["raid_level"] = 1, ["deck_id"] = 1, ["skip_num"] = 1 },
            session.UserId, session.Token, session.SessionId);
        Assert.Equal("gameplay_not_published", response.Envelope["error"]!["code"]!.ToString());
        Assert.Equal(before, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_raid_boss_battles WHERE user_id=@user_id;", session.Id));
    }
}
