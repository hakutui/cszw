using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRescueCompatibilityTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task HumanDailyRewardsFreezeAtVictoryAndCannotBeSavedAcrossReset(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(builder => { Enable(builder); builder.UseSetting("NpcRescue:Enabled", "true"); });
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var owner2 = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var independent = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, owner); await SeedAsync(scope, owner2);
        var owners = new List<SupportTestSession> { owner, owner2 };
        for (var i = 0; i < 4; i++)
        {
            var additional = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await SeedAsync(scope, additional);
            owners.Add(additional);
        }
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = new DateTimeOffset(2026, 11, 12, 3, 50, 0, TimeSpan.FromHours(8));
        int seq = 0;
        Task<JsonObject> Run(SupportTestSession who, string route, JsonObject body, string? op = null) =>
            flow.ExecuteAsync(new FriendSession(who.Id, who.Token, who.SessionId, who.Uuid), route, body,
                op ?? "daily-" + ++seq, now.ToUniversalTime(), CancellationToken.None);
        async Task<JsonObject> Win(SupportTestSession requester, SupportTestSession who, bool success = true)
        {
            var posted = await Run(requester, "post_request", Post());
            var id = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
            await Run(who, "accept", id);
            var start = await Run(who, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 });
            await Run(who, "battle_finish", new()
            {
                ["battle_result_type"] = success ? 1 : 2,
                ["units"] = new JsonArray(start["decks"]![0]!["positions"]!.AsArray().OfType<JsonObject>()
                    .Select(p => (JsonNode)new JsonObject { ["pos"] = p["pos"]!.DeepClone(), ["unit_id"] = p["unit_id"]!.DeepClone(), ["hp"] = success ? 1 : 0 }).ToArray()),
                ["summoned_units"] = new JsonArray(), ["boss_info"] = new JsonObject()
            });
            return id;
        }
        var failed = await Win(owner, helper, false);
        Assert.Empty((await Run(helper, "commit_rescue_result", failed))["rewards"]!.AsArray());
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id", helper.Id));
        JsonObject? delayed = null;
        for (var i = 0; i < 4; i++)
        {
            delayed = await Win(owners[i], helper);
            Assert.Equal(i + 1, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id", helper.Id));
            if (i == 3) break;
            var board = await Run(helper, "accepted_request_detail", delayed);
            Assert.Equal(Math.Max(0, 2 - i), board["npc_rescue_board"]!["human_daily_remaining"]!.GetValue<int>());
            Assert.Equal(3, board["npc_rescue_board"]!["daily_remaining"]!.GetValue<int>());
            var claim = await Run(helper, "commit_rescue_result", delayed, "claim-" + i);
            Assert.Equal("100", claim["rewards"]![0]!["any_num"]!.ToString());
            await Run(helper, "commit_rescue_result", delayed, "claim-" + i);
        }
        Assert.Equal(300, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0", helper.Id));
        now = new DateTimeOffset(2026, 11, 12, 4, 0, 0, TimeSpan.FromHours(8));
        Assert.Empty((await Run(helper, "commit_rescue_result", delayed!))["rewards"]!.AsArray());
        Assert.Equal(4, await scope.ScalarAsync("SELECT total_rescue_count FROM player_rescue_profiles WHERE user_id=@user_id", helper.Id));
        var next = await Win(owners[4], helper);
        Assert.Single((await Run(helper, "commit_rescue_result", next))["rewards"]!.AsArray());
        Assert.Equal(400, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0", helper.Id));
        var separate = await Win(owners[5], independent);
        Assert.Single((await Run(independent, "commit_rescue_result", separate))["rewards"]!.AsArray());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id AND business_date='2026-11-12'", helper.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM npc_rescue_successes WHERE user_id=@user_id", helper.Id));
    }
}
