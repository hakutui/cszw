using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeMutationOperationIdTests
{
    public static TheoryData<string> NativePaths => new()
    {
        "/unit/use_exp_items", "/unit/skill_level_up", "/unit/rank_up",
        "/unit/exchange_rank_up_material", "/user/stamina_recover_item",
        "/user/stamina_recover", "/user/stamina_recover_precious_coin",
        "/training/battle_skip", "/training/limit_recovery", "/item/sale", "/item/exchange",
        "/expedition/use_items"
    };

    [Theory]
    [MemberData(nameof(NativePaths))]
    public void BothPrefixesPromoteNativeIdAndPreserveDomainAndIdentityFields(string route)
    {
        foreach (var prefix in new[] { "/api", "/api0000" })
        {
            var request = Request(new JsonObject { ["user_id"] = 260, ["uuid"] = "device",
                ["request_id"] = "c193-a1", ["domain"] = new JsonArray(1, 2) });
            var normalized = NativeMutationOperationId.Normalize(request, prefix + route);
            Assert.Equal("c193-a1", normalized.OperationId);
            Assert.False(normalized.Body.ContainsKey("request_id"));
            Assert.True(request.Body.ContainsKey("request_id"));
            Assert.Equal(260, normalized.Body["user_id"]!.GetValue<int>());
            Assert.Equal("device", normalized.Body["uuid"]!.GetValue<string>());
            Assert.True(JsonNode.DeepEquals(request.Body["domain"], normalized.Body["domain"]));
            Assert.Equal(request.DecryptedBody, normalized.DecryptedBody);
        }
    }

    [Theory]
    [InlineData("/api/gacha/play")]
    [InlineData("/api0000/shop/buy_item")]
    [InlineData("/api/unit/promotion")]
    [InlineData("/api0000/raidboss/battle_skip")]
    [InlineData("/api0000/mercenary/receive")]
    [InlineData("/api0000/unit/use_exp_items_extra")]
    [InlineData("/unit/use_exp_items")]
    [InlineData("/api/user/home")]
    public void OtherRoutesKeepTheirOwnRules(string path)
    {
        var request = Request(new JsonObject { ["request_id"] = "route-specific" });
        Assert.Same(request, NativeMutationOperationId.Normalize(request, path));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("[]")]
    [InlineData("{} ")]
    [InlineData("\"\"")]
    [InlineData("\"bad/id\"")]
    public void MalformedNativeIdsFailBeforeTheHandler(string json)
    {
        var request = Request(new JsonObject { ["request_id"] = JsonNode.Parse(json) });
        var error = Assert.Throws<ProtocolException>(() => NativeMutationOperationId.Normalize(request, "/api/item/sale"));
        Assert.Equal("operation_id_invalid", error.Code);
    }

    [Fact]
    public void HeaderAndBodyMustAgreeAndLegacyRequestsRemainUntouched()
    {
        var request = Request(new JsonObject { ["request_id"] = "same-id" }) with { OperationId = "same-id" };
        Assert.Equal("same-id", NativeMutationOperationId.Normalize(request, "/api/item/exchange").OperationId);
        var error = Assert.Throws<ProtocolException>(() => NativeMutationOperationId.Normalize(
            request with { OperationId = "other-id" }, "/api/item/exchange"));
        Assert.Equal("operation_id_conflict", error.Code);
        var legacy = Request(new JsonObject());
        Assert.Same(legacy, NativeMutationOperationId.Normalize(legacy, "/api/item/sale"));
        var plain = request with { IsEncrypted = false };
        Assert.Same(plain, NativeMutationOperationId.Normalize(plain, "/api/item/sale"));
        Assert.Throws<ProtocolException>(() => NativeMutationOperationId.Normalize(Request(
            new JsonObject { ["request_id"] = new string('x', 129) }), "/api/item/sale"));
    }

    private static ProtocolRequest Request(JsonObject body) =>
        new(new ProtocolHeader(), body, true, "key", null) { DecryptedBody = body.ToJsonString() };
}
