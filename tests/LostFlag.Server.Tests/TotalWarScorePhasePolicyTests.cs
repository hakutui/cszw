using System.Numerics;
using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarScorePhasePolicyTests
{
    [Theory]
    [InlineData(1, "20000000000000000", "40000000000000000")]
    [InlineData(2, "20000000000000000", "40000000000000000")]
    [InlineData(3, "50000000000000000", "100000000000000000")]
    [InlineData(4, "50000000000000000", "100000000000000000")]
    [InlineData(5, "50000000000000000", "100000000000000000")]
    public void PeriodTargetsKeepCurrentPeriodAndRaiseEveryFuturePeriod(int id, string second, string third)
    {
        var options = new GameplayPublicationOptions { EnforceWindow = true, TotalWarId = 5 };
        var phase2 = BigInteger.Parse(second);
        var phase3 = BigInteger.Parse(third);
        Assert.Equal(phase2, options.TotalWarPhaseScore(2, id));
        Assert.Equal(phase3, options.TotalWarPhaseScore(3, id));
        Assert.Equal(1, options.TotalWarScorePhase(phase2 - 1, 1, id));
        Assert.Equal(2, options.TotalWarScorePhase(phase2, 1, id));
        Assert.Equal(2, options.TotalWarScorePhase(phase3 - 1, 1, id));
        Assert.Equal(3, options.TotalWarScorePhase(phase3, 1, id));
        Assert.Equal(3, options.TotalWarScorePhase(BigInteger.Zero, 3, id));
        Assert.Equal(BigInteger.Parse("50000000000000000"), options.TotalWarPhaseScore(2));
    }

    [Theory]
    [InlineData("0", "10")]
    [InlineData("10", "10")]
    [InlineData("10", "9")]
    [InlineData("abc", "20")]
    [InlineData("10", "1000000000000000000000000000000000000")]
    public void InvalidFutureTargetsFailValidation(string second, string third) =>
        Assert.False(new GameplayPublicationOptions { EnforceWindow = true,
            TotalWarFuturePhase2Score = second, TotalWarFuturePhase3Score = third }.HasValidTotalWarPhaseScores());

    [Theory]
    [InlineData("19999999999999999", 1)]
    [InlineData("20000000000000000", 2)]
    [InlineData("39999999999999999", 2)]
    [InlineData("40000000000000000", 3)]
    public void ApprovedThresholdsUseExactLargeIntegers(string value, int phase)
    {
        var options = new GameplayPublicationOptions { EnforceWindow = true };
        Assert.True(options.HasValidTotalWarPhaseScores());
        Assert.Equal(phase, options.TotalWarScorePhase(BigInteger.Parse(value), 1));
        Assert.Equal(3, options.TotalWarScorePhase(BigInteger.Parse(value), 3));
    }

    [Theory]
    [InlineData("0", "10")]
    [InlineData("10", "10")]
    [InlineData("10", "9")]
    [InlineData("abc", "20")]
    [InlineData("10", "1000000000000000000000000000000000000")]
    public void InvalidPhaseTargetsFailValidation(string second, string third) =>
        Assert.False(new GameplayPublicationOptions { EnforceWindow = true,
            TotalWarPhase2Score = second, TotalWarPhase3Score = third }.HasValidTotalWarPhaseScores());
}
