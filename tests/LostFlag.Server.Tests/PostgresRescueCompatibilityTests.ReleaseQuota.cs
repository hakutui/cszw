using LostFlag.Server.Application;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using System.Text.Json.Nodes;
namespace LostFlag.Server.Tests;
public sealed partial class PostgresRescueCompatibilityTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task FiveHumanRequestsPayAndTheSixthCanFinishWithoutReward(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = new DateTimeOffset(2026, 11, 21, 3, 59, 0, TimeSpan.FromHours(8)).ToUniversalTime();
        Task<JsonObject> Run(SupportTestSession session, string route, JsonObject body, string? operation = null) =>
            flow.ExecuteAsync(session.StoreSession, route, body, operation, now, CancellationToken.None);
        for (var i = 0; i < 7; i++)
        {
            var requester = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
            await SeedAsync(scope, requester);
            var posted = await Run(requester, "post_request", Post(), $"quota-post-{i}");
            var id = new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() };
            await Run(helper, "accept", id, $"quota-accept-{i}");
            await Run(helper, "battle_start", id, $"quota-start-{i}");
            var finish = new JsonObject { ["battle_result_type"] = 1 };
            var win = await Run(helper, "battle_finish", finish, $"quota-finish-{i}");
            Assert.Equal("1", win["rescue_result_type"]!.ToString());
            await Run(helper, "battle_finish", finish, $"quota-finish-{i}");
            var expectedRemaining = Math.Max(0, 4 - i);
            if (i == 5)
            {
                now = now.AddMinutes(1);
                expectedRemaining = 5;
            }
            else if (i == 6) expectedRemaining = 4;
            var report = await Run(helper, "commit_rescue_result", id, $"quota-report-{i}");
            if (i == 5) Assert.Empty(report["rewards"]!.AsArray());
            else Assert.Equal("100", Assert.Single(report["rewards"]!.AsArray())!["any_num"]!.ToString());
            Assert.Equal(expectedRemaining, report["human_rescue_board"]!["daily_remaining"]!.GetValue<int>());
            Assert.Empty((await Run(helper, "commit_rescue_result", id, $"quota-report-again-{i}"))["rewards"]!.AsArray());
        }
        Assert.Equal(7L, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id AND ordinal=6 AND reward_point=0;", helper.Id));
        Assert.Equal(7L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_rewarded_requests WHERE user_id=@user_id;", helper.Id));
        Assert.Equal(600L, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
    }

}
