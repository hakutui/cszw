using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinAdditionalRewardPolicyTests
{
    [Fact]
    public void NativeKeysMergeAndSortAndOnlyMatchTheirSourcedRuin()
    {
        for (var ruin = 103; ruin <= 122; ruin++)
        {
            var item = ruin - 102 + 40010000;
            var result = RuinAdditionalRewardPolicy.Normalize(ruin, new JsonArray(Row(40020001, 1), Row(item, 2), Row(item, 3)));
            Assert.Equal(2, result.Count);
            Assert.Equal(item, result[0]!["item_id"]!.GetValue<int>());
            Assert.Equal(5, result[0]!["use_num"]!.GetValue<int>());
            Assert.Throws<ProtocolException>(() => RuinAdditionalRewardPolicy.Normalize(ruin - 1, new JsonArray(Row(item, 1))));
        }
        Assert.Single(RuinAdditionalRewardPolicy.Normalize(1, new JsonArray(Row(40020001, 99))));
    }

    [Fact]
    public void InvalidCountsAndUnknownItemsCannotChargeAnything()
    {
        foreach (var rows in new JsonArray[] { new(), new(Row(1, 1)), new(Row(40020001, 0)),
            new(Row(40020001, -1)), new(Row(40020001, 100)), new(Row(40020001, 99), Row(40020001, 1)) })
            Assert.Equal("invalid_ruin_items", Assert.Throws<ProtocolException>(() => RuinAdditionalRewardPolicy.Normalize(1, rows)).Code);
    }

    private static JsonObject Row(int item, int count) => new() { ["item_id"] = item.ToString(), ["use_num"] = count.ToString() };
}
