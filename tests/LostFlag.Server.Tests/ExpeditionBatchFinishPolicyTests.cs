using System.Text.Json.Nodes;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class ExpeditionBatchFinishPolicyTests
{
    [Fact]
    public void NativeIntegerListIsSortedForReplayIdentity() => Assert.Equal(new long[] { 4, 12 },
        ExpeditionBatchFinishPolicy.Parse(JsonNode.Parse("{\"auth_ids\":[12,4]}")!.AsObject()));

    [Theory]
    [InlineData("{}")] [InlineData("{\"auth_ids\":null}")] [InlineData("{\"auth_ids\":[]}")]
    [InlineData("{\"auth_ids\":[1,1]}")] [InlineData("{\"auth_ids\":[0]}")]
    [InlineData("{\"auth_ids\":[-1]}")] [InlineData("{\"auth_ids\":[\"1\"]}")]
    [InlineData("{\"auth_ids\":[1.1]}")] [InlineData("{\"auth_ids\":[true]}")]
    [InlineData("{\"auth_ids\":[2147483648]}")] [InlineData("{\"auth_ids\":[{}]}")]
    [InlineData("{\"auth_ids\":[1,2,3,4,5,6,7,8]}")]
    [InlineData("{\"auth_ids\":[1],\"reward\":999}")]
    public void InvalidBatchCannotReachPersistence(string json) =>
        Assert.Throws<ProtocolException>(() => ExpeditionBatchFinishPolicy.Parse(JsonNode.Parse(json)!.AsObject()));
}
