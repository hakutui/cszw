using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresSynonymNativeRulesTests
{
    private const int Unit = 201;
    private const int Dedicated = SynonymSlotGameSettingsProjectionPolicy.SlotLevelUpItemId;
    private const int Common = UnitRankUpCatalog.CommonMaterialItemId;
    private const int Unlock = SynonymSlotGameSettingsProjectionPolicy.SlotUnlockItemId;

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task SkippingLockedSlotsPreservesInventoryUnitLedgerAndOperation(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreload(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await SeedUnit(scope, session, rank: 4);
        await Balance(scope, session, Unlock, catalog.Slot(1).UnlockCost + catalog.Slot(2).UnlockCost);
        var before = await State(scope, session);

        Error(await Post(protocol, session, prefix, "unlock_synonym_slot", Slot(2), "skip-slot"),
            "synonym_slot_unlock_order");
        Assert.Equal(before, await State(scope, session));
        Assert.Equal(0, await Claims(scope, session, "skip-slot"));

        Ok(protocol, session, await Post(protocol, session, prefix, "unlock_synonym_slot", Slot(1), "first-slot"));
        var second = Ok(protocol, session,
            await Post(protocol, session, prefix, "unlock_synonym_slot", Slot(2), "skip-slot"));
        Assert.Equal(1, Number(FindSlot(second, 2), "level"));
        AssertItem(second, Unlock, 0);
        Assert.Equal(1, await Claims(scope, session, "skip-slot"));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task RankFourCannotLevelUpEvenWithBothMaterials(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreload(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await SeedUnit(scope, session, rank: 4);
        await UnlockFirst(scope, protocol, session, prefix, catalog);
        var cost = catalog.SlotLevel(2).Cost + catalog.SlotLevel(3).Cost;
        await Balance(scope, session, Dedicated, cost);
        await Balance(scope, session, Common, cost);
        var before = await State(scope, session);

        Error(await Post(protocol, session, prefix, "level_up_synonym_slot", Slot(1, 3), "rank-four"),
            "synonym_slot_rank_required");
        Assert.Equal(before, await State(scope, session));
        Assert.Equal(0, await Claims(scope, session, "rank-four"));
    }

    [Theory]
    [InlineData("/api", "mixed")]
    [InlineData("/api0000", "mixed")]
    [InlineData("/api", "common-only")]
    [InlineData("/api0000", "common-only")]
    [InlineData("/api", "dedicated-only")]
    [InlineData("/api0000", "dedicated-only")]
    [InlineData("/api", "dedicated-with-common")]
    [InlineData("/api0000", "dedicated-with-common")]
    public async Task RankFivePaysAllRequestedLevelsDedicatedFirstAndReplays(string prefix, string mode)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreload(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await SeedUnit(scope, session, rank: 5);
        await UnlockFirst(scope, protocol, session, prefix, catalog);
        var cost = catalog.SlotLevel(2).Cost + catalog.SlotLevel(3).Cost;
        Assert.True(cost > 1);
        var dedicated = mode switch { "mixed" => cost / 2, "common-only" => 0, _ => cost };
        var common = mode == "dedicated-with-common" ? 17 : cost - dedicated;
        await Balance(scope, session, Dedicated, dedicated);
        await Balance(scope, session, Common, common);
        var request = Slot(1, 3); // Native body carries no material selector.
        var response = Ok(protocol, session,
            await Post(protocol, session, prefix, "level_up_synonym_slot", request, "level-three"));

        Assert.Equal(3, Number(FindSlot(response, 1), "level"));
        Assert.Equal(catalog.SlotLevel(3).Strength,
            Number(FindSlot(response, 1), "max_hp") + Number(FindSlot(response, 1), "attack"));
        AssertItem(response, Dedicated, 0);
        AssertItem(response, Common, common - (cost - dedicated));
        Assert.Equal(-dedicated, await Spent(scope, session, Dedicated));
        Assert.Equal(-(cost - dedicated), await Spent(scope, session, Common));
        Assert.Equal(1, await Claims(scope, session, "level-three"));
        var after = await State(scope, session);
        Assert.True(JsonNode.DeepEquals(response, Ok(protocol, session,
            await Post(protocol, session, Other(prefix), "level_up_synonym_slot", request, "level-three"))));
        Assert.Equal(after, await State(scope, session));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InsufficientCombinedMaterialsRollBackAndSameOperationCanRetry(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await LoginAndPreload(protocol, prefix);
        var catalog = factory.Services.GetRequiredService<RecoveredSynonymCatalog>();
        await SeedUnit(scope, session, rank: 5);
        await UnlockFirst(scope, protocol, session, prefix, catalog);
        var cost = catalog.SlotLevel(2).Cost + catalog.SlotLevel(3).Cost;
        Assert.True(cost > 1);
        var dedicated = cost / 2;
        await Balance(scope, session, Dedicated, dedicated);
        await Balance(scope, session, Common, cost - dedicated - 1);
        var before = await State(scope, session);
        var request = Slot(1, 3);

        Error(await Post(protocol, session, prefix, "level_up_synonym_slot", request, "retry-level"),
            "inventory_insufficient");
        Assert.Equal(before, await State(scope, session));
        Assert.Equal(0, await Claims(scope, session, "retry-level"));

        await Balance(scope, session, Common, cost - dedicated);
        var response = Ok(protocol, session,
            await Post(protocol, session, prefix, "level_up_synonym_slot", request, "retry-level"));
        Assert.Equal(3, Number(FindSlot(response, 1), "level"));
        AssertItem(response, Dedicated, 0);
        AssertItem(response, Common, 0);
        Assert.Equal(-dedicated, await Spent(scope, session, Dedicated));
        Assert.Equal(-(cost - dedicated), await Spent(scope, session, Common));
        Assert.Equal(1, await Claims(scope, session, "retry-level"));
        var after = await State(scope, session);
        Assert.True(JsonNode.DeepEquals(response, Ok(protocol, session,
            await Post(protocol, session, Other(prefix), "level_up_synonym_slot", request, "retry-level"))));
        Assert.Equal(after, await State(scope, session));
    }

    private static async Task UnlockFirst(MercenarySupportTestScope scope, ProtocolTestClient protocol,
        SupportTestSession session, string prefix, RecoveredSynonymCatalog catalog)
    {
        await Balance(scope, session, Unlock, catalog.Slot(1).UnlockCost);
        Ok(protocol, session, await Post(protocol, session, prefix, "unlock_synonym_slot", Slot(1), "setup-slot"));
    }

    private static Task SeedUnit(MercenarySupportTestScope scope, SupportTestSession session, int rank) =>
        scope.ExecuteAsync($"INSERT INTO player_units(user_id,unit_id,unit_rank) VALUES(@user_id,{Unit},{rank}) " +
            "ON CONFLICT(user_id,unit_id) DO UPDATE SET unit_rank=EXCLUDED.unit_rank;", session.Id);

    private static Task Balance(MercenarySupportTestScope scope, SupportTestSession session, int item, long amount) =>
        scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            $"VALUES(@user_id,2201,{item},{amount}) ON CONFLICT(user_id,assortment_type,asset_id) " +
            "DO UPDATE SET amount=EXCLUDED.amount;", session.Id);

    private static Task<long> Spent(MercenarySupportTestScope scope, SupportTestSession session, int item) =>
        scope.ScalarAsync("SELECT COALESCE(SUM(delta),0) FROM player_asset_ledger WHERE user_id=@user_id " +
            $"AND source_kind='synonym-levelup' AND assortment_type=2201 AND asset_id={item};", session.Id);

    private static Task<long> Claims(MercenarySupportTestScope scope, SupportTestSession session, string operation) =>
        scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id " +
            $"AND route LIKE 'inventory/%' AND operation_id='{operation}';", session.Id);

    private static async Task<long[]> State(MercenarySupportTestScope scope, SupportTestSession session)
    {
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await using var query = new NpgsqlCommand($"""
            SELECT ARRAY[
                (SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={Unlock}),
                (SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={Dedicated}),
                (SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=2201 AND asset_id={Common}),
                (SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id),
                (SELECT COUNT(*) FROM player_asset_transactions WHERE user_id=@user_id),
                (SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND route LIKE 'inventory/%'),
                (SELECT COUNT(*) FROM player_unit_synonym_slots WHERE user_id=@user_id AND unit_id={Unit}),
                (SELECT COALESCE(SUM(level),0) FROM player_unit_synonym_slots WHERE user_id=@user_id AND unit_id={Unit}),
                (SELECT COALESCE(SUM(max_hp),0) FROM player_unit_synonym_slots WHERE user_id=@user_id AND unit_id={Unit}),
                (SELECT COALESCE(SUM(attack),0) FROM player_unit_synonym_slots WHERE user_id=@user_id AND unit_id={Unit}),
                (SELECT synonym_max_hp FROM player_units WHERE user_id=@user_id AND unit_id={Unit}),
                (SELECT synonym_attack FROM player_units WHERE user_id=@user_id AND unit_id={Unit})
            ]::bigint[];
            """, connection);
        query.Parameters.AddWithValue("user_id", session.Id);
        return Assert.IsType<long[]>(await query.ExecuteScalarAsync());
    }

    private static JsonObject Slot(int slot, int? level = null)
    {
        var body = new JsonObject { ["unit_id"] = Unit, ["slot"] = slot };
        if (level is not null) body["level"] = level.Value;
        return body;
    }

    private static JsonNode FindSlot(JsonObject response, int slot) =>
        Assert.Single(Assert.Single(response["user_units"]!.AsArray(), row => Number(row!, "unit_id") == Unit)!["synonyms"]!
            .AsArray(), row => Number(row!, "slot") == slot)!;

    private static void AssertItem(JsonObject response, int item, long amount) =>
        Assert.Equal(amount, Number(Assert.Single(response["user_items"]!.AsArray(), row => Number(row!, "item_id") == item)!, "item_num"));

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, SupportTestSession session,
        string prefix, string route, JsonObject body, string operation) =>
        protocol.PostEncryptedAsync($"{prefix}/unit/{route}", session.Key, body.DeepClone().AsObject(),
            session.UserId, session.Token, session.SessionId, operationId: operation);

    private static JsonObject Ok(ProtocolTestClient protocol, SupportTestSession session, ProtocolHttpResponse response)
    {
        Assert.True(response.StatusCode == HttpStatusCode.OK, response.Envelope.ToJsonString());
        return protocol.DecryptResponseBody(response, session.Key);
    }

    private static void Error(ProtocolHttpResponse response, string code)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(code, response.Envelope["error"]!["code"]!.GetValue<string>());
    }

    private static long Number(JsonNode row, string field) =>
        long.Parse(row[field]!.GetValue<string>(), CultureInfo.InvariantCulture);

    private static string Other(string prefix) => prefix == "/api" ? "/api0000" : "/api";

    private static async Task<SupportTestSession> LoginAndPreload(ProtocolTestClient protocol, string prefix)
    {
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var preload = await protocol.PostEncryptedAsync(prefix + "/user/preload", session.Key, new JsonObject(),
            session.UserId, session.Token, session.SessionId);
        Ok(protocol, session, preload);
        return session;
    }

    private static void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Ruin:EnableExploration", "true");
        builder.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
    }
}
