using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ClientRuinRescueCompatibilityTests
{
    [Fact]
    public void DiscoveryEventProjectionResolvesOnlyTheSameApprovedActivityRuin()
    {
        var catalog = NativeRescueRequestSettingCatalog.Instance;
        var rows = catalog.PublishedSettings(false, includeRuin: true)
            .Where(row => row.BattleCategory == 3).ToArray();
        foreach (var ruin in Enumerable.Range(101, 22))
        {
            var expected = Assert.Single(rows.Where(row => row.BattleId == ruin).Select(row => row.EventId).Distinct());
            Assert.Equal(expected, catalog.ResolveRuinDiscoveryEventId(9_000_001 + ruin * 10));
            Assert.Equal(expected, catalog.ResolveRuinDiscoveryEventId(expected));
            Assert.DoesNotContain(rows.Where(row => row.EventId == expected), row => row.BattleId != ruin);
        }
        foreach (var unchanged in new[] { 0, 1, 9_000_011, 9_001_001, 9_001_010, 9_001_012, 9_001_231, int.MaxValue })
            Assert.Equal(unchanged, catalog.ResolveRuinDiscoveryEventId(unchanged));
        Assert.Equal(6, rows.Where(row => row.EventId == 0).Select(row => row.BattleId).Distinct().Count());
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(218, true, false)]
    [InlineData(219, true, false)]
    [InlineData(220, true, false)]
    [InlineData(221, true, true)]
    [InlineData(222, true, true)]
    [InlineData(int.MaxValue, true, true)]
    [InlineData(221, false, false)]
    public void CapabilityUsesEncryptedProtocolCodeRatherThanDisplayVersion(int code, bool encrypted, bool expected)
    {
        var request = Request(code, encrypted);
        Assert.Equal(expected, Client195PatchCompatibility.SupportsRuinRescue(request));
        foreach (var category in new[] { 1, 2 }) RescueFlowService.RequireRuinRescueClient(false, category);
        if (expected) RescueFlowService.RequireRuinRescueClient(true, 3);
        else Assert.Equal("ruin_rescue_client_required",
            Assert.Throws<ProtocolException>(() => RescueFlowService.RequireRuinRescueClient(false, 3)).Code);
    }

    [Theory]
    [InlineData(220, 1)]
    [InlineData(221, 2)]
    [InlineData(222, 2)]
    public void OldClientsLoseOnlyRuinDiscoveryAndCategoryStartDate(int code, int expectedRows)
    {
        var catalog = NativeRescueRequestSettingCatalog.Instance;
        var normal = catalog.PublishedSettings(true, true).First(row => row.BattleCategory == 1);
        var ruin = catalog.PublishedSettings(true, true).First(row => row.BattleCategory == 3);
        var orders = new JsonArray(new JsonObject { ["target_battle_category"] = "1" },
            new JsonObject { ["target_battle_category"] = 3 });
        var body = new JsonObject
        {
            ["game_settings"] = new JsonArray(Setting("rescue_category_start_date", 0),
                Setting("rescue_category_start_date", 3), Setting("ruin_start_date", 3)),
            ["rescue_requests"] = orders.DeepClone(),
            ["user_rescue_requests"] = orders.DeepClone(),
            ["user_rescue_request_records"] = new JsonArray(
                new JsonObject { ["rescue_request_setting_id"] = normal.Id.ToString() },
                new JsonObject { ["rescue_request_setting_id"] = ruin.Id }),
            ["rescue_request"] = orders[1]!.DeepClone(),
            ["suspended_rescue_accept_info"] = new JsonObject { ["user_rescue_accept_status"] = orders[1]!.DeepClone() }
        };
        Client195PatchCompatibility.Project(Request(code), body);
        Assert.Equal(expectedRows, body["rescue_requests"]!.AsArray().Count);
        Assert.Equal(expectedRows, body["user_rescue_requests"]!.AsArray().Count);
        Assert.Equal(expectedRows, body["user_rescue_request_records"]!.AsArray().Count);
        Assert.Equal(expectedRows + 1, body["game_settings"]!.AsArray().Count);
        Assert.Equal("3", body["rescue_request"]!["target_battle_category"]!.ToString());
        Assert.NotNull(body["suspended_rescue_accept_info"]);
    }

    [Fact]
    public void ExistingRequesterDetailsRemainAvailableForResultCommitAndCancellation()
    {
        foreach (var route in new[] { "request_result_list", "requested_request_detail" })
        {
            var body = new JsonObject { ["rescue_requests"] = new JsonArray(
                new JsonObject { ["target_battle_category"] = "3" }) };
            Client195PatchCompatibility.Project(Request(220) with { RequestPath = "/api/rescue/" + route }, body);
            Assert.Single(body["rescue_requests"]!.AsArray());
        }
    }

    [Fact]
    public async Task CapabilityIsPerCallAndCannotBleedIntoFollowingRequests()
    {
        var flow = new RescueFlowService(new ConfigurationBuilder().Build());
        var session = new FriendSession(1, "test", "test", "test");
        var body = new JsonObject { ["target_battle_category"] = 3 };
        var acceptedVersion = await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(
            session, "post_request", body, null, DateTimeOffset.UtcNow, default, supportsRuinRescue: true));
        Assert.NotEqual("ruin_rescue_client_required", acceptedVersion.Code);
        var oldVersion = await Assert.ThrowsAsync<ProtocolException>(() => flow.ExecuteAsync(
            session, "post_request", body, null, DateTimeOffset.UtcNow, default));
        Assert.Equal("ruin_rescue_client_required", oldVersion.Code);
    }

    private static ProtocolRequest Request(int code, bool encrypted = true) =>
        new(new() { AppVersion = "1.9.999", NpcRescueVersion = Client195PatchCompatibility.NpcMarker },
            new(), encrypted, "", null) { ClientVersion = code };

    private static JsonObject Setting(string category, int key) =>
        new() { ["key_category"] = category, ["key_id"] = key.ToString() };
}
