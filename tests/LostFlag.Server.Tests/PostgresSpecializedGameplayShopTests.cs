using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSpecializedGameplayShopTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(3000)]
    public async Task PieceCapShopUsesRewardPeriodAndRetainsFullOldInventory(int currentCount)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        await scope.ExecuteAsync($"""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
                another_point,total_another_point,created_at,updated_at)
            VALUES(@user_id,5,3000,3000,50000,50000,NOW(),NOW());
            INSERT INTO player_totalwar_pieces(user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,1,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,6756);
            INSERT INTO player_totalwar_pieces(user_id,totalwar_id,totalwar_piece_element_id,rarity,cost,
                totalwar_piece_effect_id,effect_size,effect_value,got_at,updated_at)
            SELECT @user_id,5,101,1,1,1,1,1,NOW(),NOW() FROM generate_series(1,{currentCount});
            """, session.Id);
        if (currentCount == 3000)
        {
            var error = await Assert.ThrowsAsync<ProtocolException>(() =>
                Buy(flow, session, false, 5, 990050030, "cap-shop", DateTimeOffset.UtcNow));
            Assert.Equal("specialized_piece_capacity_reached", error.Code);
            Assert.Equal(50000, await scope.ScalarAsync("SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
            await scope.ExecuteAsync("UPDATE player_totalwar_pieces SET disposed_at=NOW(),status=0 WHERE auth_id=(SELECT MIN(auth_id) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=5);", session.Id);
        }
        var retry = await Buy(flow, session, false, 5, 990050030, "cap-shop-after-sale", DateTimeOffset.UtcNow);
        Assert.Single(retry["user_totalwar_pieces"]!.AsArray());
        Assert.Equal(currentCount == 3000 ? 3000 : 1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=5 AND disposed_at IS NULL;", session.Id));
        Assert.Equal(6756, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id AND totalwar_id=1 AND disposed_at IS NULL;", session.Id));
    }

    [Fact]
    public async Task RaidInheritedMirrorStockKeepsPriorPurchaseWithoutCrossingUsersOrPeriods()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var first = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var second = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        foreach (var session in new[] { first, second })
            await scope.ExecuteAsync("""
                INSERT INTO player_raid_statuses(user_id,raid_id,raid_point,total_raid_point,created_at,updated_at)
                VALUES(@user_id,1,300,300,NOW(),NOW()),(@user_id,5,300,300,NOW(),NOW()),
                      (@user_id,6,300,300,NOW(),NOW());
                """, session.Id);
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        var options = factory.Services.GetRequiredService<IOptions<GameplayPublicationOptions>>().Value;
        var now = DateTimeOffset.UtcNow;
        options.RaidId = 1;
        var mirrorLimit = new SpecializedGameplayShopCatalog().ForRaid(1).Single(offer => offer.ShopItemId == 140010001).Limit;
        var receipt = await Buy(flow, first, true, 1, 140010001, "first-period-mirror", now, mirrorLimit);
        options.RaidId = 5;
        var shelf = await flow.ExecuteAsync(first.StoreSession, "raid_shop_list",
            new JsonObject { ["raid_id"] = 5 }, null, now, CancellationToken.None);
        Assert.Equal(mirrorLimit.ToString(), shelf["shop"]!["items"]!.AsArray().Single(
            row => row!["id"]!.ToString() == "140010001")!["purchase_count"]!.ToString());
        var error = await Assert.ThrowsAsync<ProtocolException>(() =>
            Buy(flow, first, true, 5, 140010001, "inherited-sold-out", now));
        Assert.Equal("shop_purchase_limit", error.Code);
        await Buy(flow, second, true, 5, 140010001, "other-user-mirror", now);
        Assert.Equal(300, await scope.ScalarAsync("SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id=5;", first.Id));
        Assert.Equal(270, await scope.ScalarAsync("SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id=5;", second.Id));
        options.RaidId = 6;
        var wrongPeriod = await Assert.ThrowsAsync<ProtocolException>(() =>
            Buy(flow, first, true, 6, 140010001, "unrelated-period", now));
        Assert.Equal("shop_item_not_available", wrongPeriod.Code);
        options.RaidId = 1;
        Assert.True(JsonNode.DeepEquals(receipt, await Buy(flow, first, true, 1, 140010001, "first-period-mirror", now, mirrorLimit)));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LargeStackablePurchasesKeepCurrencyStockAndNativeRequestIdReplayAcrossRebuild(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        SupportTestSession session;
        JsonObject first;
        JsonObject Body(int item, int quantity, string? id) => new()
        {
            ["totalwar_id"] = 5, ["totalwar_shop_item_id"] = item,
            ["purchase_num"] = quantity, ["request_id"] = id
        };
        using (var factory = scope.Factory(SelectLatest))
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await scope.ExecuteAsync("""
                INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
                    another_point,total_another_point,created_at,updated_at)
                VALUES(@user_id,5,10000,10000,2000000,2000000,NOW(),NOW());
                INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
                VALUES(@user_id,82,50000,50000,NOW());
                """, session.Id);
            async Task<ProtocolHttpResponse> Post(JsonObject body) => await protocol.PostEncryptedAsync(
                prefix + "/totalwar/shop_buy_item", session.Key, body, session.UserId, session.Token, session.SessionId);
            async Task<JsonObject> Ok(JsonObject body)
            {
                var result = await Post(body);
                Assert.True(result.StatusCode == HttpStatusCode.OK, result.Envelope.ToJsonString());
                var response = protocol.DecryptResponseBody(result, session.Key);
                Assert.Equal(body["purchase_num"]!.GetValue<int>().ToString(), response["purchase_num"]?.GetValue<string>());
                Assert.NotNull(response["shop_item"]);
                return response;
            }
            async Task Rejected(JsonObject body, string code)
            {
                var result = await Post(body);
                var error = result.Envelope["error"]!.AsObject();
                Assert.Equal(code, (error["reason"] ?? error["code"])!.GetValue<string>());
                if (error["reason"] is not null)
                {
                    Assert.Equal(HttpStatusCode.OK, result.StatusCode);
                    Assert.Equal("4200", error["code"]!.GetValue<string>());
                }
            }
            first = await Ok(Body(1500501035, 101, "large-ticket-first"));
            Assert.Equal("101", first["purchase_num"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(first, await Ok(Body(1500501035, 101, "large-ticket-first"))));
            var second = await Ok(Body(1500501035, 101, "large-ticket-second"));
            Assert.Equal("202", Assert.Single(second["user_limit_items"]!.AsArray())!["count"]!.GetValue<string>());
            Assert.Equal(41920, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", session.Id));
            Assert.Equal(202, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", session.Id));

            await Ok(Body(1500501034, 200, "large-ticket-stock"));
            await Ok(Body(990050003, 500, "large-growth-stock"));
            await Ok(Body(980050012, 100, "legacy-boundary-material"));
            await Ok(Body(980050012, 101, "large-unlimited-material"));
            Assert.Equal(402, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", session.Id));
            Assert.Equal(500, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=32001;", session.Id));
            Assert.Equal(201, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=1000002;", session.Id));

            var failures = new[]
            {
                (Body(1500501034, 1, "sold-out"), "shop_purchase_limit"),
                (Body(990050003, 1, "growth-sold-out"), "shop_purchase_limit"),
                (Body(990050002, 1, "shortage"), "shop_insufficient_point"),
                (Body(990050030, 101, "unique-batch"), "invalid_specialized_shop_body"),
                (Body(1500501035, 102, "large-ticket-first"), "shop_request_conflict"),
                (Body(1500501035, 1, "invalid/id"), "operation_id_invalid")
            };
            await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET another_point=0 WHERE user_id=@user_id AND totalwar_id=5;", session.Id);
            var ledgerCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id);
            foreach (var (body, code) in failures)
            {
                await Rejected(body, code);
            }
            Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", session.Id));
            Assert.Equal(37920, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", session.Id));
            Assert.Equal(9799, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(6, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/totalwar_shop_buy_item' AND state='completed';", session.Id));
            await scope.ExecuteAsync("""
                UPDATE player_totalwar_statuses SET another_point=2000000 WHERE user_id=@user_id AND totalwar_id=5;
                UPDATE player_asset_balances SET amount=2147483647 WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=32001;
                """, session.Id);
            await Rejected(Body(990050002, 1, "shortage"), "shop_insufficient_point");
            await Rejected(Body(990050002, 101, "growth-overflow"), "shop_asset_limit");
            await Rejected(Body(980050012, int.MaxValue, "count-overflow"), "shop_purchase_limit");
            Assert.Equal(2000000, await scope.ScalarAsync("SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
        }
        using var rebuilt = scope.Factory(SelectLatest);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await MercenarySupportTestScope.LoginAsync(replay, prefix, session.Uuid);
        var response = await replay.PostEncryptedAsync(prefix + "/totalwar/shop_buy_item", resumed.Key,
            Body(1500501035, 101, "large-ticket-first"), resumed.UserId, resumed.Token, resumed.SessionId);
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        Assert.True(JsonNode.DeepEquals(first, replay.DecryptResponseBody(response, resumed.Key)));
        Assert.Equal(402, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", resumed.Id));
    }

    [Theory]
    [InlineData("/api", 16)]
    [InlineData("/api0000", 16)]
    [InlineData("/api", 17)]
    [InlineData("/api0000", 17)]
    public async Task RaidStackablePurchasesUseActualStockAndBalancesWithDurableReplay(string prefix, int raidId)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var offers = new SpecializedGameplayShopCatalog().ForRaid(raidId);
        var ticket = offers.Single(offer => offer.EquipmentId == 30000006);
        var growth = offers.Single(offer => offer.EquipmentId == 32001);
        var potion = offers.Single(offer => offer.EquipmentId == 1000002);
        var limited = offers.Single(offer => offer.EquipmentId == 5000001);
        int group;
        void SelectRaid(IWebHostBuilder builder)
        {
            SelectLatest(builder);
            builder.UseSetting("GameplayPublication:RaidId", raidId.ToString());
        }
        JsonObject Body(SpecializedGameplayShopOffer offer, int quantity, string id) => new()
        {
            ["raid_id"] = raidId.ToString(), ["raid_shop_item_id"] = offer.ShopItemId.ToString(),
            ["purchase_num"] = quantity.ToString(), ["request_id"] = id
        };
        SupportTestSession session;
        JsonObject receipt;
        long points;
        using (var factory = scope.Factory(SelectRaid))
        using (var client = factory.CreateClient())
        {
            var protocol = new ProtocolTestClient(client);
            session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            group = factory.Services.GetRequiredService<RecoveredRaidCatalog>().Raid(raidId).EventGroupId;
            await scope.ExecuteAsync($"""
                INSERT INTO player_raid_statuses(user_id,raid_id,raid_point,total_raid_point,created_at,updated_at)
                VALUES(@user_id,{raidId},1000000,1000000,NOW(),NOW()),(@user_id,1,123,123,NOW(),NOW());
                INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
                VALUES(@user_id,{group},100000000,100000000,NOW());
                """, session.Id);
            async Task<ProtocolHttpResponse> Post(JsonObject body) => await protocol.PostEncryptedAsync(
                prefix + "/raid/shop_buy_item", session.Key, body, session.UserId, session.Token, session.SessionId);
            async Task<JsonObject> Ok(JsonObject body)
            {
                var result = await Post(body);
                Assert.True(result.StatusCode == HttpStatusCode.OK && result.Envelope["error"] is null,
                    result.Envelope.ToJsonString());
                var response = protocol.DecryptResponseBody(result, session.Key);
                Assert.Equal(body["purchase_num"]!.ToString(), response["purchase_num"]!.ToString());
                Assert.Equal(body["raid_shop_item_id"]!.ToString(), response["shop_item"]!["id"]!.ToString());
                return response;
            }
            async Task Rejected(JsonObject body, string code)
            {
                var result = await Post(body);
                Assert.NotNull(result.Envelope["error"]);
                var error = result.Envelope["error"]!.AsObject();
                Assert.Equal(code, (error["reason"] ?? error["code"])!.ToString());
            }
            await Ok(Body(ticket, 99, "raid-tickets-99"));
            await Ok(Body(ticket, 100, "raid-tickets-100"));
            receipt = await Ok(Body(ticket, 101, "raid-tickets-101"));
            Assert.True(JsonNode.DeepEquals(receipt, await Ok(Body(ticket, 101, "raid-tickets-101"))));
            await Ok(Body(ticket, 500, "raid-tickets-500"));
            await Ok(Body(ticket, 9999, "raid-tickets-9999"));
            receipt = await Ok(Body(ticket, 99999, "raid-tickets-99999"));
            var retries = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Ok(Body(ticket, 99999, "raid-tickets-99999"))));
            Assert.All(retries, retry => Assert.True(JsonNode.DeepEquals(receipt, retry)));
            const int totalTickets = 99 + 100 + 101 + 500 + 9999 + 99999;
            Assert.Equal(totalTickets.ToString(), Assert.Single(receipt["user_limit_items"]!.AsArray())!["count"]!.ToString());
            Assert.Equal(totalTickets, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", session.Id));
            await Ok(Body(growth, 99999, "raid-growth-99999"));
            await Ok(Body(potion, 99999, "raid-potion-99999"));
            Assert.Equal(99999 * growth.RewardAmount, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=32001;", session.Id));
            Assert.Equal(99999 * potion.RewardAmount, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=1000002;", session.Id));
            await Rejected(Body(limited, limited.Limit + 1, "raid-stock-too-many"), "shop_purchase_limit");
            await Ok(Body(limited, limited.Limit, "raid-stock-exact"));
            await Rejected(Body(limited, 1, "raid-stock-sold-out"), "shop_purchase_limit");
            await Rejected(Body(ticket, 102, "raid-tickets-101"), "shop_request_conflict");
            await Rejected(Body(ticket, 0, "raid-zero"), "invalid_specialized_shop_body");
            await Rejected(Body(ticket, -1, "raid-negative"), "invalid_specialized_shop_body");
            await Rejected(Body(ticket, int.MaxValue, "raid-count-overflow"), "shop_purchase_limit");
            points = 100000000 - totalTickets * ticket.Price - 99999 * growth.Price - limited.Limit * limited.Price;
            Assert.Equal(points, await scope.ScalarAsync($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={group};", session.Id));
            Assert.Equal(1000000 - 99999 * potion.Price, await scope.ScalarAsync($"SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id={raidId};", session.Id));
            Assert.Equal(123, await scope.ScalarAsync("SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id=1;", session.Id));
            var ledgerCount = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id);
            await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=2147483647 WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=32001;", session.Id);
            await Rejected(Body(growth, 99999, "raid-inventory-overflow"), "shop_asset_limit");
            Assert.Equal(points, await scope.ScalarAsync($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={group};", session.Id));
            await scope.ExecuteAsync($"UPDATE player_event_progress SET event_point=0 WHERE user_id=@user_id AND event_group_id={group};", session.Id);
            await Rejected(Body(growth, 101, "raid-insufficient-points"), "shop_insufficient_point");
            Assert.Equal(ledgerCount, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
            Assert.Equal(9, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/raid_shop_buy_item' AND state='completed';", session.Id));
        }
        using var rebuilt = scope.Factory(SelectRaid);
        using var rebuiltClient = rebuilt.CreateClient();
        var replay = new ProtocolTestClient(rebuiltClient);
        var resumed = await MercenarySupportTestScope.LoginAsync(replay, prefix, session.Uuid);
        var response = await replay.PostEncryptedAsync(prefix + "/raid/shop_buy_item", resumed.Key,
            Body(ticket, 99999, "raid-tickets-99999"), resumed.UserId, resumed.Token, resumed.SessionId);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(JsonNode.DeepEquals(receipt, replay.DecryptResponseBody(response, resumed.Key)));
        Assert.Equal(110798, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=30000006;", resumed.Id));
        Assert.Equal(int.MaxValue, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=32001;", resumed.Id));
        Assert.Equal(0, await scope.ScalarAsync($"SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id={group};", resumed.Id));
    }

    [Theory]
    [InlineData("/api", "totalwar")]
    [InlineData("/api0000", "totalwar")]
    [InlineData("/api", "rescue")]
    [InlineData("/api0000", "rescue")]
    [InlineData("/api", "expedition")]
    [InlineData("/api0000", "expedition")]
    public async Task OtherStackableShopsAccept99999WithExactSettlementAndReplay(string prefix, string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<SpecializedGameplayShopCatalog>();
        var offer = mode switch
        {
            "totalwar" => catalog.ForTotalWar(5).Single(row => row.ShopItemId == 980050012),
            "rescue" => catalog.ForRescue().Single(row => row.EquipmentId == 3000004),
            _ => catalog.ForExpedition().Single(row => row.EquipmentId == 30000006)
        };
        await scope.ExecuteAsync("""
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,82,100000000,100000000,NOW());
            INSERT INTO player_rescue_profiles(user_id,rescue_point,total_rescue_count,updated_at)
            VALUES(@user_id,100000000,0,NOW());
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,created_at,updated_at)
            VALUES(@user_id,5,100000000,100000000,NOW(),NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,1040,0,100000000,NOW()),(@user_id,5000,0,100000000,NOW());
            """, session.Id);
        async Task<JsonObject> BuyQuantity(int quantity, bool nativeInteger = false)
        {
            var body = new JsonObject
            {
                ["purchase_num"] = nativeInteger ? JsonValue.Create(quantity) : JsonValue.Create(quantity.ToString()),
                ["request_id"] = mode + "-quantity-" + quantity
            };
            if (mode == "totalwar")
            {
                body["totalwar_id"] = "5";
                body["totalwar_shop_item_id"] = offer.ShopItemId.ToString();
            }
            else
            {
                body["shop_category"] = offer.ShopCategory.ToString();
                body["shop_item_id"] = offer.ShopItemId.ToString();
            }
            var result = await protocol.PostEncryptedAsync(prefix + (mode == "totalwar"
                ? "/totalwar/shop_buy_item" : "/shop/buy_item"), session.Key, body, session.UserId, session.Token, session.SessionId);
            Assert.True(result.StatusCode == HttpStatusCode.OK && result.Envelope["error"] is null,
                result.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(result, session.Key);
        }
        foreach (var quantity in new[] { 9998, 9999, 10000, 10001 })
        {
            var boundary = await BuyQuantity(quantity, nativeInteger: true);
            Assert.Equal(quantity.ToString(), boundary["purchase_num"]!.ToString());
            Assert.True(JsonNode.DeepEquals(boundary, await BuyQuantity(quantity)));
        }
        var response = await BuyQuantity(99999);
        Assert.Equal("99999", response["purchase_num"]!.ToString());
        Assert.True(JsonNode.DeepEquals(response, await BuyQuantity(99999, nativeInteger: true)));
        const long totalQuantity = 9998 + 9999 + 10000 + 10001 + 99999;
        Assert.Equal(totalQuantity * offer.RewardAmount, await scope.ScalarAsync(
            $"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={offer.RewardType} AND asset_id={offer.EquipmentId};", session.Id));
        var balanceSql = mode == "totalwar"
            ? "SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;"
            : $"SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type={offer.CurrencyType} AND asset_id=0;";
        Assert.Equal(100000000 - totalQuantity * offer.Price, await scope.ScalarAsync(balanceSql, session.Id));
        Assert.Equal(10, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
    }

    [Fact]
    public async Task LegacyNativeShopRetriesStayOnePurchaseAndExplicitNewIdCanBuyAgainImmediately()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,created_at,updated_at)
            VALUES(@user_id,5,1000,1000,NOW(),NOW());
            """, session.Id);
        var body = new JsonObject { ["totalwar_id"] = 5, ["totalwar_shop_item_id"] = 980050001, ["purchase_num"] = 1 };
        var now = DateTimeOffset.UtcNow;
        var first = await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_buy_item", body, null, now, CancellationToken.None);
        await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_list", new JsonObject { ["totalwar_id"] = 5 }, null, now, CancellationToken.None);
        Assert.True(JsonNode.DeepEquals(first, await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_buy_item", body, null, now.AddSeconds(1), CancellationToken.None)));
        Assert.Equal(10, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=2000001;", session.Id));
        body["request_id"] = "native-new-purchase";
        var requests = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => flow.ExecuteAsync(session.StoreSession,
            "totalwar_shop_buy_item", body, null, now.AddSeconds(2), CancellationToken.None)));
        Assert.True(JsonNode.DeepEquals(requests[0], requests[1]));
        Assert.Equal(20, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id=2000001;", session.Id));
        Assert.Equal(990, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route='specialized/totalwar_shop_buy_item' AND state='completed';", session.Id));
    }

    [Fact]
    public async Task WikiShelvesUnlockTiersAndGrantRealMaterialsAndPiecesOnlyOnce()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        await scope.ExecuteAsync("""
            INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
                another_point,total_another_point,created_at,updated_at)
            VALUES(@user_id,5,300,300,50000,50000,NOW(),NOW());
            INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
            VALUES(@user_id,82,30000,30000,NOW());
            """, session.Id);
        var now = DateTimeOffset.UtcNow;
        var initialShelf = await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_list",
            new JsonObject { ["totalwar_id"] = 5 }, null, now, CancellationToken.None);
        Assert.Contains(initialShelf["shop"]!["enable_item_ids"]!.AsArray(), row => row!.GetValue<string>() == "980050003");
        Assert.DoesNotContain(initialShelf["shop"]!["enable_item_ids"]!.AsArray(), row => row!.GetValue<string>() == "900010159");
        var locked = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, false, 5,
            900010159, "locked-contribution-mirror", now));
        Assert.Equal("shop_item_not_unlocked", locked.Code);
        Assert.Equal(30000, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", session.Id));
        Assert.Equal(50000, await scope.ScalarAsync("SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        await Buy(flow, session, false, 5, 900010158, "first-contribution-mirror", now);
        await Buy(flow, session, false, 5, 900010159, "second-contribution-mirror", now);
        Assert.Equal(0, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=82;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND equipment_id=31332;", session.Id));
        var first = await Buy(flow, session, false, 5, 980050002, "first-gold", now);
        Assert.Equal("1", first["user_growth_equipments"]!.AsArray().Single(row => row!["equipment_id"]!.GetValue<string>() == "33001")!["num"]!.GetValue<string>());
        var second = await Buy(flow, session, false, 5, 980050003, "second-gold", now);
        Assert.True(JsonNode.DeepEquals(second, await Buy(flow, session, false, 5, 980050003, "second-gold", now)));
        Assert.Equal(2, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=33001;", session.Id));
        var souls = await Buy(flow, session, false, 5, 980050001, "souls", now);
        Assert.Equal("10", souls["user_items"]!.AsArray().Single(row => row!["item_id"]!.GetValue<string>() == "2000001")!["item_num"]!.GetValue<string>());
        var piece = await Buy(flow, session, false, 5, 990050030, "dust-piece", now);
        Assert.Single(piece["user_totalwar_pieces"]!.AsArray());
        Assert.Equal("5", piece["user_totalwar_pieces"]![0]!["rarity"]!.GetValue<string>());
        Assert.Equal("101", piece["user_totalwar_pieces"]![0]!["totalwar_piece_element_id"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(piece, await Buy(flow, session, false, 5, 990050030, "dust-piece", now)));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_totalwar_pieces WHERE user_id=@user_id;", session.Id));
        Assert.Equal(41000, await scope.ScalarAsync("SELECT another_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        Assert.Equal(205, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
        var shelf = await flow.ExecuteAsync(session.StoreSession, "totalwar_shop_list",
            new JsonObject { ["totalwar_id"] = 5 }, null, now, CancellationToken.None);
        Assert.Contains(shelf["shop"]!["enable_item_ids"]!.AsArray(), row => row!.GetValue<string>() == "980050003");
        Assert.Contains(shelf["shop"]!["enable_item_ids"]!.AsArray(), row => row!.GetValue<string>() == "990050002");
    }

    [Fact]
    public async Task NativeShopsPersistAtomicGrantsLimitsAndOperationReplayAcrossRestart()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var raidOffer = new SpecializedGameplayShopCatalog().ForRaid(17).Single(offer => offer.ShopItemId == 130170004);
        SupportTestSession session;
        JsonObject original;
        var now = DateTimeOffset.UtcNow;
        using (var factory = scope.Factory(SelectLatest))
        {
            using var client = factory.CreateClient();
            session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
            var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
            await scope.ExecuteAsync("""
                INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at)
                VALUES(@user_id,94,100000,100000,NOW()),(@user_id,82,10000,10000,NOW());
                INSERT INTO player_raid_statuses(user_id,raid_id,raid_point,total_raid_point,created_at,updated_at)
                VALUES(@user_id,17,777,777,NOW(),NOW());
                INSERT INTO player_totalwar_statuses(user_id,totalwar_id,totalwar_point,total_totalwar_point,
                    another_point,total_another_point,created_at,updated_at)
                VALUES(@user_id,5,5000,5000,5000,5000,NOW(),NOW());
                """, session.Id);
            now = DateTimeOffset.UtcNow;
            var firstList = await flow.ExecuteAsync(session.StoreSession, "raid_shop_list",
                new JsonObject { ["raid_id"] = 17 }, null, now, CancellationToken.None);
            Assert.Equal(new[] { "shop", "daily_shop", "event_shop", "user_raid_status", "user_events" }, firstList.Select(pair => pair.Key));
            Assert.Equal(65, firstList["shop"]!["items"]!.AsArray().Count); // Later price tiers stay locked.
            Assert.Equal(84, firstList["shop"]!["user_limit_items"]!.AsArray().Count);
            Assert.Empty(firstList["daily_shop"]!["items"]!.AsArray());

            original = await Buy(flow, session, true, 17, 130170004, "raid-original", now, raidOffer.Limit);
            Assert.Equal("201", original["shop_category"]!.GetValue<string>());
            Assert.Null(original["daily_item"]);
            Assert.Null(original["event_item"]);
            Assert.Equal(raidOffer.Limit, original["user_equipments"]!.AsArray().Count);
            var mirror = original["user_equipments"]!.AsArray()[0]!;
            Assert.Equal("31366", mirror["equipment_id"]!.GetValue<string>());
            Assert.Equal("50", mirror["level"]!.GetValue<string>());
            Assert.Equal("4", mirror["extended_count"]!.GetValue<string>());
            Assert.All(mirror["skills"]!.AsArray(), skill => Assert.Equal("2", skill!["skill_level"]!.GetValue<string>()));
            Assert.Equal(100000 - raidOffer.Price * raidOffer.Limit, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=94;", session.Id));
            Assert.Equal(777, await scope.ScalarAsync("SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id=17;", session.Id));
            Assert.Equal(32460, await scope.ScalarAsync("SELECT MIN(exp) FROM player_equipments WHERE user_id=@user_id AND equipment_id=31366;", session.Id));

            Assert.True(JsonNode.DeepEquals(original, await Buy(flow, session, true, 17, 130170004, "raid-original", now, raidOffer.Limit)));
            var limit = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, true, 17, 130170004, "raid-limit", now));
            Assert.Equal("shop_purchase_limit", limit.Code);
            var conflict = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, true, 17, 130170005, "raid-original", now));
            Assert.Equal("shop_request_conflict", conflict.Code);
            Assert.Equal(raidOffer.Limit, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", session.Id));
            Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));

            var totalEvent = await Buy(flow, session, false, 5, 900010158, "total-event", now);
            Assert.Equal("1032", totalEvent["shop_item"]!["use_item_type"]!.GetValue<string>());
            Assert.Equal(5000, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            var totalPoint = await Buy(flow, session, false, 5, 900030058, "total-point", now);
            Assert.Equal("11001", totalPoint["shop_item"]!["use_item_type"]!.GetValue<string>());
            Assert.Equal("4970", totalPoint["user_totalwar_status"]!["totalwar_point"]!.GetValue<string>());
            Assert.Equal("5000", totalPoint["user_totalwar_status"]!["another_point"]!.GetValue<string>());
            Assert.Equal(4970, await scope.ScalarAsync("SELECT totalwar_point FROM player_totalwar_statuses WHERE user_id=@user_id AND totalwar_id=5;", session.Id));
            await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET totalwar_point=0 WHERE user_id=@user_id AND totalwar_id=5;", session.Id);
            var shortage = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, false, 5, 900030059, "total-shortage", now));
            Assert.Equal("shop_insufficient_point", shortage.Code);
            Assert.Equal(raidOffer.Limit + 2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", session.Id));
            Assert.Equal(6, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
        }

        using (var factory = scope.Factory(SelectLatest))
        {
            using var client = factory.CreateClient();
            var current = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api", session.Uuid);
            var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
            Assert.True(JsonNode.DeepEquals(original, await Buy(flow, current, true, 17, 130170004, "raid-original", now, raidOffer.Limit)));
            var shelf = await flow.ExecuteAsync(current.StoreSession, "raid_shop_list",
                new JsonObject { ["raid_id"] = 17 }, null, now, CancellationToken.None);
            var limits = shelf["shop"]!["user_limit_items"]!.AsArray();
            Assert.Equal(raidOffer.Limit.ToString(), limits.Single(item => item!["raid_shop_item_id"]!.GetValue<string>() == "130170004")!["count"]!.GetValue<string>());
            Assert.DoesNotContain(shelf["shop"]!["enable_item_ids"]!.AsArray(), item => item!.GetValue<string>() == "130170004");
            await scope.ExecuteAsync("UPDATE player_totalwar_statuses SET totalwar_point=5000,total_totalwar_point=10000 WHERE user_id=@user_id AND totalwar_id=5;", current.Id);
            var failedReplay = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, current, false, 5, 900030059, "total-shortage", now));
            Assert.Equal("shop_insufficient_point", failedReplay.Code);
            Assert.Equal(raidOffer.Limit + 2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", current.Id));
        }
    }

    [Fact]
    public async Task ConcurrentPurchasesRespectCurrentStockAndOtherEventsCannotBuy()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        var offer = new SpecializedGameplayShopCatalog().ForRaid(17).Single(item => item.ShopItemId == 130170004);
        await scope.ExecuteAsync("INSERT INTO player_event_progress(user_id,event_group_id,event_point,total_event_point,updated_at) VALUES(@user_id,94,100000,100000,NOW());", session.Id);
        var now = DateTimeOffset.UtcNow;
        async Task<bool> Attempt(string operation)
        {
            try { await Buy(flow, session, true, 17, 130170004, operation, now, offer.Limit); return true; }
            catch (ProtocolException exception) when (exception.Code == "shop_purchase_limit") { return false; }
        }
        var results = await Task.WhenAll(Attempt("parallel-one"), Attempt("parallel-two"));
        Assert.Single(results, success => success);
        Assert.Equal(offer.Limit, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", session.Id));
        Assert.Equal(100000 - offer.Price * offer.Limit, await scope.ScalarAsync("SELECT event_point FROM player_event_progress WHERE user_id=@user_id AND event_group_id=94;", session.Id));
        var otherEvent = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, true, 16, 140160001, "old-event", now));
        Assert.Equal("specialized_shop_not_published", otherEvent.Code);
        var oldItem = await Assert.ThrowsAsync<ProtocolException>(() => Buy(flow, session, true, 17, 140170001, "unknown-item", now));
        Assert.Equal("shop_item_not_available", oldItem.Code);
    }

    [Fact]
    public async Task CurrentRaidIncenseShelfSpendsCurrentRaidBalanceAndRetainsNativeProductId()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(SelectLatest);
        using var client = factory.CreateClient();
        var session = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = factory.Services.GetRequiredService<SpecializedGameplayShopService>();
        await scope.ExecuteAsync("""
            INSERT INTO player_raid_statuses(user_id,raid_id,raid_point,total_raid_point,created_at,updated_at)
            VALUES(@user_id,17,5000,5000,NOW(),NOW()),(@user_id,16,123,123,NOW(),NOW());
            """, session.Id);
        var response = await Buy(flow, session, true, 17, 970170004, "current-incense", DateTimeOffset.UtcNow);
        Assert.Equal("970170004", response["shop_item"]!["id"]!.GetValue<string>());
        Assert.Equal("17", response["shop_item"]!["raid_id"]!.GetValue<string>());
        Assert.Equal("7001", response["shop_item"]!["use_item_type"]!.GetValue<string>());
        Assert.Equal("4970", response["user_raid_status"]!["raid_point"]!.GetValue<string>());
        Assert.Equal(123, await scope.ScalarAsync("SELECT raid_point FROM player_raid_statuses WHERE user_id=@user_id AND raid_id=16;", session.Id));
        Assert.Equal(-30, await scope.ScalarAsync("SELECT delta FROM player_asset_ledger WHERE user_id=@user_id AND assortment_type=7001;", session.Id));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task GenericRescueShopKeepsMixedShelvesAndAtomicallySpendsCanonicalBalance(string prefix, bool permanent)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder =>
        {
            SelectLatest(builder);
            if (permanent)
            {
                var start = DateTimeOffset.UtcNow.AddMonths(-2);
                builder.UseSetting("GameplayPublication:EnforceWindow", "true");
                builder.UseSetting("GameplayPublication:EnableRescue", "true");
                builder.UseSetting("GameplayPublication:EnablePermanentRescue", "true");
                builder.UseSetting("GameplayPublication:StartsAtUtc", start.ToString("O"));
                builder.UseSetting("GameplayPublication:EndsAtUtc", start.AddMonths(1).ToString("O"));
            }
        });
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await scope.ExecuteAsync("""
            INSERT INTO player_rescue_profiles(user_id,rescue_point,total_rescue_count,updated_at)
            VALUES(@user_id,10000,7,NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES(@user_id,1040,0,500,NOW());
            """, session.Id);
        async Task<ProtocolHttpResponse> Post(string route, JsonObject body) => await protocol.PostEncryptedAsync(
            prefix + route, session.Key, body, session.UserId, session.Token, session.SessionId);
        var list = await Post("/shop/list", new JsonObject { ["shop_categories"] = new JsonArray("1", "9") });
        Assert.True(list.StatusCode == HttpStatusCode.OK, list.Envelope.ToJsonString());
        var listed = protocol.DecryptResponseBody(list, session.Key);
        Assert.Equal("500", listed["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        var shelf = listed["shop"]!.AsObject();
        Assert.Equal(38, shelf["items"]!.AsArray().Count(item => item!["shop_category"]!.GetValue<string>() == "9"));
        Assert.Contains(shelf["items"]!.AsArray(), item => item!["shop_category"]!.GetValue<string>() == "1");
        JsonObject Body(int itemId, string requestId) => new()
        {
            ["shop_category"] = "9", ["shop_item_id"] = itemId.ToString(),
            ["purchase_num"] = "1", ["request_id"] = requestId
        };
        var first = await Post("/shop/buy_item", Body(180010004, "rescue-first"));
        Assert.True(first.StatusCode == HttpStatusCode.OK, first.Envelope.ToJsonString());
        var purchased = protocol.DecryptResponseBody(first, session.Key);
        Assert.Equal("1040", purchased["shop_item"]!["use_item_type"]!.GetValue<string>());
        Assert.Equal("31016", Assert.Single(purchased["user_equipments"]!.AsArray())!["equipment_id"]!.GetValue<string>());
        Assert.Equal("0", purchased["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        Assert.Equal("0", purchased["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        var replay = await Post("/shop/buy_item", Body(180010004, "rescue-first"));
        Assert.True(JsonNode.DeepEquals(purchased, protocol.DecryptResponseBody(replay, session.Key)));
        Assert.Equal(0, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT rescue_point FROM player_rescue_profiles WHERE user_id=@user_id;", session.Id));
        Assert.Equal(7, await scope.ScalarAsync("SELECT total_rescue_count FROM player_rescue_profiles WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", session.Id));
        Assert.Equal(2, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop';", session.Id));
        var soldOut = await Post("/shop/buy_item", Body(180010004, "rescue-limit"));
        Assert.Equal("shop_purchase_limit", soldOut.Envelope["error"]!["code"]!.GetValue<string>());
        var shortage = await Post("/shop/buy_item", Body(180010005, "rescue-shortage"));
        Assert.Equal("shop_insufficient_point", shortage.Envelope["error"]!["code"]!.GetValue<string>());
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=5000 WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", session.Id);
        var failedReplay = await Post("/shop/buy_item", Body(180010005, "rescue-shortage"));
        Assert.Equal("shop_insufficient_point", failedReplay.Envelope["error"]!["code"]!.GetValue<string>());
        Assert.Equal(5000, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", session.Id));

        var treasurePurchase = await Post("/shop/buy_item", Body(960090003, "rescue-treasure"));
        Assert.True(treasurePurchase.StatusCode == HttpStatusCode.OK, treasurePurchase.Envelope.ToJsonString());
        var treasure = protocol.DecryptResponseBody(treasurePurchase, session.Key);
        Assert.Equal("10201", treasure["shop_item"]!["sale_any_type"]!.GetValue<string>());
        Assert.Equal("1", Assert.Single(treasure["user_treasures"]!.AsArray(),
            row => row!["treasure_id"]!.GetValue<string>() == "100004")!["item_num"]!.GetValue<string>());
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10201 AND asset_id=100004;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=10101 AND asset_id=100004;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='specialized_shop' AND assortment_type=10201 AND asset_id=100004 AND delta=1;", session.Id));
        var treasureReplay = await Post("/shop/buy_item", Body(960090003, "rescue-treasure"));
        Assert.True(JsonNode.DeepEquals(treasure, protocol.DecryptResponseBody(treasureReplay, session.Key)));
        await scope.ExecuteAsync("""
            UPDATE player_operations SET response_json=(response_json::jsonb - 'updated_user_data')::text
            WHERE user_id=@user_id AND route='specialized/rescue_shop_buy_item';
            """, session.Id);
        var oldReplay = await Post("/shop/buy_item", Body(180010004, "rescue-first"));
        var refreshed = protocol.DecryptResponseBody(oldReplay, session.Key);
        Assert.Equal("4950", refreshed["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id;", session.Id));
        var home = await Post("/user/home", new JsonObject());
        Assert.True(home.StatusCode == HttpStatusCode.OK, home.Envelope.ToJsonString());
        Assert.Equal("4950", protocol.DecryptResponseBody(home, session.Key)["updated_user_data"]!["user_rescue_status"]!["rescue_point"]!.GetValue<string>());
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var preload = await Post("/user/preload", new JsonObject());
        Assert.True(preload.StatusCode == HttpStatusCode.OK, preload.Envelope.ToJsonString());
        Assert.Equal("1", Assert.Single(protocol.DecryptResponseBody(preload, session.Key)["user_treasures"]!.AsArray(),
            row => row!["treasure_id"]!.GetValue<string>() == "100004")!["item_num"]!.GetValue<string>());
        Assert.Equal(4950, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", session.Id));
    }

    private static Task<JsonObject> Buy(SpecializedGameplayShopService flow, SupportTestSession session,
        bool raid, int eventId, int itemId, string operation, DateTimeOffset now, int quantity = 1) =>
        flow.ExecuteAsync(session.StoreSession, raid ? "raid_shop_buy_item" : "totalwar_shop_buy_item",
            new JsonObject
            {
                [raid ? "raid_id" : "totalwar_id"] = eventId,
                [raid ? "raid_shop_item_id" : "totalwar_shop_item_id"] = itemId,
                ["purchase_num"] = quantity.ToString()
            }, operation, now, CancellationToken.None);

    private static void SelectLatest(IWebHostBuilder builder)
    {
        builder.UseSetting("GameplayPublication:EnforceWindow", "false");
        builder.UseSetting("GameplayPublication:RaidId", "17");
        builder.UseSetting("GameplayPublication:TotalWarId", "5");
    }
}
