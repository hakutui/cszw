using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PostgresNativeRescueSettingFilterTests
{
    [Fact]
    public async Task NativeHistoryIsGroupedWithoutRequestListLimitAndSurvivesCancelAndReplay()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var requester = await MercenarySupportTestScope.LoginAsync(new ProtocolTestClient(client), "/api");
        var flow = new RescueFlowService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Provider"] = "Postgres", ["ConnectionStrings:LostFlag"] = scope.ConnectionString
        }).Build());
        var now = DateTimeOffset.UtcNow;
        var body = new JsonObject
        {
            ["target_battle_category"] = 1, ["target_battle_id"] = 5049107,
            ["target_battle_level"] = 1, ["public_type"] = 1
        };
        Task<JsonObject> Execute(string route, JsonObject request, string? operation = null) =>
            flow.ExecuteAsync(requester.StoreSession, route, request.DeepClone().AsObject(), operation, now, CancellationToken.None);
        var posted = await Execute("post_request", body, "history-post");
        Assert.Equal("491", posted["rescue_request"]!["target_event_id"]!.GetValue<string>());
        var record = posted["user_rescue_request_record"]!.AsObject();
        Assert.Equal(3, record.Count);
        Assert.Equal("100004", record["rescue_request_setting_id"]!.GetValue<string>());
        Assert.Equal("1", record["requested_count"]!.GetValue<string>());
        Assert.Equal(ProtocolTime.Format(now), record["last_requested_time"]!.GetValue<string>());
        Assert.True(JsonNode.DeepEquals(posted, await Execute("post_request", body, "history-post")));
        var cancelled = await Execute("cancel_request", new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() }, "history-cancel");
        Assert.True(JsonNode.DeepEquals(record, cancelled["user_rescue_request_record"]));
        Assert.Equal("90", cancelled["user_rescue_request"]!["status"]!.GetValue<string>());
        Assert.NotNull(cancelled["rescue_requests"]);
        Assert.NotNull(cancelled["user_rescue_requests"]);
        var cancelReplay = await Execute("cancel_request", new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() }, "history-cancel");
        Assert.True(JsonNode.DeepEquals(cancelled, cancelReplay));
        await scope.ExecuteAsync("INSERT INTO player_rescue_requests(rescue_code,requester_user_id,target_event_id,target_battle_category," +
            "target_battle_id,target_battle_level,public_type,rescue_battle_type,status,requester_snapshot,created_at,updated_at) " +
            "SELECT 'history-'||n,@user_id,491,1,5049107,99,1,2,5,'{}'::jsonb,CURRENT_TIMESTAMP-INTERVAL '1 day',CURRENT_TIMESTAMP " +
            "FROM generate_series(1,101) n;", requester.Id);
        var list = await Execute("request_list", new JsonObject());
        Assert.Equal(100, list["rescue_requests"]!.AsArray().Count);
        var history = Assert.Single(list["user_rescue_request_records"]!.AsArray())!;
        Assert.Equal("102", history["requested_count"]!.GetValue<string>());
        Assert.Equal("100004", history["rescue_request_setting_id"]!.GetValue<string>());
        var results = await Execute("request_result_list", new JsonObject { ["auth_id"] = posted["auth_id"]!.DeepClone() });
        Assert.True(JsonNode.DeepEquals(history, Assert.Single(results["user_rescue_request_records"]!.AsArray())));
        Assert.Single(results["user_rescue_requests"]!.AsArray());
        var unknown = await Assert.ThrowsAsync<ProtocolException>(() => Execute("post_request", new JsonObject
        {
            ["target_battle_category"] = 1, ["target_battle_id"] = 2001, ["target_battle_level"] = 1
        }, "history-unknown"));
        Assert.Equal("rescue_target_not_recovered", unknown.Code);
    }

    [Fact]
    public async Task NativeSettingFilterUsesTargetUnionRejectsUnknownAndDoesNotInventRaidSetting()
    {
        await using var scope = await MercenarySupportTestScope.CreateAsync();
        using var factory = scope.Factory();
        using var client = factory.CreateClient();
        var protocol = new ProtocolTestClient(client);
        var requester = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var helper = await MercenarySupportTestScope.LoginAsync(protocol, "/api");
        var flow = new RescueFlowService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:Provider"] = "Postgres", ["ConnectionStrings:LostFlag"] = scope.ConnectionString
        }).Build());
        foreach (var stage in new[] { 5049107, 5049108 })
            await flow.ExecuteAsync(requester.StoreSession, "post_request", new JsonObject
            {
                ["target_event_id"] = 491, ["target_battle_category"] = 1, ["target_battle_id"] = stage,
                ["target_battle_level"] = 99, ["public_type"] = 1
            }, $"native-filter-post-{stage}", DateTimeOffset.UtcNow, CancellationToken.None);

        async Task<JsonArray> ListAsync(int category, params int[] settings) =>
            (await flow.ExecuteAsync(helper.StoreSession, "acceptable_request_list", new JsonObject
            {
                ["target_event_id"] = 491, ["target_battle_category"] = category,
                ["filter_condition"] = new JsonObject
                {
                    ["public_types"] = new JsonArray(1),
                    ["rescue_request_setting_ids"] = new JsonArray(settings.Select(id => (JsonNode?)JsonValue.Create(id)).ToArray())
                }
            }, null, DateTimeOffset.UtcNow, CancellationToken.None))["rescue_requests"]!.AsArray();

        Assert.Equal(2, (await ListAsync(1)).Count);
        var selected = Assert.Single(await ListAsync(1, 100004))!;
        Assert.Equal("5049107", selected["target_battle_id"]!.GetValue<string>());
        Assert.Equal(2, (await ListAsync(1, 100004, 100005)).Count);
        Assert.Single(await ListAsync(1, 100004, 100004));
        Assert.Empty(await ListAsync(1, 100003));
        Assert.Empty(await ListAsync(2, 100004));
        var unknown = await Assert.ThrowsAsync<ProtocolException>(() => ListAsync(1, int.MaxValue));
        Assert.Equal("invalid_rescue_acceptable_request_list_body", unknown.Code);
    }
}
