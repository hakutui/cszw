using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRescueCompatibilityTests
{
    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task PublisherVictoryGiftIsImmediateClaimableOnceAndDoesNotClearStage(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow;
        int sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? op = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body.DeepClone().AsObject(), op ?? "publisher-" + ++sequence, now, default);
        var normal = Post(); normal["target_battle_id"] = 5003107;
        Assert.Equal("rescue_target_not_veryhard", (await Assert.ThrowsAsync<ProtocolException>(() => Run(owner, "post_request", normal))).Code);
        await scope.ExecuteAsync("INSERT INTO player_stage_progress(user_id,stage_id,clear_count,is_cleared,mission_mask,first_cleared_at,updated_at) VALUES(@user_id,5003115,1,TRUE,7,NOW(),NOW());", owner.Id);
        Assert.Equal("rescue_target_already_cleared", (await Assert.ThrowsAsync<ProtocolException>(() => Run(owner, "post_request", Post()))).Code);
        await scope.ExecuteAsync("DELETE FROM player_stage_progress WHERE user_id=@user_id AND stage_id=5003115;", owner.Id);
        var post = await Run(owner, "post_request", Post());
        var identity = new JsonObject { ["auth_id"] = post["auth_id"]!.DeepClone() };
        await Run(helper, "accept", identity);
        await Run(helper, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 });
        var victory = new JsonObject { ["request_user_id"] = owner.Id, ["battle_result_type"] = 1 };
        var finish = await Run(helper, "battle_finish", victory, "publisher-victory");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester' AND assortment_type=1002 AND asset_id=0 AND amount=500 AND state='pending';", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COALESCE(SUM(amount),0) FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_stage_progress WHERE user_id=@user_id AND stage_id=5003115 AND is_cleared;", owner.Id));
        Assert.Equal("rescue_request_already_succeeded", (await Assert.ThrowsAsync<ProtocolException>(() => Run(owner, "post_request", Post()))).Code);
        Assert.True(JsonNode.DeepEquals(finish, await Run(helper, "battle_finish", victory, "publisher-victory")));
        await Run(helper, "commit_rescue_result", identity);
        var nextOwner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, nextOwner);
        var nextPost = await Run(nextOwner, "post_request", Post());
        await Run(helper, "accept", new() { ["auth_id"] = nextPost["auth_id"]!.DeepClone() });
        // A durable finish receipt is independent of a later accepted request.
        Assert.True(JsonNode.DeepEquals(finish, await Run(helper, "battle_finish", victory, "publisher-victory")));
        await Run(helper, "cancel_accept", new());
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM requester_rescue_entitlements WHERE requester_user_id=@user_id AND presentbox_slot_id IS NOT NULL;", owner.Id));
        var slot = (int)await scope.ScalarAsync("SELECT slot_id FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id);
        var presents = factory.Services.GetRequiredService<IPresentboxStore>();
        var claim = new PresentboxReceiveCommand(owner.Id, [slot], now.AddMinutes(1), now.AddMinutes(1), "publisher-gift-claim", "publisher-gift-claim");
        Assert.Equal(PresentboxReceiveStatus.Completed, (await presents.ReceiveAsync(claim, default)).Status);
        await presents.ReceiveAsync(claim, default);
        Assert.Equal(500, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1002 AND asset_id=0;", owner.Id));
    }

    [Fact]
    public async Task ReciprocalVictoriesLockPublishersAndHelpersWithoutDeadlock()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var left = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var right = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, left); await SeedAsync(scope, right);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string op) =>
            flow.ExecuteAsync(user.StoreSession, route, body, op, now, default);
        var leftPost = await Run(left, "post_request", Post(), "left-post");
        var rightPost = await Run(right, "post_request", Post(), "right-post");
        await Run(right, "accept", new() { ["auth_id"] = leftPost["auth_id"]!.DeepClone() }, "right-accept");
        await Run(left, "accept", new() { ["auth_id"] = rightPost["auth_id"]!.DeepClone() }, "left-accept");
        foreach (var user in new[] { left, right })
            await Run(user, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "reciprocal-start");
        await Task.WhenAll(new[] { left, right }.Select(user => Run(user, "battle_finish", new() { ["battle_result_type"] = 1 }, "reciprocal-finish")))
            .WaitAsync(TimeSpan.FromSeconds(30));
        foreach (var user in new[] { left, right })
            Assert.Equal(500, await scope.ScalarAsync("SELECT SUM(amount) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester' AND assortment_type=1002;", user.Id));
    }

    [Fact]
    public async Task PublisherGiftFailureRollsBackVictoryAndCanRetry()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var now = DateTimeOffset.UtcNow;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string op) =>
            flow.ExecuteAsync(user.StoreSession, route, body, op, now, default);
        var post = await Run(owner, "post_request", Post(), "rollback-post");
        await Run(helper, "accept", new() { ["auth_id"] = post["auth_id"]!.DeepClone() }, "rollback-accept");
        await Run(helper, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "rollback-start");
        await scope.ExecuteAsync("ALTER TABLE player_present_inbox ADD CONSTRAINT reject_requester_test CHECK (source_kind<>'rescue_requester');", owner.Id);
        await Assert.ThrowsAsync<PostgresException>(() => Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 }, "rollback-finish"));
        Assert.Equal(2, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM requester_rescue_entitlements WHERE requester_user_id=@user_id;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM human_rescue_successes WHERE user_id=@user_id;", helper.Id));
        await scope.ExecuteAsync("ALTER TABLE player_present_inbox DROP CONSTRAINT reject_requester_test;", owner.Id);
        await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 }, "rollback-finish");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
    }

    [Fact]
    public async Task PublisherEntitlementUsesFrozenDeploymentAndHasNoDailyCap()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        int sequence = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body) =>
            flow.ExecuteAsync(user.StoreSession, route, body, "period-" + ++sequence, DateTimeOffset.UtcNow, default);
        async Task ReplacePeriod(int index)
        {
            await scope.ExecuteAsync($"""
                UPDATE event_release_deployments SET retired_at=NOW() WHERE retired_at IS NULL;
                INSERT INTO event_release_deployments(deployment_id,revision_id,event_group_id,starts_at,ends_at,published_at)
                VALUES('34000000-0000-0000-0000-{index:000000000000}','32000000-0000-0000-0000-000000000001',3,
                    NOW(),NOW()+INTERVAL '30 days',NOW());
                """, owner.Id);
        }
        for (var index = 1; index <= 4; index++)
        {
            var post = await Run(owner, "post_request", Post());
            var identity = new JsonObject { ["auth_id"] = post["auth_id"]!.DeepClone() };
            await Run(helper, "accept", identity);
            await Run(helper, "battle_start", new() { ["stage_id"] = 5003115, ["deck_id"] = 1 });
            // Pending helpers keep the original period when publication changes.
            if (index == 1) await ReplacePeriod(index);
            await Run(helper, "battle_finish", new() { ["battle_result_type"] = 1 });
            await Run(helper, "commit_rescue_result", identity);
            if (index > 1 && index < 4) await ReplacePeriod(index);
        }
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(*) FROM requester_rescue_entitlements WHERE requester_user_id=@user_id;", owner.Id));
        Assert.Equal(4, await scope.ScalarAsync("SELECT COUNT(DISTINCT deployment_id) FROM requester_rescue_entitlements WHERE requester_user_id=@user_id;", owner.Id));
        Assert.Equal(2000, await scope.ScalarAsync("SELECT SUM(amount) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester' AND assortment_type=1002;", owner.Id));
        Assert.Equal(400, await scope.ScalarAsync("SELECT amount FROM player_asset_balances WHERE user_id=@user_id AND assortment_type=1040 AND asset_id=0;", helper.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM requester_rescue_entitlements WHERE requester_user_id=@user_id AND deployment_id='32000000-0000-0000-0000-000000000002';", owner.Id));
    }
}
