using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace LostFlag.Server.Tests;

[Collection("Postgres specialized gameplay")]
public sealed class PostgresTotalWarCharacterShopTests
{
    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task SilverMirrorSupplementUsesNativeInstanceAndPeriodBalanceWithoutDoubleGrant(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "false");
            b.UseSetting("GameplayPublication:EnableTotalWar", "true");
            b.UseSetting("GameplayPublication:TotalWarId", "1");
            foreach (var pair in new Dictionary<string, string>
            {
                ["ShopItemId"] = "980000001", ["ShopCategory"] = "301", ["TotalWarId"] = "1",
                ["EquipmentId"] = "21059", ["Price"] = "100", ["Limit"] = "1"
            }) b.UseSetting("TotalWarPtShop:Offers:0:" + pair.Key, pair.Value);
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,70,1000,2500,NOW()),(@user_id,73,700,1700,NOW());
            """, session.Id);
        async Task<JsonObject> Call(string route, JsonObject body, string? error = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/totalwar/" + route, session.Key, body, session.UserId, session.Token, session.SessionId);
            if (error is not null) { Assert.Equal(error, MirrorErrorAssertions.Reason(response)); return new(); }
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
        JsonObject Buy(string key) => new() { ["totalwar_id"] = 1, ["totalwar_shop_item_id"] = 980000001, ["purchase_num"] = 1, ["request_id"] = key };
        var list = await Call("shop_list", new() { ["totalwar_id"] = 1 });
        var item = Assert.Single(list["shop"]!["items"]!.AsArray(), r => r!["id"]!.ToString() == "980000001")!;
        Assert.Equal("1032", item["use_item_type"]!.ToString());
        Assert.Equal("70", item["use_item_id"]!.ToString());
        Assert.Equal("21059", item["sale_any_id"]!.ToString());
        await scope.ExecuteAsync("UPDATE player_event_progress SET event_point=99 WHERE user_id=@user_id AND event_group_id=70;", session.Id);
        await Call("shop_buy_item", Buy("silver-shortage"), "shop_insufficient_point");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=21059;", session.Id));
        await scope.ExecuteAsync("UPDATE player_event_progress SET event_point=1000 WHERE user_id=@user_id AND event_group_id=70;", session.Id);
        var bought = await Call("shop_buy_item", Buy("silver-buy"));
        var mirror = Assert.Single(bought["user_equipments"]!.AsArray())!;
        Assert.Equal("21059", mirror["equipment_id"]!.ToString());
        Assert.Equal("40", mirror["level"]!.ToString());
        Assert.Equal("4", mirror["extended_count"]!.ToString());
        Assert.Equal(new[] { "2", "1" }, mirror["skills"]!.AsArray().Select(r => r!["skill_level"]!.ToString()));
        Assert.True(JsonNode.DeepEquals(bought, await Call("shop_buy_item", Buy("silver-buy"))));
        await Call("shop_buy_item", Buy("silver-limit"), "shop_purchase_limit");
        Assert.Equal(900, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id));
        Assert.Equal(2500, await scope.ScalarAsync("SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;", session.Id));
        Assert.Equal(700, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=73;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=21059;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=21059;", session.Id));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.DoesNotContain((await Call("shop_list", new() { ["totalwar_id"] = 1 }))["shop"]!["enable_item_ids"]!.AsArray(), r => r!.ToString() == "980000001");
    }

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("/api")] [InlineData("/api0000")]
    public async Task PtExchangeIsPeriodBoundAtomicReplayableAndPersistsAcrossRelogin(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var start = DateTimeOffset.UtcNow.AddDays(-15);
        var clock = new Clock(DateTimeOffset.UtcNow);
        // Approved snapshot dates can lag a rescheduled calendar (production Nov 6 midnight).
        var offer = CharacterShopCatalogTests.Offer(301) with { TotalWarId = 1, PaymentType = 1032,
            StartsAtUtc = DateTimeOffset.UtcNow.AddHours(12), EndsAtUtc = DateTimeOffset.UtcNow.AddMonths(1).AddHours(12) };
        using var factory = scope.Factory(b =>
        {
            b.UseSetting("GameplayPublication:EnforceWindow", "true");
            b.UseSetting("GameplayPublication:EnableTotalWar", "true");
            b.UseSetting("GameplayPublication:EnableTotalWarMonthlyCalendar", "true");
            b.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
            b.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            b.UseSetting("GameplayPublication:SequenceStartAtUtc", start.ToString("O"));
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock);
                s.AddSingleton(new CharacterShopCatalog(new CharacterShopOptions { Enabled = true, Offers = [offer] }, CharacterShopCatalogTests.Units()));
            });
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,70,1000,2500,NOW()),(@user_id,73,700,1700,NOW())
            ON CONFLICT(user_id,event_group_id) DO UPDATE SET event_point=EXCLUDED.event_point,total_event_point=EXCLUDED.total_event_point;
            INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,101,4,33)
            ON CONFLICT(user_id,unit_id) DO UPDATE SET level=33;
            """, session.Id);
        var list = await Call("shop_list", new() { ["totalwar_id"] = 1 });
        var item = Assert.Single(list["shop"]!["items"]!.AsArray(), r => r!["id"]!.ToString() == offer.Id.ToString());
        Assert.Equal("1032", item!["use_item_type"]!.ToString());
        Assert.Equal("70", item["event_group_id"]!.ToString());
        Assert.Equal("70", item["use_item_id"]!.ToString());
        Assert.Equal("1", item["totalwar_id"]!.ToString());
        Assert.Equal("2102", item["sale_any_type"]!.ToString());
        await Call("shop_buy_item", Buy(2, "wrong-period"), "character_shop_unavailable");
        var normal = await protocol.PostEncryptedAsync(prefix + "/shop/buy_item", session.Key,
            new() { ["shop_category"] = 301, ["shop_item_id"] = offer.Id, ["purchase_num"] = 1 }, session.UserId, session.Token, session.SessionId);
        Assert.Equal("character_shop_unavailable", MirrorErrorAssertions.Reason(normal));
        var multiple = Buy(1, "quantity"); multiple["purchase_num"] = 2;
        await Call("shop_buy_item", multiple, "invalid_character_shop_quantity");
        await scope.ExecuteAsync("UPDATE player_event_progress SET event_point=99 WHERE user_id=@user_id AND event_group_id=70;", session.Id);
        await Call("shop_buy_item", Buy(1, "shortage"), "shop_insufficient_point");
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM player_units WHERE user_id=@user_id AND unit_id=702;"));
        Assert.Equal(0, await Count("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='character-shop/entitlement';"));
        await scope.ExecuteAsync("UPDATE player_event_progress SET event_point=1000 WHERE user_id=@user_id AND event_group_id=70;", session.Id);
        var bought = await Call("shop_buy_item", Buy(1, "buy"));
        Assert.Equal("900", bought["user_events"]![0]!["event_point"]!.ToString());
        Assert.Contains(bought["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == "101" && r["level"]!.ToString() == "33");
        Assert.True(Assert.Single(bought["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == "702")!["skills"]!.AsArray().Count >= 2);
        Assert.Equal(2500, await Count("SELECT total_event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;"));
        Assert.Equal(700, await Count("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=73;"));
        await Call("shop_buy_item", Buy(1, "owned"), "character_shop_already_owned");
        await scope.ExecuteAsync("INSERT INTO player_units(user_id,unit_id,unit_rank,level) VALUES(@user_id,201,2,1) ON CONFLICT DO NOTHING;", session.Id);
        var replay = await Call("shop_buy_item", Buy(1, "buy"));
        Assert.Contains(replay["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == "201");
        Assert.Equal(900, await Count("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=70;"));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        list = await Call("shop_list", new() { ["totalwar_id"] = 1 });
        Assert.DoesNotContain(list["shop"]!["enable_item_ids"]!.AsArray(), r => r!.ToString() == offer.Id.ToString());
        await scope.ExecuteAsync("DELETE FROM player_unit_skills WHERE user_id=@user_id AND unit_id=702; DELETE FROM player_units WHERE user_id=@user_id AND unit_id=702;", session.Id);
        await Call("shop_buy_item", Buy(1, "limit"), "character_shop_limit");
        clock.Now = start.AddMonths(1).AddDays(2);
        list = await Call("shop_list", new() { ["totalwar_id"] = 1 });
        Assert.Contains(list["shop"]!["items"]!.AsArray(), r => r!["id"]!.ToString() == offer.Id.ToString());
        Assert.Equal(2, await Count("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='character_shop';"));
        var publication = factory.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<LostFlag.Server.Configuration.GameplayPublicationOptions>>().Value;
        publication.SequenceStartAtUtc = DateTimeOffset.UtcNow.AddMonths(-1).AddDays(-8);
        await Call("shop_buy_item", Buy(1, "expired"), "character_shop_unavailable");
        Assert.Contains((await Call("shop_buy_item", Buy(1, "buy")))["user_units"]!.AsArray(), r => r!["unit_id"]!.ToString() == "201");

        JsonObject Buy(int period, string key) => new() { ["totalwar_id"] = period, ["totalwar_shop_item_id"] = offer.Id, ["purchase_num"] = 1, ["request_id"] = key };
        Task<long> Count(string sql) => scope.ScalarAsync(sql, session.Id);
        async Task<JsonObject> Call(string route, JsonObject body, string? error = null)
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/totalwar/" + route, session.Key, body, session.UserId, session.Token, session.SessionId);
            if (error is not null) { Assert.Equal(error, MirrorErrorAssertions.Reason(response)); return new(); }
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.Key);
        }
    }
}
