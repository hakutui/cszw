using System.Net;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresArtifactPointTests
{
    private const long Module = 10101101;
    private const long LimitedModule = 71701116;

    [Theory]
    [InlineData("/api", 0)]
    [InlineData("/api0000", 0)]
    [InlineData("/api", 1)]
    [InlineData("/api0000", 1)]
    public async Task NativePointActivationAndUpgradePreserveStockReplayAndRelogin(string prefix, int stock)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Points(scope, session, 100);
        if (stock > 0)
        {
            await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
                "VALUES(@user_id,10101,10101101,1); " +
                "INSERT INTO player_artifact_modules(user_id,artifact_module_id,current_level,got_at,updated_at) " +
                "VALUES(@user_id,10101101,0,'2026-01-01Z','2026-01-01Z');", session.Id);
        }

        var active = Ok(protocol, session, await Post(protocol, prefix, session, "module_activate", Module,
            operation: "first-activation"));
        AssertModule(active, 1, 0, stock > 0 ? 100 : 92);
        Assert.True(JsonNode.DeepEquals(active, Ok(protocol, session, await Post(protocol, prefix, session,
            "module_activate", Module, operation: "first-activation"))));
        if (stock > 0)
            Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_artifact_modules " +
                "WHERE user_id=@user_id AND got_at='2026-01-01Z';", session.Id));

        // Level 2 needs one copy, level 3 two more. Spend stock first and price only the shortage.
        var upgraded = Ok(protocol, session, await Post(protocol, prefix, session, "module_upgrade", Module,
            level: 3, operation: "upgrade-shortfall"));
        var remaining = 92 - (3 - stock) * 8;
        AssertModule(upgraded, 3, 0, remaining);
        Assert.True(JsonNode.DeepEquals(upgraded, Ok(protocol, session, await Post(protocol, prefix, session,
            "module_upgrade", Module, level: 3, operation: "upgrade-shortfall"))));
        session = await MercenarySupportTestScope.LoginAsync(protocol, prefix, session.Uuid);
        var listed = Ok(protocol, session, await protocol.PostEncryptedAsync(prefix + "/artifact/module_list",
            session.Key, new JsonObject(), session.UserId, session.Token, session.SessionId));
        var module = Assert.Single(listed["user_artifact_modules"]!.AsArray())!;
        Assert.Equal("3", module["current_level"]!.GetValue<string>());
        Assert.Equal("0", module["stock_num"]!.GetValue<string>());
        Assert.Equal(remaining, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10000 AND asset_id=0;", session.Id));
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task InsufficientPointsRollbackActivationAndMixedUpgradeAndAllowRetry(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Points(scope, session, 7);
        Error(await Post(protocol, prefix, session, "module_activate", Module, operation: "activation"), "inventory_insufficient");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_artifact_modules WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger WHERE user_id=@user_id;", session.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND state='pending';", session.Id));
        await Points(scope, session, 8);
        AssertModule(Ok(protocol, session, await Post(protocol, prefix, session, "module_activate", Module,
            operation: "activation")), 1, 0, 0);
        await scope.ExecuteAsync("INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            "VALUES(@user_id,10101,10101101,1);", session.Id);
        Error(await Post(protocol, prefix, session, "module_upgrade", Module, 3, "upgrade"), "inventory_insufficient");
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10101;", session.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT current_level FROM player_artifact_modules WHERE user_id=@user_id;", session.Id));
        await Points(scope, session, 16);
        AssertModule(Ok(protocol, session, await Post(protocol, prefix, session, "module_upgrade", Module,
            3, "upgrade")), 3, 0, 0);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task LimitedModulesRejectPointActivationAndShortageCompensation(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Points(scope, session, 100);
        Error(await Post(protocol, prefix, session, "module_activate", LimitedModule), "artifact_module_activation_unavailable");
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_artifact_modules WHERE user_id=@user_id;", session.Id));
        await scope.ExecuteAsync("INSERT INTO player_artifact_modules(user_id,artifact_module_id,current_level,got_at,updated_at) " +
            "VALUES(@user_id,71701116,1,NOW(),NOW()); " +
            "INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) VALUES(@user_id,10101,71701116,1);", session.Id);
        Error(await Post(protocol, prefix, session, "module_upgrade", LimitedModule, 3), "inventory_insufficient");
        Assert.Equal(1, await scope.ScalarAsync("SELECT amount FROM player_asset_balances " +
            "WHERE user_id=@user_id AND assortment_type=10101;", session.Id));
        await scope.ExecuteAsync("UPDATE player_asset_balances SET amount=2 WHERE user_id=@user_id AND assortment_type=10101;", session.Id);
        AssertModule(Ok(protocol, session, await Post(protocol, prefix, session, "module_upgrade", LimitedModule, 3)), 3, 0, 100);
    }

    [Theory]
    [InlineData("/api")]
    [InlineData("/api0000")]
    public async Task ConcurrentFirstActivationChargesOnceWithoutAnOperationId(string prefix)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Configure);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var session = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await Points(scope, session, 100);
        var results = await Task.WhenAll(Post(protocol, prefix, session, "module_activate", Module),
            Post(protocol, prefix, session, "module_activate", Module));
        AssertModule(Ok(protocol, session, Assert.Single(results, r => r.StatusCode == HttpStatusCode.OK)), 1, 0, 92);
        Error(Assert.Single(results, r => r.StatusCode != HttpStatusCode.OK), "artifact_module_already_active");
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_asset_ledger " +
            "WHERE user_id=@user_id AND source_kind='artifact-activate';", session.Id));
    }

    private static Task Points(MercenarySupportTestScope scope, SupportTestSession session, int amount) =>
        scope.ExecuteAsync($"INSERT INTO player_asset_balances(user_id,assortment_type,asset_id,amount) " +
            $"VALUES(@user_id,10000,0,{amount}) ON CONFLICT(user_id,assortment_type,asset_id) DO UPDATE SET amount=EXCLUDED.amount;", session.Id);

    private static Task<ProtocolHttpResponse> Post(ProtocolTestClient protocol, string prefix,
        SupportTestSession session, string route, long module, int? level = null, string? operation = null)
    {
        var body = new JsonObject { ["artifact_module_id"] = module, ["user_id"] = session.Id, ["uuid"] = session.Uuid };
        if (level is not null) body["level"] = level.Value;
        return protocol.PostEncryptedAsync(prefix + "/artifact/" + route, session.Key, body,
            session.UserId, session.Token, session.SessionId, operationId: operation);
    }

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

    private static void AssertModule(JsonObject body, int level, int stock, int points)
    {
        var module = Assert.Single(body["user_artifact_modules"]!.AsArray())!;
        Assert.Equal(level.ToString(), module["current_level"]!.GetValue<string>());
        Assert.Equal(stock.ToString(), module["stock_num"]!.GetValue<string>());
        Assert.Equal(points.ToString(), body["user_ruin_status"]!["ruin_point"]!.GetValue<string>());
        Assert.Equal("0", body["user_ruin_status"]!["total_ruin_point"]!.GetValue<string>());
    }

    private static void Configure(IWebHostBuilder builder)
    {
        builder.UseSetting("Ruin:EnableExploration", "true");
        builder.UseSetting("LostFlag:CompatibilityServerTime", "2030-05-06T03:00:00+00:00");
    }
}
