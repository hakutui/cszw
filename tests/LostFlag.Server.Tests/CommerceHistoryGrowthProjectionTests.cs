using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CommerceHistoryGrowthProjectionTests
{
    [Fact]
    public async Task ShopBackfillPreservesResetInheritedBulkAndReceiptRepairSemantics()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(197);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        const long user = 700001;
        const string specialized = "specialized/totalwar_shop_buy_item";
        var reset = DateTimeOffset.Parse("2026-11-07T07:31:22.123456Z");
        await Operation(connection, user, specialized, "before", Shop(10, 2, 3), reset.AddMilliseconds(-1));
        await Operation(connection, user, specialized, "at", Shop(10, 3, 3), reset);
        await Operation(connection, user, specialized, "next-day", Shop(10, 5, 3), reset.AddDays(1));
        await Operation(connection, user, specialized, "inherited", Shop(20, 7, 2), reset.AddMonths(-1));
        await Operation(connection, user, specialized, "lifetime", Shop(30, 11, 3), reset.AddMonths(-1));
        var monthStart = RuinCommonKeyShopCatalog.MonthStart(reset);
        var monthEnd = RuinCommonKeyShopCatalog.MonthEnd(reset);
        await Operation(connection, user, "ruin/shop_buy_item", "common-old", Ruin(3), monthStart.AddMilliseconds(-1));
        await Operation(connection, user, "ruin/shop_buy_item", "common-at", Ruin(2), monthStart);
        await Operation(connection, user, "ruin/shop_buy_item", "common-end", Ruin(7), monthEnd);
        await Operation(connection, user, "ruin/shop_buy_item", "event-old",
            new JsonObject { ["event_item"] = new JsonObject { ["id"] = "940010001" }, ["purchase_num"] = "4" }, monthStart.AddYears(-1));
        await Operation(connection, user, "shop/bulk_buy", "bulk", new JsonObject
        {
            ["purchased_items"] = new JsonArray(
                new JsonObject { ["shop_item_id"] = RuinCommonKeyShopCatalog.OfferId.ToString(), ["purchase_num"] = "3" },
                new JsonObject { ["shop_item_id"] = "123", ["purchase_num"] = "99" })
        }, monthStart.AddDays(1));
        await PostgresTestEnvironment.MigrateAsync(Configuration(scope), default);

        async Task<Dictionary<int, int>> SpecializedCounts()
        {
            await using var transaction = await connection.BeginTransactionAsync();
            var counts = await SpecializedGameplayShopService.ReadPurchasesAsync(connection, transaction,
                user, specialized, 3, [10], reset, default, [20]);
            await transaction.CommitAsync();
            return counts;
        }
        var initial = await SpecializedCounts();
        Assert.Equal(8, initial[10]);
        Assert.Equal(7, initial[20]);
        Assert.Equal(11, initial[30]);
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            var counts = await RuinKeyShopService.ReadPurchasesAsync(connection, transaction, user, reset, default);
            Assert.Equal(5, counts[RuinCommonKeyShopCatalog.OfferId]);
            Assert.Equal(4, counts[940010001]);
            Assert.DoesNotContain(123, counts.Keys);
            await transaction.CommitAsync();
        }
        // An identical receipt update/replay cannot double the projection.
        await Sql(connection, "UPDATE player_operations SET updated_at=updated_at+interval '1 second' WHERE user_id=700001;");
        Assert.Equal(8, (await SpecializedCounts())[10]);
        await Sql(connection, """
            UPDATE player_operations SET response_json=jsonb_set(response_json::jsonb,'{purchase_num}','"13"')::text
            WHERE user_id=700001 AND operation_id='at';
            """);
        Assert.Equal(18, (await SpecializedCounts())[10]);
        await using (var transaction = await connection.BeginTransactionAsync())
        {
            await Operation(connection, user, specialized, "rolled-back", Shop(10, 50, 3), reset, transaction);
            await transaction.RollbackAsync();
        }
        Assert.Equal(18, (await SpecializedCounts())[10]);
        await Sql(connection, "DELETE FROM player_operations WHERE user_id=700001 AND operation_id='at';");
        Assert.Equal(5, (await SpecializedCounts())[10]);
    }

    [Fact]
    public async Task WindowedEventStockMatchesLegacyAcrossGroupsAndExactDailyBoundary()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        var config = Configuration(scope);
        var player = await CreatePlayer(config);
        var options = new GameplayPublicationOptions
        {
            EnableRaid = true, EnforceWindow = true, EnableRaidMonthlyCalendar = true,
            RaidSequenceStartAtUtc = DateTimeOffset.Parse("2026-10-19T14:39:41Z"),
            RaidFirstBattleEndAtUtc = DateTimeOffset.Parse("2026-11-30T16:00:00Z")
        };
        var now = DateTimeOffset.Parse("2026-11-07T21:00:00Z");
        var start = now.AddDays(-1);
        var end = now.AddDays(1);
        var store = new PostgresEventShopStore(config, publication: options);
        var revision = await store.CreateDraftAsync(5, EventShopPolicy.LaunchEvent5SharedV2, now, default);
        var offerConfig = RaidTicketEventShopPolicy.Append(EventShopPolicy.GetConfigForEventGroup(
            revision.ConfigVersion, 5, start), options, now, start, end);
        var ticket = offerConfig.Offers.First(offer => RaidTicketEventShopPolicy.IsTicketOffer(offer.ShopItemId));
        var boundary = EventShopPolicy.PurchaseWindowStart(offerConfig, ticket, start, now, end);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        async Task Order(int item, int group, int count, DateTimeOffset at)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO event_shop_orders(order_id,user_id,revision_id,event_group_id,shop_item_id,
                    request_key,purchase_num,currency_cost,created_at)
                VALUES(@id,@user,@revision,@group,@item,@key,@count,1,@at);
                """, connection);
            command.Parameters.AddWithValue("id", Guid.NewGuid());
            command.Parameters.AddWithValue("user", player.UserId);
            command.Parameters.AddWithValue("revision", revision.RevisionId);
            command.Parameters.AddWithValue("group", group);
            command.Parameters.AddWithValue("item", item);
            command.Parameters.AddWithValue("key", Guid.NewGuid().ToString());
            command.Parameters.AddWithValue("count", count);
            command.Parameters.AddWithValue("at", at);
            await command.ExecuteNonQueryAsync();
        }
        await Order(ticket.ShopItemId, 5, 13, boundary.AddMilliseconds(-1));
        await Order(ticket.ShopItemId, 5, 2, boundary);
        await Order(ticket.ShopItemId - 20, 3, 3, now);
        await Order(ticket.ShopItemId, 5, 17, now.AddMilliseconds(1));
        var legacy = await store.GetPlayerStateAsync(player.UserId, revision, default);
        var windowed = await store.GetPlayerStateAsync(player.UserId, revision, start, now, end, default);
        Assert.Empty(windowed.TimedPurchases);
        Assert.Equal(5, EventShopPolicy.PurchasedCount(offerConfig, ticket, windowed, start, now, end));
        foreach (var offer in offerConfig.Offers)
            Assert.Equal(EventShopPolicy.PurchasedCount(offerConfig, offer, legacy, start, now, end),
                EventShopPolicy.PurchasedCount(offerConfig, offer, windowed, start, now, end));
    }

    [Fact]
    public async Task NiceBackfillAndBoundedPageKeepCreatedAndBlockVisibilityDynamic()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync(197);
        var config = Configuration(scope);
        var receiver = await CreatePlayer(config);
        var first = await CreatePlayer(config);
        var second = await CreatePlayer(config);
        var hidden = await CreatePlayer(config);
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        async Task History(PlayerRecord sender, int count, int offset)
        {
            await using var command = new NpgsqlCommand("""
                INSERT INTO friend_nice_history(sender_user_id,receiver_user_id,business_date,received_at,revision)
                SELECT @sender,@receiver,DATE '2026-10-01'+n,
                    TIMESTAMPTZ '2026-10-01Z'+n*interval '24 hours','friend-nice-local/v1'
                FROM generate_series(@offset+1,@offset+@count) AS n;
                """, connection);
            command.Parameters.AddWithValue("sender", sender.UserId);
            command.Parameters.AddWithValue("receiver", receiver.UserId);
            command.Parameters.AddWithValue("offset", offset);
            command.Parameters.AddWithValue("count", count);
            await command.ExecuteNonQueryAsync();
        }
        await History(first, 10, 0);
        await History(second, 5, 10);
        await History(hidden, 3, 20);
        await Sql(connection, $"UPDATE players SET is_created=false WHERE user_id={hidden.UserId};");
        await PostgresTestEnvironment.MigrateAsync(config, default);
        var store = new PostgresFriendSocialStore(config, FriendSocialLimits.Default, new FriendNiceRules(100, 3));
        var session = new FriendSession(receiver.UserId, receiver.AccessToken, receiver.SessionId, receiver.DeviceUuid);
        var initial = (await store.ReadNiceHistoryAsync(session, default))!;
        Assert.Equal(15, initial.ReceivedCount);
        Assert.Equal(3, initial.Entries.Count);
        Assert.All(initial.Entries, entry => Assert.Equal(second.UserId, entry.Sender.UserId));
        await Sql(connection, $"""
            INSERT INTO friend_relationships(low_user_id,high_user_id,low_user_blocked,revision)
            VALUES(LEAST({receiver.UserId},{second.UserId}),GREATEST({receiver.UserId},{second.UserId}),
                true,'friend-relationships-local/v1');
            """);
        var blocked = (await store.ReadNiceHistoryAsync(session, default))!;
        Assert.Equal(10, blocked.ReceivedCount);
        Assert.Equal(3, blocked.Entries.Count);
        Assert.All(blocked.Entries, entry => Assert.Equal(first.UserId, entry.Sender.UserId));
        await Sql(connection, $"UPDATE players SET is_created=false WHERE user_id={first.UserId};");
        var none = (await store.ReadNiceHistoryAsync(session, default))!;
        Assert.Equal(0, none.ReceivedCount);
        Assert.Empty(none.Entries);
        await Sql(connection, $"""
            UPDATE friend_relationships SET low_user_blocked=false WHERE low_user_id={receiver.UserId};
            DELETE FROM friend_nice_history WHERE sender_user_id={second.UserId} AND business_date=DATE '2026-10-16';
            """);
        Assert.Equal(4, (await store.ReadNiceHistoryAsync(session, default))!.ReceivedCount);
    }

    private static IConfiguration Configuration(MercenarySupportTestScope scope) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build();

    private static async Task<PlayerRecord> CreatePlayer(IConfiguration configuration)
    {
        var players = new PostgresPlayerStore(configuration);
        var player = await players.GetOrCreatePendingAsync($"commerce-{Guid.NewGuid():N}", default);
        await players.MarkCreatedAsync(player.UserId, player.AccessToken, default);
        return await players.LoginAsync(player.UserId, default);
    }

    private static JsonObject Shop(int item, int count, int eventId) => new()
    {
        ["shop_item"] = new JsonObject { ["id"] = item.ToString(), ["raid_id"] = "0", ["totalwar_id"] = eventId.ToString() },
        ["purchase_num"] = count.ToString()
    };
    private static JsonObject Ruin(int count) => new()
    {
        ["shop_item"] = new JsonObject { ["id"] = RuinCommonKeyShopCatalog.OfferId.ToString() },
        ["purchase_num"] = count.ToString()
    };
    private static async Task Operation(NpgsqlConnection connection, long user, string route, string id,
        JsonObject response, DateTimeOffset at, NpgsqlTransaction? transaction = null)
    {
        await using var command = new NpgsqlCommand("""
            INSERT INTO player_operations(user_id,route,operation_id,request_fingerprint,state,response_json,
                created_at,updated_at,completed_at)
            VALUES(@user,@route,@id,'commerce-test','completed',@response,@at,@at,@at);
            """, connection, transaction);
        command.Parameters.AddWithValue("user", user);
        command.Parameters.AddWithValue("route", route);
        command.Parameters.AddWithValue("id", id);
        command.Parameters.AddWithValue("response", response.ToJsonString());
        command.Parameters.AddWithValue("at", at);
        await command.ExecuteNonQueryAsync();
    }
    private static async Task Sql(NpgsqlConnection connection, string sql)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
