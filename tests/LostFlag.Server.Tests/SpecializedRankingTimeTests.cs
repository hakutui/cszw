using System.Globalization;
using System.Reflection;
using LostFlag.Server.Application;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedRankingTimeTests
{
    [Theory]
    [InlineData("2026-11-08T11:20:45+00:00", "2026-11-08 19:20:45")]
    [InlineData("2026-11-07T18:26:00+00:00", "2026-11-08 02:26:00")]
    [InlineData("2026-12-31T16:00:00+00:00", "2027-01-01 00:00:00")]
    [InlineData("2026-11-08T19:20:45+08:00", "2026-11-08 19:20:45")]
    [InlineData("2026-11-08T20:20:45+09:00", "2026-11-08 19:20:45")]
    public void RaidAndTotalWarRankingDatesUseBeijingTime(string timestamp, string expected)
    {
        var value = DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture);
        Assert.Equal(expected, Format(value));
    }

    [Fact]
    public void EmptyRankingKeepsItsExistingEpochSentinel()
    {
        Assert.Equal("1970-01-01 00:00:00", Format(null));
    }

    private static string Format(DateTimeOffset? value) =>
        (string)typeof(SpecializedGameplayFlowService)
            .GetMethod("RankingTime", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object?[] { value })!;
}
