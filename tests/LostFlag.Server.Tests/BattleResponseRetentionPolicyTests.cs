using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleResponseRetentionPolicyTests
{
    [Theory]
    [InlineData("{\"$lostflag_battle_response_expired\":1}", true)]
    [InlineData("{ \"$lostflag_battle_response_expired\" : 1 }", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("{}", false)]
    [InlineData("{\"reward\":{}}", false)]
    [InlineData("{\"$lostflag_battle_response_expired\":2}", false)]
    [InlineData("{\"$lostflag_battle_response_expired\":\"1\"}", false)]
    [InlineData("{\"$lostflag_battle_response_expired\":1,\"reward\":{}}", false)]
    [InlineData("{\"$lostflag_battle_response_expired\":1,\"$lostflag_battle_response_expired\":1}", false)]
    [InlineData("[]", false)]
    [InlineData("invalid-json", false)]
    [InlineData("{\"$lostflag_ordinary_skip_response\":1}", false)]
    public void RecognizesOnlyTheReservedSupportedTombstone(string? response, bool expected)
    {
        Assert.Equal(expected, BattleResponseRetentionPolicy.IsExpiredResponse(response));
    }

    [Fact]
    public void IgnoresLargeLegacyResponses()
    {
        Assert.False(BattleResponseRetentionPolicy.IsExpiredResponse(new string(' ', 300)));
        Assert.True(BattleResponseRetentionPolicy.IsExpiredResponse(BattleResponseRetentionPolicy.ExpiredResponse));
    }
}
