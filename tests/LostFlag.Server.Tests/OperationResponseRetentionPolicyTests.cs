using LostFlag.Server.Storage;
using Xunit;
using LostFlag.Server.Protocol;

namespace LostFlag.Server.Tests;

public sealed class OperationResponseRetentionPolicyTests
{
    [Theory]
    [InlineData("{\"$lostflag_operation_response_expired\":1}", true)]
    [InlineData("{ \"$lostflag_operation_response_expired\" : 1 }", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("{}", false)]
    [InlineData("{\"reward\":{}}", false)]
    [InlineData("{\"$lostflag_operation_response_expired\":2}", false)]
    [InlineData("{\"$lostflag_operation_response_expired\":\"1\"}", false)]
    [InlineData("{\"$lostflag_operation_response_expired\":1,\"reward\":{}}", false)]
    [InlineData("{\"$lostflag_operation_response_expired\":1,\"$lostflag_operation_response_expired\":1}", false)]
    [InlineData("[]", false)]
    [InlineData("invalid-json", false)]
    [InlineData("{\"$lostflag_ordinary_skip_response\":1}", false)]
    public void RecognizesOnlyTheReservedSupportedTombstone(string? response, bool expected)
    {
        Assert.Equal(expected, OperationResponseRetentionPolicy.IsExpiredResponse(response));
    }

    [Fact]
    public void IgnoresLargeLegacyResponses()
    {
        Assert.False(OperationResponseRetentionPolicy.IsExpiredResponse(new string(' ', 300)));
        Assert.True(OperationResponseRetentionPolicy.IsExpiredResponse(OperationResponseRetentionPolicy.ExpiredResponse));
    }
    [Fact]
    public void ExpiredBodyRejectsReplayWithoutReturningAPlaceholderToTheClient()
    {
        var error = Assert.Throws<ProtocolException>(() =>
            OperationResponseRetentionPolicy.RequireAvailable(OperationResponseRetentionPolicy.ExpiredResponse));
        Assert.Equal("operation_conflict", error.Code);
        Assert.Equal("{\"reward\":{}}", OperationResponseRetentionPolicy.RequireAvailable("{\"reward\":{}}"));
        Assert.Null(OperationResponseRetentionPolicy.RequireAvailable(null));
    }
}
