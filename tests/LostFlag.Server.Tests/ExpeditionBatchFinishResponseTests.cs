using System.Text.Json.Nodes;
using LostFlag.Server.Endpoints;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionBatchFinishResponseTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void MixedBoostBatchSupportsEveryNativeSelectedRequest(int selected)
    {
        var body = JsonNode.Parse("""
            {"reward":{"ordinary_coin":"4560","conquest_point":"4560",
              "unit_exp_info":[{"auth_id":"11","unit_exp":"80"},
                {"auth_id":"22","unit_exp":"80"},{"auth_id":"33","unit_exp":"48"}],
              "boost_unit_exp_info":[{"auth_id":"22","unit_exp":"40"}]},
              "success_info":[{"auth_id":"11","success_type":"1"},
                {"auth_id":"22","success_type":"1"},{"auth_id":"33","success_type":"1"}]}
            """)!.AsObject();
        var original = body.DeepClone().AsObject();
        if (selected != 1)
            Assert.Throws<NullReferenceException>(() => ReadNativeBoost(body, selected));

        ExpeditionEndpoints.RestoreBatchFinishBoostRows(body);

        Assert.Equal(selected == 1 ? "40" : "0", ReadNativeBoost(body, selected));
        Assert.Equal(3, body["reward"]!["boost_unit_exp_info"]!.AsArray().Count);
        var normalized = body.DeepClone();
        ExpeditionEndpoints.RestoreBatchFinishBoostRows(body);
        Assert.True(JsonNode.DeepEquals(normalized, body));
        body["reward"]!["boost_unit_exp_info"] = original["reward"]!["boost_unit_exp_info"]!.DeepClone();
        Assert.True(JsonNode.DeepEquals(original, body), "Only missing boost rows may change.");
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    public void LegacyUnboostedBatchPublishesExplicitZero(string legacyBoost)
    {
        var body = JsonNode.Parse("{\"reward\":{\"unit_exp_info\":[{\"auth_id\":\"11\",\"unit_exp\":\"48\"}]," +
            "\"boost_unit_exp_info\":" + legacyBoost + "}}")!.AsObject();

        ExpeditionEndpoints.RestoreBatchFinishBoostRows(body);

        Assert.Equal("0", ReadNativeBoost(body, 0));
    }

    // ARM64 ExpeditionCollectFinish b__2 at 0x254724c / 0x25472d4
    // selects a base-EXP row, finds its boost by auth_id, then reads unit_exp.
    private static string ReadNativeBoost(JsonObject body, int selected)
    {
        var reward = body["reward"]!;
        var auth = reward["unit_exp_info"]![selected]!["auth_id"]!.GetValue<string>();
        var boost = reward["boost_unit_exp_info"]!.AsArray()
            .FirstOrDefault(row => row!["auth_id"]!.GetValue<string>() == auth);
        return boost!["unit_exp"]!.GetValue<string>();
    }
}
