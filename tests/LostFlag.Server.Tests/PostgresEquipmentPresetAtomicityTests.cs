using System.Text.Json.Nodes;
using Xunit;
using static LostFlag.Server.Tests.PostgresEquipmentUsageLifecycleTests;

namespace LostFlag.Server.Tests;

public sealed class PostgresEquipmentPresetAtomicityTests
{
    [Theory]
    [InlineData("equipment/enhance")]
    [InlineData("equipment/extend")]
    [InlineData("equipment/sale")]
    [InlineData("warehouse/stock")]
    public async Task FailedCleanupRollsBackAssetsEquipmentBothPresetsAndReplay(string route)
    {
        const string prefix = "/api";
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var ids = await scope.SeedAsync(session.Id);
        Ok(protocol, session, await Post(protocol, prefix, session, "deck/save_expedition_decks", new()
        {
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(3, 201, ids[0]))
        }));
        Ok(protocol, session, await Post(protocol, prefix, session, "deck/save_totalwar_decks", new()
        {
            ["decks"] = new JsonArray(ExpeditionDeckPolicyTests.Deck(1, 201, ids[0]))
        }));
        var original = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        var ledger = await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id);
        await scope.ExecuteAsync("CREATE FUNCTION reject_preset_cleanup() RETURNS trigger LANGUAGE plpgsql AS $$ " +
            "BEGIN RAISE EXCEPTION 'injected preset cleanup failure'; END; $$; " +
            "CREATE TRIGGER reject_preset_cleanup BEFORE UPDATE ON player_specialized_decks " +
            "FOR EACH ROW EXECUTE FUNCTION reject_preset_cleanup();", session.Id);
        var request = DisposalRequest(session, route, ids);
        var failed = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Post(protocol, prefix, session, route, request, "atomic-dispose"));
        Assert.Contains("injected preset cleanup failure", failed.Message, StringComparison.Ordinal);
        var after = Ok(protocol, session, await Post(protocol, prefix, session, "user/home", new()));
        foreach (var key in new[] { "user_equipments", "user_expedition_decks", "user_totalwar_decks" })
            Assert.True(JsonNode.DeepEquals(original[key], after[key]), key);
        Assert.Equal(original["user_status"]!["ordinary_coin"]!.GetValue<string>(),
            after["user_status"]!["ordinary_coin"]!.GetValue<string>());
        Assert.Equal(ledger, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_specialized_deck_equipments WHERE user_id=@user_id;", session.Id));
        await scope.ExecuteAsync("DROP TRIGGER reject_preset_cleanup ON player_specialized_decks; DROP FUNCTION reject_preset_cleanup();", session.Id);
        var result = Ok(protocol, session, await Post(protocol, prefix, session, route, request, "atomic-dispose"));
        Assert.True(JsonNode.DeepEquals(result,
            Ok(protocol, session, await Post(protocol, prefix, session, route, request, "atomic-dispose"))));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_expedition_deck_equipments WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_specialized_deck_equipments WHERE user_id=@user_id;", session.Id));
    }
}
