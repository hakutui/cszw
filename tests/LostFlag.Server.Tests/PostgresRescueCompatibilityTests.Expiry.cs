using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed partial class PostgresRescueCompatibilityTests
{
    [Theory]
    [InlineData("/api", false)]
    [InlineData("/api0000", true)]
    public async Task HumanOrderExpiresAt24HoursAndCanBeRepostedBeforeSweep(string prefix, bool accepted)
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        var protocol = new ProtocolTestClient(factory.CreateClient());
        var owner = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, prefix);
        await SeedAsync(scope, owner);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        // Backdate against the real worker clock without making these rows old enough
        // for the worker; the service calls below advance only the test clock.
        var created = DateTimeOffset.UtcNow.AddHours(-23);
        var now = created;
        var seq = 0;
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject body, string? operation = null) =>
            flow.ExecuteAsync(user.StoreSession, route, body, operation ?? $"expiry-{++seq}", now, default);
        var post = await Run(owner, "post_request", Post(), "expiry-post");
        var id = new JsonObject { ["auth_id"] = post["auth_id"]!.DeepClone() };
        var code = new JsonObject { ["rescue_code"] = post["rescue_code"]!.DeepClone() };
        now = created.AddDays(1).AddSeconds(-1);
        Assert.Single((await Run(owner, "request_list", new()))["rescue_requests"]!.AsArray());
        Assert.Single((await Run(helper, "acceptable_request_list", Filter()))["rescue_requests"]!.AsArray());
        Assert.Single((await Run(helper, "search_request", code))["rescue_requests"]!.AsArray());
        if (accepted) await Run(helper, "accept", id, "expiry-accept");

        now = created.AddDays(1);
        Assert.Empty((await Run(owner, "request_list", new()))["rescue_requests"]!.AsArray());
        Assert.Empty((await Run(helper, "acceptable_request_list", Filter()))["rescue_requests"]!.AsArray());
        Assert.Empty((await Run(helper, "search_request", code))["rescue_requests"]!.AsArray());
        var denied = await Assert.ThrowsAsync<ProtocolException>(() => Run(helper, "accept", accepted ? id : code, "expiry-accept"));
        Assert.Equal("rescue_request_unavailable", denied.Code);
        Assert.Equal("rescue_request_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
            Run(owner, "post_request", Post(), "expiry-post"))).Code);
        if (accepted)
            Assert.Equal("rescue_request_unavailable", (await Assert.ThrowsAsync<ProtocolException>(() =>
                Run(helper, "battle_start", id))).Code);
        Assert.Equal(accepted ? 1 : 0, await scope.ScalarAsync("SELECT status FROM player_rescue_requests WHERE requester_user_id=@user_id;", owner.Id));

        var replacement = await Run(owner, "post_request", Post());
        Assert.False(JsonNode.DeepEquals(post["auth_id"], replacement["auth_id"]));
        Assert.False(JsonNode.DeepEquals(post["rescue_code"], replacement["rescue_code"]));
        await Run(helper, "accept", new() { ["auth_id"] = replacement["auth_id"]!.DeepClone() });
        await using var connection = new NpgsqlConnection(scope.ConnectionString);
        await connection.OpenAsync();
        await RescueRequestExpiry.ExpireBatchAsync(connection, now, default);
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND status=5;", owner.Id));
        Assert.Equal(1, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id AND status=1;", owner.Id));
        Assert.Equal(0, await scope.ScalarAsync("SELECT COUNT(*) FROM player_present_inbox WHERE user_id=@user_id AND source_kind='rescue_requester';", owner.Id));
    }

    [Fact]
    public async Task SosReannouncesOwnedRequestsAtomicallyAndReplaysWithoutCreatingRequests()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable);
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var stranger = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, requester);
        await SeedAsync(scope, stranger);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var reset = NextTestReset();
        var created = reset.AddHours(-2);
        Task<JsonObject> Run(SupportTestSession user, string route, JsonObject input, string op, DateTimeOffset now) =>
            flow.ExecuteAsync(user.StoreSession, route, input, op, now, default);
        var auth = (await Run(requester, "post_request", Post(), "post", created))["auth_id"]!.GetValue<string>();
        var other = (await Run(stranger, "post_request", Post(), "post", created))["auth_id"]!.GetValue<string>();
        var sameDay = await Assert.ThrowsAsync<ProtocolException>(() => Run(requester, "sos",
            new JsonObject { ["auth_ids"] = new JsonArray(auth) }, "same-day-sos", created));
        Assert.Equal("rescue_sos_not_available_yet", sameDay.Code);
        var invalid = await Assert.ThrowsAsync<ProtocolException>(() => Run(requester, "sos", new JsonObject { ["auth_ids"] = new JsonArray(auth, other) }, "bad-sos", reset));
        Assert.Equal("rescue_not_owner", invalid.Code);
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COALESCE((requester_snapshot->>'sos_count')::integer,0) FROM player_rescue_requests WHERE requester_user_id=@user_id;", requester.Id));
        var body = new JsonObject { ["auth_ids"] = new JsonArray(auth, auth) };
        var sos = await Run(requester, "sos", body, "sos", reset);
        var replay = await Run(requester, "sos", body, "sos", reset);
        Assert.Equal(sos.ToJsonString(), replay.ToJsonString());
        Assert.Equal("1", sos["rescue_requests"]![0]!["sos_count"]!.GetValue<string>());
        Assert.NotEqual("0", sos["rescue_requests"]![0]!["last_sos_time"]!.GetValue<string>());
        Assert.Equal(1L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_rescue_requests WHERE requester_user_id=@user_id;", requester.Id));
        Assert.Equal(0L, await scope.ScalarAsync("SELECT COUNT(*) FROM player_operations WHERE user_id=@user_id AND operation_id='bad-sos';", requester.Id));
        var limited = await Assert.ThrowsAsync<ProtocolException>(() => Run(requester, "sos", body, "sos-again", reset));
        Assert.Equal("rescue_sos_daily_limit", limited.Code);
        var nextDay = await Assert.ThrowsAsync<ProtocolException>(() => Run(requester, "sos", body, "sos-next-day", reset.AddDays(1)));
        Assert.Equal("rescue_request_unavailable", nextDay.Code);
    }

    [Fact]
    public async Task SosOpensAtNextTokyoFiveAndSuccessfulReportCreditsFrozenCount()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory(Enable); using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        await SeedAsync(scope, requester);
        var flow = factory.Services.GetRequiredService<RescueFlowService>();
        var opened = NextTestReset();
        var created = opened.AddHours(-23);
        var posted = await flow.ExecuteAsync(requester.StoreSession, "post_request", Post(), "post", created, CancellationToken.None);
        var auth = posted["auth_id"]!.GetValue<string>();
        var body = new JsonObject { ["auth_ids"] = new JsonArray(auth) };
        var early = await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(requester.StoreSession,
            "sos", body, "early", opened.AddSeconds(-1), CancellationToken.None));
        Assert.Equal("rescue_sos_not_available_yet", early.Code);
        var sos = await flow.ExecuteAsync(requester.StoreSession, "sos", body, "open", opened, CancellationToken.None);
        Assert.Equal("1", sos["rescue_requests"]![0]!["sos_count"]!.ToString());
        await scope.ExecuteAsync("UPDATE player_rescue_requests SET requester_snapshot=jsonb_set(requester_snapshot,'{sos_count}','4'::jsonb) WHERE requester_user_id=@user_id;", requester.Id);
        await flow.ExecuteAsync(helper.StoreSession, "accept", new JsonObject { ["auth_id"] = auth }, "accept", opened, default);
        await flow.ExecuteAsync(helper.StoreSession, "battle_start", new JsonObject { ["stage_id"] = 5003115, ["deck_id"] = 1 }, "start", opened, default);
        await flow.ExecuteAsync(helper.StoreSession, "battle_finish", new JsonObject { ["battle_result_type"] = 1 }, "finish", opened, default);
        var commits = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            flow.ExecuteAsync(helper.StoreSession, "commit_rescue_result", new JsonObject(), "report", opened, default)));
        Assert.All(commits, r => Assert.Equal("5", r["reward_accept_point"]!.ToString()));
        Assert.Equal(5, await scope.ScalarAsync("SELECT accept_point FROM player_rescue_profiles WHERE user_id=@user_id;", helper.Id));
    }

    private static DateTimeOffset NextTestReset() =>
        new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1).AddHours(20), TimeSpan.Zero);
}
