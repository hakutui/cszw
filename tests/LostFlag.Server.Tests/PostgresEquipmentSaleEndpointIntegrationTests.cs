using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentSaleEndpointIntegrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OverflowStillSellsMirrorWithBothWalletsFull(bool bulk)
    {
        await using var scope = await PostgresEquipmentSaleEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        const string prefix = "/api0000";
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
            INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at)
            VALUES (@user_id,11001,0,1,0,0,NOW(),NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES (@user_id,1101,0,1000000001,NOW()),(@user_id,9000,0,99999999,NOW())
            ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;
            """);
        var body = new JsonObject { ["user_id"] = userId };
        if (bulk)
        {
            var preview = await protocol.PostEncryptedAsync(prefix+"/equipment/bulk_sale_preview", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["rarities"] = new JsonArray(1,2,3) },
                session.UserId, session.AccessToken, session.SessionId);
            body["preview_token"] = protocol.DecryptResponseBody(preview, session.CryptoKey)["preview_token"]!.DeepClone();
        }
        else
        {
            var auth = await scope.CountAsync("SELECT auth_id::bigint FROM player_equipments WHERE user_id=@user_id AND equipment_id=11001", userId);
            body["auth_ids"] = new JsonArray(auth);
            body["growth_equipment_info"] = new JsonArray();
        }
        var route = prefix + (bulk ? "/equipment/bulk_sale" : "/equipment/sale");
        var sold = await protocol.PostEncryptedAsync(route, session.CryptoKey, body, session.UserId, session.AccessToken,
            session.SessionId, operationId: "overflow-mirror");
        var receipt = protocol.DecryptResponseBody(sold, session.CryptoKey);
        Assert.Equal("0", receipt["sales"]![0]!["any_num"]!.ToString());
        Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL", userId));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id AND source_kind='equipment_sale_master_57701_local_v1'", userId));
    }

    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task MixedMirrorsAwardOneTwoTenMikujiAtomicallyAndReplayDoesNotOverwriteBalances(string prefix, bool bulk)
    {
        await using var scope = await PostgresEquipmentSaleEndpointScope.CreateAsync();
        using var factory = scope.CreateFactory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
            INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at)
            VALUES (@user_id,31001,0,1,0,0,NOW(),NOW()),(@user_id,31101,0,1,0,0,NOW(),NOW()),
                   (@user_id,11001,0,1,0,0,NOW(),NOW()),(@user_id,21001,0,1,0,0,NOW(),NOW());
            INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
            VALUES (@user_id,2501,33001,3,NOW());
            """);
        JsonObject body;
        if (bulk)
        {
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId,
                "UPDATE player_equipments SET extended_count=5 WHERE user_id=@user_id AND equipment_id=31101;");
            var preview = await protocol.PostEncryptedAsync(prefix+"/equipment/bulk_sale_preview", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["rarities"] = new JsonArray(1,2,3) },
                session.UserId, session.AccessToken, session.SessionId);
            var quote = protocol.DecryptResponseBody(preview, session.CryptoKey);
            Assert.Equal(23, quote["total_mikuji_point"]!.GetValue<long>());
            // A pending quote from the gold-only release must be refreshed, not silently repriced.
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
                UPDATE equipment_bulk_sale_previews
                SET snapshot_json=replace(snapshot_json,'"MikujiPoint":23','"MikujiPoint":20')
                WHERE user_id=@user_id AND completed_at IS NULL;
                """);
            var stale = await protocol.PostEncryptedAsync(prefix+"/equipment/bulk_sale", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["preview_token"] = quote["preview_token"]!.DeepClone() },
                session.UserId, session.AccessToken, session.SessionId, operationId: "mikuji-old-quote");
            Assert.Contains("equipment_bulk_sale_refresh", stale.Envelope.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL", userId));
            preview = await protocol.PostEncryptedAsync(prefix+"/equipment/bulk_sale_preview", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["rarities"] = new JsonArray(1,2,3) },
                session.UserId, session.AccessToken, session.SessionId);
            quote = protocol.DecryptResponseBody(preview, session.CryptoKey);
            Assert.Equal(23, quote["total_mikuji_point"]!.GetValue<long>());
            body = new JsonObject { ["user_id"] = userId, ["preview_token"] = quote["preview_token"]!.DeepClone() };
        }
        else
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT auth_id FROM player_equipments WHERE user_id=@user_id ORDER BY auth_id", connection);
            command.Parameters.AddWithValue("user_id", userId);
            await using var reader = await command.ExecuteReaderAsync();
            var ids = new JsonArray();
            while (await reader.ReadAsync()) ids.Add(reader.GetInt32(0));
            body = new JsonObject { ["user_id"] = userId, ["auth_ids"] = ids,
                ["growth_equipment_info"] = new JsonArray(new JsonObject { ["equipment_id"] = 33001, ["num"] = 3 }) };
        }
        var route = prefix + (bulk ? "/equipment/bulk_sale" : "/equipment/sale");
        await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
            CREATE FUNCTION reject_mikuji_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'test mikuji receipt failure'; END $$;
            CREATE TRIGGER reject_mikuji_receipt BEFORE INSERT ON equipment_sale_orders
            FOR EACH ROW EXECUTE FUNCTION reject_mikuji_receipt();
            """);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => protocol.PostEncryptedAsync(
            route, session.CryptoKey, body, session.UserId, session.AccessToken,
            session.SessionId, operationId: "mikuji-sale-failure"));
        Assert.Contains("HTTP 500", failure.Message);
        Assert.Contains("test mikuji receipt failure", failure.Message);
        Assert.Equal(0, await scope.CountAsync("SELECT COALESCE(SUM(amount),0)::bigint FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=9000", userId));
        Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL", userId));
        await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, "DROP TRIGGER reject_mikuji_receipt ON equipment_sale_orders;");
        var sold = await protocol.PostEncryptedAsync(route, session.CryptoKey, body, session.UserId, session.AccessToken,
            session.SessionId, operationId: "mikuji-sale-success");
        Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
        var result = protocol.DecryptResponseBody(sold, session.CryptoKey);
        Assert.Equal("23", result["user_status"]!["dust"]!.ToString());
        Assert.Equal("23", Assert.Single(result["sales"]!.AsArray(), x => x?["any_type"]?.ToString() == "9000")!["any_num"]!.ToString());
        Assert.Equal(23, await scope.CountAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=9000", userId));
        await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, "UPDATE player_asset_balances SET amount=1 WHERE user_id=@user_id AND assortment_type=9000;");
        var replay = await protocol.PostEncryptedAsync(route, session.CryptoKey, body, session.UserId, session.AccessToken,
            session.SessionId, operationId: "mikuji-sale-success");
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Null(protocol.DecryptResponseBody(replay, session.CryptoKey)["user_status"]);
        Assert.Equal(1, await scope.CountAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=9000", userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedEquipmentSaleReplaysOnceAcrossFactoryRebuildAndRelogin(
        string prefix)
    {
        await using var scope = await PostgresEquipmentSaleEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject soldBody;
        int authId;
        long userId;

        const string saleOperationId = "postgres-equipment-sale-endpoint-001";
        using (var factory = scope.CreateFactory(randomValues: [55, 0]))
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);

            var tutorial = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject { ["gacha_button_id"] = 4000101 },
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, tutorial.StatusCode);

            var draw = await protocol.PostEncryptedAsync(
                $"{prefix}/gacha/play",
                session.CryptoKey,
                new JsonObject
                {
                    ["gacha_button_id"] = NormalGachaAlphaPolicy.SingleDrawButtonId
                },
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: "postgres-equipment-sale-setup-draw-001");
            Assert.Equal(HttpStatusCode.OK, draw.StatusCode);
            var prize = Assert.Single(
                protocol.DecryptResponseBody(draw, session.CryptoKey)["prizes"]!.AsArray())!
                .AsObject();
            Assert.Equal("2501", RequiredString(prize, "any_type"));
            authId = int.Parse(RequiredString(prize, "uq"), CultureInfo.InvariantCulture);
            await ExecuteBulkFixtureAsync(
                scope.ConnectionString,
                long.Parse(session.UserId, CultureInfo.InvariantCulture),
                $"UPDATE player_equipments SET level=10, exp=888, extended_count=1 WHERE user_id=@user_id AND auth_id={authId};");

            var beforeSale = await protocol.PostEncryptedAsync(
                $"{prefix}/user/preload",
                session.CryptoKey,
                new JsonObject(),
                session.UserId,
                session.AccessToken,
                session.SessionId);
            Assert.Equal(HttpStatusCode.OK, beforeSale.StatusCode);
            AssertSaleableEquipment(
                protocol.DecryptResponseBody(beforeSale, session.CryptoKey),
                authId);

            var saleRequest = BuildEquipmentSaleBody(session, authId);
            var sold = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/sale",
                session.CryptoKey,
                saleRequest,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: saleOperationId);
            var replay = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/sale",
                session.CryptoKey,
                saleRequest,
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: saleOperationId);
            var conflict = await protocol.PostEncryptedAsync(
                $"{prefix}/equipment/sale",
                session.CryptoKey,
                BuildEquipmentSaleBody(session, authId + 1),
                session.UserId,
                session.AccessToken,
                session.SessionId,
                operationId: saleOperationId);

            Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
            Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
            soldBody = protocol.DecryptResponseBody(sold, session.CryptoKey);
            var replayExpected = soldBody.DeepClone().AsObject();
            replayExpected.Remove("user_status");
            Assert.True(JsonNode.DeepEquals(
                replayExpected,
                protocol.DecryptResponseBody(replay, session.CryptoKey)));
            MirrorErrorAssertions.Rejected(conflict);
            Assert.Equal(
                "equipment_sale_request_conflict",
                RequiredString(conflict.Envelope["error"]!.AsObject(), "code"));

            var sale = Assert.Single(soldBody["sales"]!.AsArray(),
                item => item?["any_type"]?.ToString() == "1101")!.AsObject();
            Assert.Equal("1", Assert.Single(soldBody["sales"]!.AsArray(),
                item => item?["any_type"]?.ToString() == "9000")!["any_num"]!.ToString());
            Assert.Equal("1101", RequiredString(sale, "any_type"));
            Assert.Equal("0", RequiredString(sale, "any_id"));
            Assert.Equal("1000", RequiredString(sale, "any_num"));
            EquipmentProtocolAssertions.AssertDeleted(soldBody, [authId]);
            userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
        }

        using (var rebuiltFactory = scope.CreateFactory())
        {
            using var rebuiltClient = rebuiltFactory.CreateClient();
            var rebuiltProtocol = new ProtocolTestClient(rebuiltClient);
            var reauthenticated = await ReauthenticateAsync(
                rebuiltProtocol,
                prefix,
                session.DeviceUuid,
                session.CryptoKey);

            var replayAfterRebuild = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/equipment/sale",
                reauthenticated.CryptoKey,
                BuildEquipmentSaleBody(reauthenticated, authId),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId,
                operationId: saleOperationId);
            Assert.Equal(HttpStatusCode.OK, replayAfterRebuild.StatusCode);
            var replayExpected = soldBody.DeepClone().AsObject();
            replayExpected.Remove("user_status");
            Assert.True(JsonNode.DeepEquals(
                replayExpected,
                rebuiltProtocol.DecryptResponseBody(replayAfterRebuild, reauthenticated.CryptoKey)));

            var preload = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/user/preload",
                reauthenticated.CryptoKey,
                new JsonObject(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            var home = await rebuiltProtocol.PostEncryptedAsync(
                $"{prefix}/user/home",
                reauthenticated.CryptoKey,
                new JsonObject(),
                reauthenticated.UserId,
                reauthenticated.AccessToken,
                reauthenticated.SessionId);
            Assert.Equal(HttpStatusCode.OK, preload.StatusCode);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            AssertSoldEquipmentIsHidden(
                rebuiltProtocol.DecryptResponseBody(preload, reauthenticated.CryptoKey),
                authId);
            AssertSoldEquipmentIsHidden(
                rebuiltProtocol.DecryptResponseBody(home, reauthenticated.CryptoKey),
                authId);
        }

        Assert.Equal(1000, await scope.ReadOrdinaryCoinAsync(userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=9000", userId));
        Assert.Equal(2, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_asset_ledger WHERE user_id = @user_id AND source_kind = 'equipment_sale_master_57701_local_v1';",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM equipment_sale_orders WHERE user_id = @user_id;",
            userId));
        Assert.Equal(1, await scope.CountAsync(
            "SELECT COUNT(*) FROM player_operations WHERE user_id = @user_id AND route = 'equipment/sale';",
            userId));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task EncryptedBulkSaleFreezesAllStockAndReplaysAcrossRestart(string prefix)
    {
        await using var scope = await PostgresEquipmentSaleEndpointScope.CreateAsync();
        SessionCredentials session;
        JsonObject completed;
        string token;
        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await EstablishSessionAsync(protocol, prefix);
            var userId = long.Parse(session.UserId, CultureInfo.InvariantCulture);
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
                INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at)
                SELECT @user_id,11001,0,15,123,4,NOW()-INTERVAL '1 day',NOW() FROM generate_series(1,503);
                INSERT INTO player_specialized_decks(user_id,mode,deck_group_id,deck_id,deck_json,revision)
                VALUES(@user_id,1,1,1,'{"DeckId":1,"Positions":[]}'::jsonb,'specialized-decks-local/v1');
                INSERT INTO player_specialized_deck_equipments(user_id,mode,deck_group_id,deck_id,equipment_auth_id)
                SELECT @user_id,1,1,1,MAX(auth_id) FROM player_equipments WHERE user_id=@user_id;
                INSERT INTO player_equipments(user_id,equipment_id,status,level,exp,extended_count,got_at,updated_at,warehouse_id)
                VALUES (@user_id,11001,1,1,0,0,NOW()-INTERVAL '1 day',NOW(),NULL),
                       (@user_id,11001,0,1,0,0,NOW()-INTERVAL '1 day',NOW(),1);
                INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount,updated_at)
                VALUES (@user_id,2501,12001,7,NOW()),(@user_id,2501,33001,11,NOW())
                ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;
                """);
            async Task<JsonObject> Preview()
            {
                var reply = await protocol.PostEncryptedAsync($"{prefix}/equipment/bulk_sale_preview", session.CryptoKey,
                    new JsonObject { ["user_id"] = userId, ["uuid"] = session.DeviceUuid, ["rarities"] = new JsonArray(1,2,3) },
                    session.UserId, session.AccessToken, session.SessionId);
                Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
                return protocol.DecryptResponseBody(reply, session.CryptoKey);
            }
            var preview = await Preview();
            Assert.Equal(502, preview["total_equipment_num"]!.GetValue<int>());
            Assert.Equal(18, preview["total_material_num"]!.GetValue<long>());
            Assert.Equal(613400, preview["total_ordinary_coin"]!.GetValue<long>());
            Assert.Equal(1, preview["skipped_locked_num"]!.GetValue<int>());
            Assert.Equal(1, preview["skipped_warehouse_num"]!.GetValue<int>());
            Assert.Equal(1, preview["skipped_in_use_num"]!.GetValue<int>());
            var validToken = preview["preview_token"]!.GetValue<string>();
            var foreignCommand = new PlayerEquipmentBulkSaleCommand(userId + 1, session.AccessToken, session.SessionId,
                session.DeviceUuid, DateTimeOffset.UtcNow, _ => null, _ => "{}", null);
            var store = new PostgresPlayerEquipmentStore(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string,string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build(),
                new PostgresPlayerAssetStore(new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string,string?> { ["ConnectionStrings:LostFlag"] = scope.ConnectionString }).Build()));
            var unauthenticated = await Assert.ThrowsAsync<ProtocolException>(() => store.SellBulkAsync(foreignCommand, validToken, default));
            Assert.Equal("unauthorized", unauthenticated.Code);
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
                UPDATE equipment_bulk_sale_previews SET created_at=NOW()-INTERVAL '11 minutes',
                    expires_at=NOW()-INTERVAL '1 minute' WHERE user_id=@user_id;
                """);
            var expired = await protocol.PostEncryptedAsync($"{prefix}/equipment/bulk_sale", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["preview_token"] = validToken },
                session.UserId, session.AccessToken, session.SessionId, operationId: "bulk-expired");
            Assert.Equal(HttpStatusCode.OK, expired.StatusCode);
            Assert.Contains("equipment_bulk_sale_refresh", expired.Envelope.ToJsonString(), StringComparison.Ordinal);
            preview = await Preview();
            var staleToken = preview["preview_token"]!.GetValue<string>();
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId,
                "UPDATE player_equipments SET status=1 WHERE user_id=@user_id AND auth_id=(SELECT MIN(auth_id) FROM player_equipments WHERE user_id=@user_id);");
            var changed = await protocol.PostEncryptedAsync($"{prefix}/equipment/bulk_sale", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["uuid"] = session.DeviceUuid, ["preview_token"] = staleToken },
                session.UserId, session.AccessToken, session.SessionId, operationId: "bulk-changed");
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
            Assert.Contains("equipment_bulk_sale_refresh", changed.Envelope.ToJsonString(), StringComparison.Ordinal);
            Assert.Equal(0, await scope.ReadOrdinaryCoinAsync(userId));
            Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL", userId));
            preview = await Preview();
            Assert.Equal(501, preview["total_equipment_num"]!.GetValue<int>());
            token = preview["preview_token"]!.GetValue<string>();
            // Force a failure after the asset ledger mutation and before receipt insertion.
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId, """
                CREATE FUNCTION reject_bulk_receipt() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN RAISE EXCEPTION 'test bulk receipt failure'; END $$;
                CREATE TRIGGER reject_bulk_receipt BEFORE INSERT ON equipment_sale_orders
                    FOR EACH ROW EXECUTE FUNCTION reject_bulk_receipt();
                """);
            await Assert.ThrowsAsync<InvalidOperationException>(() => protocol.PostEncryptedAsync($"{prefix}/equipment/bulk_sale", session.CryptoKey,
                new JsonObject { ["user_id"] = userId, ["uuid"] = session.DeviceUuid, ["preview_token"] = token },
                session.UserId, session.AccessToken, session.SessionId, operationId: "bulk-complete"));
            Assert.Equal(0, await scope.ReadOrdinaryCoinAsync(userId));
            Assert.Equal(0, await scope.CountAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL", userId));
            Assert.Equal(18, await scope.CountAsync("SELECT SUM(amount)::bigint FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501", userId));
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId,
                "DROP TRIGGER reject_bulk_receipt ON equipment_sale_orders; DROP FUNCTION reject_bulk_receipt();");
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
                protocol.PostEncryptedAsync($"{prefix}/equipment/bulk_sale", session.CryptoKey,
                    new JsonObject { ["user_id"] = userId, ["uuid"] = session.DeviceUuid, ["preview_token"] = token },
                    session.UserId, session.AccessToken, session.SessionId, operationId: "bulk-complete")));
            Assert.All(concurrent, reply => Assert.Equal(HttpStatusCode.OK, reply.StatusCode));
            var sold = Assert.Single(concurrent, reply =>
                !protocol.DecryptResponseBody(reply, session.CryptoKey)["replayed"]!.GetValue<bool>());
            Assert.Equal(HttpStatusCode.OK, sold.StatusCode);
            completed = protocol.DecryptResponseBody(sold, session.CryptoKey);
            Assert.False(completed["replayed"]!.GetValue<bool>());
            Assert.Equal(612400, completed["after_ordinary_coin"]!.GetValue<long>());
            Assert.Equal(501, completed["total_equipment_num"]!.GetValue<int>());
            Assert.Equal(612400, completed["total_ordinary_coin"]!.GetValue<long>());
            Assert.NotNull(completed["sales"]);
            Assert.NotNull(completed["user_equipments"]);
            Assert.NotNull(completed["user_growth_equipments"]);
            Assert.Equal(612400, await scope.ReadOrdinaryCoinAsync(userId));
            Assert.Equal(1, await scope.CountAsync("SELECT COUNT(*) FROM equipment_sale_orders WHERE user_id=@user_id", userId));
            Assert.Equal(501, await scope.CountAsync("SELECT COUNT(*) FROM player_equipments WHERE user_id=@user_id AND sold_at IS NOT NULL", userId));
            Assert.Equal(0, await scope.CountAsync("SELECT COALESCE(SUM(amount),0)::bigint FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2501", userId));
            // Native UpdateGrowthEquipmentData applies deltas: fresh Home must retain
            // explicit zero rows after selling the final item in each material stack.
            var home = await protocol.PostEncryptedAsync($"{prefix}/user/home", session.CryptoKey,
                new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            var current = protocol.DecryptResponseBody(home, session.CryptoKey);
            foreach (var id in new[] { "12001", "33001" })
                Assert.Equal("0", Assert.Single(current["user_growth_equipments"]!.AsArray(),
                    row => row?["equipment_id"]?.ToString() == id)!["num"]!.ToString());
            // A later acquisition must survive replay of the old sale receipt.
            await ExecuteBulkFixtureAsync(scope.ConnectionString, userId,
                "UPDATE player_asset_balances SET amount=5 WHERE user_id=@user_id AND assortment_type=2501 AND asset_id=33001;");
        }
        using (var factory = scope.CreateFactory())
        {
            using var client = factory.CreateClient();
            var protocol = new ProtocolTestClient(client);
            session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid, session.CryptoKey);
            foreach (var operation in new string?[] { "bulk-complete", "bulk-retry-new-operation", null })
            {
                var replay = await protocol.PostEncryptedAsync($"{prefix}/equipment/bulk_sale", session.CryptoKey,
                    new JsonObject { ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
                        ["uuid"] = session.DeviceUuid, ["preview_token"] = token },
                    session.UserId, session.AccessToken, session.SessionId, operationId: operation);
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                var replayBody = protocol.DecryptResponseBody(replay, session.CryptoKey);
                Assert.True(replayBody["replayed"]!.GetValue<bool>());
                Assert.Null(replayBody["user_growth_equipments"]);
                Assert.Null(replayBody["user_status"]);
                Assert.Null(replayBody["updated_user_data"]);
                Assert.True(JsonNode.DeepEquals(completed["user_equipments"], replayBody["user_equipments"]));
                var safeExpected = completed.DeepClone().AsObject();
                safeExpected.Remove("user_growth_equipments");
                safeExpected.Remove("user_status");
                safeExpected.Remove("updated_user_data");
                replayBody["replayed"] = false;
                Assert.True(JsonNode.DeepEquals(safeExpected,replayBody));
            }
            Assert.Equal(612400, await scope.ReadOrdinaryCoinAsync(long.Parse(session.UserId, CultureInfo.InvariantCulture)));
            var home = await protocol.PostEncryptedAsync($"{prefix}/user/home", session.CryptoKey,
                new JsonObject(), session.UserId, session.AccessToken, session.SessionId);
            Assert.Equal(HttpStatusCode.OK, home.StatusCode);
            var current = protocol.DecryptResponseBody(home, session.CryptoKey);
            Assert.Equal("5", Assert.Single(current["user_growth_equipments"]!.AsArray(),
                row => row?["equipment_id"]?.ToString() == "33001")!["num"]!.ToString());
        }
    }

    private static async Task ExecuteBulkFixtureAsync(string connectionString, long userId, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand(sql, connection);
        query.Parameters.AddWithValue("user_id", userId);
        await query.ExecuteNonQueryAsync();
    }

    private static async Task<SessionCredentials> EstablishSessionAsync(
        ProtocolTestClient protocol,
        string prefix)
    {
        var uuid = $"postgres-equipment-sale-endpoint-{Guid.NewGuid():N}";
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var cryptoKey = RequiredString(authBody, "crypto_key");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");

        var create = await protocol.PostEncryptedAsync(
            $"{prefix}/user/create",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, create.StatusCode);

        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static async Task<SessionCredentials> ReauthenticateAsync(
        ProtocolTestClient protocol,
        string prefix,
        string uuid,
        string cryptoKey)
    {
        var auth = await protocol.PostEncryptedAsync(
            $"{prefix}/user/auth",
            ProtocolCrypto.FixedKey,
            new JsonObject { ["uuid"] = uuid });
        Assert.Equal(HttpStatusCode.OK, auth.StatusCode);
        var authBody = protocol.DecryptResponseBody(auth, ProtocolCrypto.FixedKey);
        var userId = RequiredString(authBody, "user_id");
        var accessToken = RequiredString(auth.Envelope["header"]!.AsObject(), "access_token");
        var login = await protocol.PostEncryptedAsync(
            $"{prefix}/user/login",
            cryptoKey,
            new JsonObject { ["uuid"] = uuid },
            userId,
            accessToken);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        var loginBody = protocol.DecryptResponseBody(login, cryptoKey);
        return new SessionCredentials(
            userId,
            cryptoKey,
            RequiredString(login.Envelope["header"]!.AsObject(), "access_token"),
            RequiredString(loginBody["user_login"]!.AsObject(), "session_id"),
            uuid);
    }

    private static JsonObject BuildEquipmentSaleBody(
        SessionCredentials session,
        params int[] authIds) =>
        new()
        {
            ["user_id"] = long.Parse(session.UserId, CultureInfo.InvariantCulture),
            ["auth_ids"] = new JsonArray(
                authIds.Select(authId => JsonValue.Create(authId)).ToArray()),
            ["growth_equipment_info"] = new JsonArray()
        };

    private static void AssertSaleableEquipment(JsonObject preload, int authId)
    {
        var equipment = Assert.Single(
            preload["user_equipments"]!.AsArray(),
            candidate =>
                candidate is not null &&
                RequiredString(candidate.AsObject(), "auth_id") ==
                authId.ToString(CultureInfo.InvariantCulture))!.AsObject();
        Assert.Equal("1", RequiredString(equipment, "status"));
        Assert.Equal("10", RequiredString(equipment, "level"));
        Assert.Equal("888", RequiredString(equipment, "exp"));
        Assert.Equal("1", RequiredString(equipment, "extended_count"));
    }

    private static void AssertSoldEquipmentIsHidden(
        JsonObject projection,
        int authId)
    {
        Assert.DoesNotContain(
            projection["user_equipments"]!.AsArray(),
            equipment =>
                equipment is not null &&
                RequiredString(equipment.AsObject(), "auth_id") ==
                authId.ToString(CultureInfo.InvariantCulture));
        Assert.Equal(
            "1000",
            RequiredString(projection["user_status"]!.AsObject(), "ordinary_coin"));
    }

    private static string RequiredString(JsonObject node, string propertyName) =>
        node[propertyName]?.GetValue<string>()
        ?? throw new InvalidOperationException($"Expected '{propertyName}' to be a string.");

    private sealed record SessionCredentials(
        string UserId,
        string CryptoKey,
        string AccessToken,
        string SessionId,
        string DeviceUuid);

    private sealed class PostgresEquipmentSaleEndpointScope : IAsyncDisposable
    {
        private readonly string schemaConnectionString;
        private readonly string schemaName;

        private PostgresEquipmentSaleEndpointScope(
            string schemaConnectionString,
            string schemaName,
            string connectionString)
        {
            this.schemaConnectionString = schemaConnectionString;
            this.schemaName = schemaName;
            ConnectionString = connectionString;
        }

        public string ConnectionString { get; }

        public static async Task<PostgresEquipmentSaleEndpointScope> CreateAsync()
        {
            var schemaConnectionString = PostgresTestEnvironment.RequireConnectionString();
            var schemaName = $"lostflag_equipment_sale_endpoint_{Guid.NewGuid():N}";
            try
            {
                await using var connection = new NpgsqlConnection(schemaConnectionString);
                await connection.OpenAsync();
                await using var command = new NpgsqlCommand(
                    $"CREATE SCHEMA \"{schemaName}\";",
                    connection);
                await command.ExecuteNonQueryAsync();

                var connectionString = new NpgsqlConnectionStringBuilder(schemaConnectionString)
                {
                    SearchPath = schemaName,
                    ApplicationName = schemaName
                }.ConnectionString;
                var configuration = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["ConnectionStrings:LostFlag"] = connectionString
                    })
                    .Build();
                await PostgresTestEnvironment.MigrateAsync(
                    configuration,
                    CancellationToken.None);
                return new PostgresEquipmentSaleEndpointScope(
                    schemaConnectionString,
                    schemaName,
                    connectionString);
            }
            catch
            {
                await DropSchemaAsync(schemaConnectionString, schemaName);
                throw;
            }
        }

        public PostgresEquipmentSaleEndpointFactory CreateFactory(
            IReadOnlyList<int>? randomValues = null) =>
            new(ConnectionString, randomValues);

        public async Task<long> ReadOrdinaryCoinAsync(long userId)
        {
            const string sql =
                """
                SELECT COALESCE((
                    SELECT amount
                    FROM player_asset_balances
                    WHERE user_id = @user_id
                      AND assortment_type = 1101
                      AND asset_id = 0), 0);
                """;
            return await ReadScalarAsync<long>(sql, userId);
        }

        public Task<long> CountAsync(string sql, long userId) =>
            ReadScalarAsync<long>(sql, userId);

        public async ValueTask DisposeAsync()
        {
            await DropSchemaAsync(schemaConnectionString, schemaName);
        }

        private async Task<T> ReadScalarAsync<T>(string sql, long userId)
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            command.Parameters.AddWithValue("user_id", userId);
            return (T)(await command.ExecuteScalarAsync()
                ?? throw new InvalidOperationException("Expected PostgreSQL scalar result."));
        }

        private static async Task DropSchemaAsync(
            string schemaConnectionString,
            string schemaName)
        {
            await using var connection = new NpgsqlConnection(schemaConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(
                $"DROP SCHEMA IF EXISTS \"{schemaName}\" CASCADE;",
                connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class PostgresEquipmentSaleEndpointFactory(
        string connectionString,
        IReadOnlyList<int>? randomValues = null) :
        WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            TestMessageCipher.Register(builder);
            builder.UseSetting("Runtime:Tier", RuntimeTier.Diagnostic.ToString());
            builder.UseSetting("Storage:Provider", "Postgres");
            builder.UseSetting("ConnectionStrings:LostFlag", connectionString);
            builder.UseSetting("Gacha:EnablePublishedNormalGacha", "true");
            builder.UseSetting(
                "Gacha:PublishedAlphaRevision",
                NormalGachaAlphaPolicy.PoolRevision);
            builder.UseSetting("LostFlag:RequireSessionId", "true");
            builder.UseSetting("PublicBeta:Enabled", "false");
            builder.UseSetting("PublicBeta:EventShopEnabled", "false");

            if (randomValues is not null)
            {
                builder.ConfigureServices(
                    services =>
                    {
                        services.RemoveAll<INormalGachaRandomSource>();
                        services.AddSingleton<INormalGachaRandomSource>(
                            new SequenceRandomSource(randomValues));
                    });
            }
        }
    }

    private sealed class SequenceRandomSource(IReadOnlyList<int> values) :
        INormalGachaRandomSource
    {
        private int index;

        public int GetInt32(int exclusiveUpperBound)
        {
            if (index >= values.Count)
            {
                throw new InvalidOperationException(
                    "The deterministic normal-gacha test sequence was exhausted.");
            }

            var value = values[index++];
            if (value < 0 || value >= exclusiveUpperBound)
            {
                throw new InvalidOperationException(
                    $"The deterministic normal-gacha test value {value} is outside 0..{exclusiveUpperBound - 1}.");
            }

            return value;
        }
    }
}
