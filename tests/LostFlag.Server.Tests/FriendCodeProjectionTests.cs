using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FriendCodeProjectionTests
{
    [Theory]
    [InlineData("L1183", "L0000000001183")]
    [InlineData("L1", "L0000000000001")]
    [InlineData("L999999999999", "L0999999999999")]
    [InlineData("L1000000000000", "L1000000000000")]
    public void GeneratedAliasesRoundTripThroughNativeLengthCodes(string alias, string expected)
    {
        var code = FriendCodeProjection.FromAlias(alias);

        Assert.Equal(expected, code);
        Assert.Equal(14, code.Length);
        Assert.Matches("^[0-9A-Za-z]{14}$", code);
        Assert.Equal(alias, FriendCodeProjection.ToLegacyAlias(code));
        Assert.Equal(alias, FriendCodeProjection.ToLegacyAlias(alias));
        Assert.Equal(code, FriendCodeProjection.FromAlias(code));
    }

    [Theory]
    [InlineData("ABCD1234567890")]
    [InlineData("L0000000000000")]
    [InlineData("L00000000a1183")]
    [InlineData("L000000001183")]
    [InlineData("L00000000001183")]
    [InlineData("L01183")]
    [InlineData("L0")]
    [InlineData("l1183")]
    [InlineData("L1183 ")]
    [InlineData("L10000000000000")]
    [InlineData("")]
    public void OtherAliasesAndInvalidPaddedInputsArePreserved(string value)
    {
        Assert.Equal(value, FriendCodeProjection.FromAlias(value));
        Assert.Equal(value, FriendCodeProjection.ToLegacyAlias(value));
    }
}
