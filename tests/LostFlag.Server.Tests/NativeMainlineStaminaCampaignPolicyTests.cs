using System.Globalization;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeMainlineStaminaCampaignPolicyTests
{
    [Theory]
    [InlineData("2020-02-26T13:59:59+09:00", 20)]
    [InlineData("2020-02-26T14:00:00+09:00", 10)]
    [InlineData("2020-02-27T00:49:37+09:00", 10)]
    [InlineData("2020-03-03T13:59:59+09:00", 10)]
    [InlineData("2020-03-03T14:00:00+09:00", 20)]
    [InlineData("2020-02-26T05:00:00Z", 10)]
    [InlineData("2026-10-14T00:00:00+09:00", 20)]
    public void NativeCampaignNineUsesTheHeaderClockAndInclusiveWindow(string time, int expected)
    {
        Assert.Equal(expected, NativeMainlineStaminaCampaignPolicy.Apply(
            20, DateTimeOffset.Parse(time, CultureInfo.InvariantCulture)));
    }

    [Fact]
    public void NativeCampaignTruncatesOddCostsAndPreservesZeroCost()
    {
        var time = new DateTimeOffset(2020, 2, 27, 0, 0, 0, TimeSpan.FromHours(9));
        Assert.Equal(3, NativeMainlineStaminaCampaignPolicy.Apply(7, time));
        Assert.Equal(0, NativeMainlineStaminaCampaignPolicy.Apply(0, time));
        Assert.Equal(20, NativeMainlineStaminaCampaignPolicy.Apply(20, null));
    }
}
