using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using static LostFlag.Server.Tests.PostgresNormalShopEndpointIntegrationTests;

namespace LostFlag.Server.Tests;

public sealed class PostgresContractPortraitEndpointTests
{
    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", false)]
    [InlineData("/api", true)]
    [InlineData("/api0000", true)]
    public async Task ContractFiveUnlocksPortraitAndKeepsSelectionAfterReloginAndFurtherPromotion(string prefix, bool nativeBodyId)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = scope.CreateLaunchFactory(1, 101, [])
            .WithWebHostBuilder(b => b.UseSetting("Unit:EnablePromotion", "true"));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        var catalog = app.Services.GetRequiredService<UnitPromotionCatalog>();
        Assert.True(catalog.TryResolve(201, 4, out var fifth));
        Assert.True(catalog.TryResolve(201, 5, out var sixth));
        await using (var connection = new NpgsqlConnection(scope.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                UPDATE player_units SET promotion_level=4, level=@level, unit_rank=@rank
                WHERE user_id=@user_id AND unit_id=201;
                """, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("level", Math.Max(fifth!.MinimumUnitLevel, sixth!.MinimumUnitLevel));
            command.Parameters.AddWithValue("rank", Math.Max(fifth.MinimumUnitRank, sixth.MinimumUnitRank));
            Assert.Equal(1, await command.ExecuteNonQueryAsync());
        }
        var materials = fifth!.Materials.Concat(sixth!.Materials).GroupBy(m => m.ItemId)
            .Select(g => new PlayerAssetMutation(2201, g.Key, g.Sum(m => m.Count))).ToArray();
        var grant = await app.Services.GetRequiredService<IPlayerAssetTransactionStore>().TransactAsync(
            new(userId, "portrait-test-materials", "portrait-test-materials", "test_seed", 0,
                materials, "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, grant.Status);

        var before = await Post("/user/preload", new());
        AssertPortrait(before, 4, 0);
        var settings = before["game_settings"]!.AsArray();
        Assert.Single(settings, n => n!["id"]!.ToString() == "4006");
        var viewSettings = settings.Where(n => n!["key_category"]!.ToString() == "unit_view_change_level").ToArray();
        Assert.Single(viewSettings);
        // Native UserCharacterData.ViewPromotionMaxOf: filter key_id <= level, then max value (default 0).
        foreach (var level in new[] { 0, 4, 5, 6, 10, 15 })
        {
            var maximum = viewSettings.Where(n => int.Parse(n!["key_id"]!.ToString()) <= level)
                .Select(n => int.Parse(n!["value"]!.ToString())).DefaultIfEmpty(0).Max();
            Assert.Equal(level < 5 ? 0 : 1, maximum);
        }

        var promoted = await Post("/unit/promotion", new() { ["unit_id"] = 201 }, "portrait-to-five");
        var retries = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Post("/unit/promotion", new() { ["unit_id"] = 201 }, "portrait-to-five")));
        foreach (var retried in retries) Assert.Equal("5", retried["user_unit"]!["promotion_level"]!.ToString());
        Assert.Equal("4", promoted["before_user_unit"]!["promotion_level"]!.ToString());
        Assert.Equal("5", promoted["user_unit"]!["promotion_level"]!.ToString());
        AssertPortrait(promoted, 5, 0);
        var frozenReceipt = await ReadReceipt("portrait-to-five");
        foreach (var selected in new[] { 1, 0, 1 })
        {
            await Post("/unit/view_change", new() { ["unit_id"] = 201, ["is_view_promotion"] = selected });
            session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
            var preload = await Post("/user/preload", new());
            AssertPortrait(preload, 5, selected);
            Assert.Equal(settings.ToJsonString(), preload["game_settings"]!.ToJsonString());
            AssertPortrait(await Post("/user/home", new()), 5, selected);
        }
        var next = await Post("/unit/promotion", new() { ["unit_id"] = 201 }, "portrait-to-six");
        Assert.Equal("6", next["user_unit"]!["promotion_level"]!.ToString());
        Assert.Equal("1", next["user_unit"]!["is_view_promotion"]!.ToString());
        AssertPortrait(next, 6, 1);
        // These adjacent stages use different item IDs. Change the fifth-stage
        // balances explicitly so a frozen inventory projection cannot pass.
        var laterGrant = await app.Services.GetRequiredService<IPlayerAssetTransactionStore>().TransactAsync(
            new(userId, "portrait-replay-later-grant", "portrait-replay-later-grant", "test_seed", 0,
                fifth.Materials.Select(m => new PlayerAssetMutation(2201, m.ItemId, 7)).ToArray(),
                "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, laterGrant.Status);
        var store = app.Services.GetRequiredService<IBattleSettlementStore>();
        var debitsBeforeReplay = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation).ToArray();
        Assert.Equal(6, debitsBeforeReplay.Length);
        var replay = await Post("/unit/promotion", new() { ["unit_id"] = 201 }, "portrait-to-five");
        Assert.Equal("6", replay["user_unit"]!["promotion_level"]!.ToString());
        AssertPortrait(replay, 6, 1);
        Assert.Equal(replay["user_unit"]!.ToJsonString(), replay["user_units"]![0]!.ToJsonString());
        Assert.Equal(promoted["before_user_unit"]!.ToJsonString(), replay["before_user_unit"]!.ToJsonString());
        Assert.Equal(promoted["before_user_items"]!.ToJsonString(), replay["before_user_items"]!.ToJsonString());
        var assets = await app.Services.GetRequiredService<IPlayerAssetReader>()
            .GetAssetsAsync(userId, CancellationToken.None);
        foreach (var item in replay["user_items"]!.AsArray())
        {
            var itemId = long.Parse(item!["item_id"]!.ToString());
            Assert.Equal(assets.Items.Where(i => i.ItemId == itemId).Sum(i => i.Amount).ToString(),
                item["item_num"]!.ToString());
        }
        Assert.NotEqual(promoted["user_items"]!.ToJsonString(), replay["user_items"]!.ToJsonString());
        Assert.Equal(frozenReceipt, await ReadReceipt("portrait-to-five"));
        var debitsAfterReplay = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation).ToArray();
        Assert.Equal(debitsBeforeReplay, debitsAfterReplay);
        session = await ReauthenticateAsync(protocol, prefix, session.DeviceUuid);
        AssertPortrait(await Post("/user/preload", new()), 6, 1);

        async Task<JsonObject> Post(string route, JsonObject body, string? operation = null)
        {
            if (nativeBodyId && operation is not null) { body["request_id"] = operation; operation = null; }
            var response = await protocol.PostEncryptedAsync(prefix + route, session.CryptoKey, body,
                session.UserId, session.AccessToken, session.SessionId, operationId: operation);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }

        async Task<string> ReadReceipt(string operation)
        {
            await using var connection = new NpgsqlConnection(scope.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""
                SELECT response_json FROM player_unit_promotion_operations
                WHERE user_id=@user_id AND operation_id=@operation;
                """, connection);
            command.Parameters.AddWithValue("user_id", userId);
            command.Parameters.AddWithValue("operation", operation);
            return (string)(await command.ExecuteScalarAsync())!;
        }
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LegacyReplayRefreshesMaterialCacheWithoutAnotherDebit(string prefix)
    {
        await using var scope = await EventStageBattlePostgresIntegrationTests.PostgresEventStageBattleScope.CreateAsync();
        using var app = scope.CreateLaunchFactory(1, 101, [])
            .WithWebHostBuilder(b => b.UseSetting("Unit:EnablePromotion", "true"));
        using var client = app.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var session = await EstablishSessionAsync(protocol, prefix);
        var userId = long.Parse(session.UserId);
        Assert.True(app.Services.GetRequiredService<UnitPromotionCatalog>().TryResolve(201, 0, out var rule));
        var assets = app.Services.GetRequiredService<IPlayerAssetTransactionStore>();
        var seed = await assets.TransactAsync(new(userId, "legacy-replay-seed", "legacy-replay-seed", "test_seed", 0,
            rule!.Materials.Select(m => new PlayerAssetMutation(2201, m.ItemId, m.Count * 2)).ToArray(),
            "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, seed.Status);
        var promoted = await Post();
        AssertPortrait(promoted, 1, 0);
        var store = app.Services.GetRequiredService<IBattleSettlementStore>();
        var debits = (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation).ToArray();
        Assert.Equal(3, debits.Length);
        var grant = await assets.TransactAsync(new(userId, "legacy-replay-grant", "legacy-replay-grant", "test_seed", 0,
            rule.Materials.Select(m => new PlayerAssetMutation(2201, m.ItemId, 7)).ToArray(),
            "{}", DateTimeOffset.UtcNow), CancellationToken.None);
        Assert.Equal(PlayerAssetTransactionStatus.Completed, grant.Status);
        var replay = await Post();
        AssertPortrait(replay, 1, 0);
        Assert.Equal(replay["user_unit"]!.ToJsonString(), replay["user_units"]![0]!.ToJsonString());
        Assert.Equal(promoted["before_user_unit"]!.ToJsonString(), replay["before_user_unit"]!.ToJsonString());
        Assert.Equal(promoted["before_user_items"]!.ToJsonString(), replay["before_user_items"]!.ToJsonString());
        foreach (var item in replay["user_items"]!.AsArray())
        {
            var itemId = long.Parse(item!["item_id"]!.ToString());
            Assert.Equal(grant.AfterAssets.Items.Where(i => i.ItemId == itemId).Sum(i => i.Amount).ToString(),
                item["item_num"]!.ToString());
        }
        Assert.NotEqual(promoted["user_items"]!.ToJsonString(), replay["user_items"]!.ToJsonString());
        Assert.Equal(debits, (await store.ListAssetLedgerAsync(userId, CancellationToken.None))
            .Where(entry => entry.SourceKind == UnitPromotionProgressionPolicy.Operation).ToArray());
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var count = new NpgsqlCommand(
            "SELECT count(*) FROM player_unit_promotion_operations WHERE user_id=@user_id AND is_legacy_operation;",
            connection);
        count.Parameters.AddWithValue("user_id", userId);
        Assert.Equal(1L, (long)(await count.ExecuteScalarAsync())!);

        async Task<JsonObject> Post()
        {
            var response = await protocol.PostEncryptedAsync(prefix + "/unit/promotion", session.CryptoKey,
                new() { ["unit_id"] = 201 }, session.UserId, session.AccessToken, session.SessionId);
            Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
            return protocol.DecryptResponseBody(response, session.CryptoKey);
        }
    }

    private static void AssertPortrait(JsonObject body, int level, int selected)
    {
        var unit = Assert.Single(body["user_units"]!.AsArray(), n => n!["unit_id"]!.ToString() == "201")!;
        Assert.Equal(level.ToString(), unit["promotion_level"]!.ToString());
        Assert.Equal(selected.ToString(), unit["is_view_promotion"]!.ToString());
    }
}
