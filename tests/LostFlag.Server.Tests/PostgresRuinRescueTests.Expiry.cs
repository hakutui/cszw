using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRuinRescueTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiryPreservesInFlightSettlementButReleasesAnAbandonedRuinSlot(bool abandon)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var mirrors = await Seed(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var created = DateTimeOffset.UtcNow;
        var now = created;
        var sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body, operation ?? $"expiry-ruin-{++sequence}", now, default, supportsRuinRescue: true);
        var post = await Run(owner, "post_request", Post(60));
        var id = new JsonObject { ["auth_id"] = post["auth_id"]!.DeepClone() };
        now = created.AddDays(1).AddSeconds(-1);
        await Run(helper, "accept", id);
        await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]) });
        await Run(helper, "battle_start", new() { ["deck_id"] = 1, ["stage_id"] = 0 });

        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        now = created.AddDays(1);
        await RescueRequestExpiry.ExpireBatchAsync(connection, now, default);
        Assert.Equal(2, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND completed_at IS NULL;", owner.Id));

        if (abandon)
        {
            now = created.AddHours(26);
            Assert.Equal("rescue_request_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
                Run(helper, "battle_finish", new() { ["auth_id"] = id["auth_id"]!.DeepClone(), ["battle_result_type"] = 1 }))).Code);
            await RescueRequestExpiry.ExpireBatchAsync(connection, now, default);
            Assert.Equal(5, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_ruin_battles WHERE user_id=@user_id AND result_type=0 AND completed_at IS NOT NULL;", owner.Id));
            Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
            var next = await Run(owner, "post_request", Post(60));
            await Run(helper, "accept", new() { ["auth_id"] = next["auth_id"]!.DeepClone() });
            await Run(helper, "save_decks", new() { ["decks"] = Deck(201, mirrors[0]) });
            await Run(helper, "battle_start", new() { ["deck_id"] = 1, ["stage_id"] = 0 });
        }
        else
        {
            var victory = new JsonObject { ["battle_result_type"] = 1 };
            var finish = await Run(helper, "battle_finish", victory, "expiry-ruin-finish");
            now = created.AddHours(26);
            await RescueRequestExpiry.ExpireBatchAsync(connection, now, default);
            Assert.True(JsonNode.DeepEquals(finish, await Run(helper, "battle_finish", victory, "expiry-ruin-finish")));
            await Run(helper, "commit_rescue_result", id);
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester' AND assortment_type=1002 AND amount=500;", owner.Id));
            Assert.Equal(100, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        }
    }
}
