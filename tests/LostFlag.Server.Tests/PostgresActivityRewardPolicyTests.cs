using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresActivityRewardPolicyTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarNewStockAndTicketsKeepCountsTierGatesAndReplay(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "false");
            builder.UseSetting("GameplayPublication:TotalWarId", "5");
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
            another_point,total_another_point,created_at,updated_at)
            VALUES(@user_id,5,10000,10000,1000000,1000000,NOW(),NOW());
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,82,100000,100000,NOW());
            """, session.Id);
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>();
        var contract = catalog.ForTotalWar(5).First(o => o.RewardType == 2201 && o.EquipmentId == 4001603 &&
            o.ShopCategory == 303 && o.RequiresItemId is null && o.Limit == 10);
        var next = catalog.ForTotalWar(5).First(o => o.RequiresItemId == contract.ShopItemId);
        await Buy(contract.ShopItemId, 1, "old-contract-count");
        await Buy(contract.ShopItemId, 9, "remaining-contract-stock");
        Assert.Equal(10, await Balance(4001603));
        var over = await Post("totalwar/shop_buy_item", Body(contract.ShopItemId, 1, "over-limit"));
        Assert.Equal("shop_purchase_limit", over.Envelope["error"]!["reason"]!.ToString());
        await Buy(next.ShopItemId, 1, "next-contract-tier");
        Assert.Equal(11, await Balance(4001603));
        var ticket = catalog.ForTotalWar(5).First(o => o.EquipmentId == 5000001 && !o.SecondHalfOnly);
        var first = await Buy(ticket.ShopItemId, 2, "universal-ticket");
        Assert.Equal("5000001", first["shop_item"]!["sale_any_id"]!.ToString());
        Assert.Equal(2, await Balance(5000001));
        Assert.True(JsonNode.DeepEquals(first, await Buy(ticket.ShopItemId, 2, "universal-ticket")));
        Assert.Equal(2, await Balance(5000001));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id IN (5000019,5000181);", session.Id));

        // Persisted pre-change responses must retain their original reward identity.
        var legacy = (JsonObject)first.DeepClone();
        legacy["shop_item"]!["sale_any_id"] = "5000181";
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE player_operations SET response_json=@response::jsonb WHERE user_id=@user AND operation_id='universal-ticket' AND route='specialized/totalwar_shop_buy_item';", c);
            cmd.Parameters.AddWithValue("response", legacy.ToJsonString());
            cmd.Parameters.AddWithValue("user", session.Id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        Assert.True(JsonNode.DeepEquals(legacy, await Buy(ticket.ShopItemId, 2, "universal-ticket")));
        Assert.Equal(2, await Balance(5000001));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        Assert.Equal(2, await Balance(5000001));

        JsonObject Body(int item, int quantity, string operation) => new()
        { ["totalwar_id"] = 5, ["totalwar_shop_item_id"] = item, ["purchase_num"] = quantity, ["request_id"] = operation };
        Task<ProtocolHttpResponse> Post(string route, JsonObject body) => protocol.PostEncryptedAsync(prefix + "/" + route,
            session.Key, body, session.UserId, session.Token, session.SessionId);
        async Task<JsonObject> Buy(int item, int quantity, string operation)
        {
            var result = await Post("totalwar/shop_buy_item", Body(item, quantity, operation));
            Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(result, session.Key);
        }
        Task<long> Balance(long id) => scope.ScalarAsync($"SELECT COALESCE(SUM(amount),0)::bigint FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={id};", session.Id);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task TotalWarTicketMissionAwardsUniversalTicketsOnceAndReplaysOldResponse(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var clock = new Clock();
        using var factory = scope.Factory(builder =>
        {
            builder.UseSetting("GameplayPublication:EnforceWindow", "true");
            builder.UseSetting("GameplayPublication:StartsAtUtc", "2026-10-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EndsAtUtc", "2026-11-01T00:00:00Z");
            builder.UseSetting("GameplayPublication:EnableTotalWar", "true");
            builder.UseSetting("GameplayPublication:TotalWarId", "1");
            builder.UseSetting("GameplayPublication:SequenceStartAtUtc", "2026-10-01T00:00:00Z");
            builder.ConfigureServices(s => { s.RemoveAll<TimeProvider>(); s.AddSingleton<TimeProvider>(clock); });
        });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayMissionCatalog>();
        var options = factory.Services.GetRequiredService<IOptionsMonitor<GameplayPublicationOptions>>().CurrentValue;
        Assert.True(catalog.TryGet(807010132, out var mission));
        await scope.ExecuteAsync("""
            INSERT INTO player_asset_ledger
                (user_id,source_key,source_kind,source_id,assortment_type,asset_id,delta,created_at)
            VALUES(@user_id,'test-totalwar-contribution','specialized-event',1,1032,70,1500,
                TIMESTAMPTZ '2026-10-20T00:00:00Z');
            """, session.Id);
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("INSERT INTO specialized_gameplay_mission_claims(user_id,mission_id,scope_key,claim_date,progress,rewards_json,claimed_at) VALUES(@user,807010131,@scope,DATE '1970-01-01',1000,'[]',@now);", c);
            cmd.Parameters.AddWithValue("user", session.Id);
            cmd.Parameters.AddWithValue("scope", SpecializedGameplayMissionCatalog.ScopeKey(mission!, options));
            cmd.Parameters.AddWithValue("now", clock.GetUtcNow());
            await cmd.ExecuteNonQueryAsync();
        }
        var body = new JsonObject { ["mission_ids"] = new JsonArray(807010132) };
        var first = await Claim();
        Assert.Contains(first["rewards"]!.AsArray(), r => r!["any_type"]!.ToString() == "2201" && r["any_id"]!.ToString() == "5000001");
        Assert.True(JsonNode.DeepEquals(first, await Claim()));
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=5000001;", session.Id));
        var legacy = (JsonObject)first.DeepClone();
        foreach (var reward in legacy["rewards"]!.AsArray().OfType<JsonObject>())
            if (reward["any_id"]!.ToString() == "5000001") reward["any_id"] = "5000139";
        await using (var c = new NpgsqlConnection(scope.ConnectionString))
        {
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("UPDATE player_operations SET response_json=@response::jsonb WHERE user_id=@user AND operation_id='ticket-mission' AND route='specialized_mission/reward_gain';", c);
            cmd.Parameters.AddWithValue("response", legacy.ToJsonString());
            cmd.Parameters.AddWithValue("user", session.Id);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }
        Assert.True(JsonNode.DeepEquals(legacy, await Claim()));
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=5000001;", session.Id));
        async Task<JsonObject> Claim()
        {
            var result = await protocol.PostEncryptedAsync(prefix + "/mission/reward_gain", session.Key, body,
                session.UserId, session.Token, session.SessionId, operationId: "ticket-mission");
            Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(result, session.Key);
        }
    }
    private sealed class Clock : TimeProvider
    { public override DateTimeOffset GetUtcNow() => new(2026, 10, 20, 0, 0, 0, TimeSpan.Zero); }
}
