using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class KoikoiSettlementRuleTests
{
    [Theory]
    [InlineData(0, 60, 0)]
    [InlineData(20, 40, 20)]
    [InlineData(30, 30, 30)]
    [InlineData(70, -10, 70)]
    [InlineData(90, -30, 90)]
    public void GrossUsesPostedPossessionWithoutAddingBonusAgain(long user, long rival, long gross)
    {
        var score = KoikoiSettlementRule.Resolve(user, rival);
        Assert.Equal(gross, score.RewardPoint);
        Assert.Equal(user > rival ? (int?)user : null, score.WinningPoint);
    }

    [Theory]
    [InlineData(-1, 61)]
    [InlineData(70, 20)]
    [InlineData(10000, -9940)]
    public void InvalidConservationOrPlayerDebtIsRejected(long user, long rival) =>
        Assert.Throws<ProtocolException>(() => KoikoiSettlementRule.Resolve(user, rival));

    [Theory]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 5)]
    [InlineData(3, false, 10)]
    [InlineData(1, true, 5)]
    [InlineData(2, true, 10)]
    [InlineData(3, true, 25)]
    public void DifficultyRatesAreDirectMultipliers(int difficulty, bool duelist, int expected) =>
        Assert.Equal(expected, KoikoiGameSettingsProjectionPolicy.GetPointRate(difficulty, duelist));
}
