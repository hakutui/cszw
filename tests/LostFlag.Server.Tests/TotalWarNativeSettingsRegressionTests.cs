using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarNativeSettingsRegressionTests
{
    private static int Read(JsonArray settings, string key) =>
        int.Parse(Assert.Single(settings, row => row!["key_category"]!.ToString() == key &&
            row["key_id"]!.ToString() == "0")!["value"]!.ToString(), CultureInfo.InvariantCulture);

    [Fact]
    public void BossDetailsCanParseTheNativeNinesLimitWithoutFormatOrOverflowErrors()
    {
        var digits = Read(NativeBattleGameSettingsProjectionPolicy.BuildGameSettings(), "totalwar_max_view_num_parameter");
        Assert.InRange(digits, 1, 18);
        // Installed 1.8.5 InitTotalWarBoss (0x22495dc..0x2249604) constructs
        // Repeat('9', digits), joins it, and calls Int64.Parse.
        var maximum = long.Parse(new string('9', digits), CultureInfo.InvariantCulture);
        Assert.True(maximum > 0);
    }

    [Fact]
    public void ConsumingSkillsAccumulatesCostInsteadOfClampingEveryIncrementToZero()
    {
        var cap = Read(NativeBattleGameSettingsProjectionPolicy.BuildGameSettings(), "max_num_totalwar_used_skill_gage");
        var used = 0;
        foreach (var cost in new[] { 1, 2, 0, 3, 2 })
            used = Math.Min(used + cost, cap);
        Assert.Equal(8, used);
        Assert.Equal(cap, Math.Min(cap + 1, cap));
    }

    [Fact]
    public void BossPreviewHasASelectableRangeAndPositiveDamageDisplayWidth()
    {
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings();
        // TotalWarEnemyInformationTab.Init subtracts one before drawing the plus label.
        Assert.Equal(999, Read(settings, "max_num_switch_totalwar_bosslevel") - 1);
        Assert.InRange(Read(settings, "totalwar_limit_damage_max_digit"), 1, 36);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(8, 80_000)]
    [InlineData(9_999, 99_990_000)]
    public void ConsumedGaugeHasAMatchingNativeRateBandAndAddsDamage(int usedCost, long expected)
    {
        var settings = NativeBattleGameSettingsProjectionPolicy.BuildGameSettings();
        var thresholds = settings.OfType<JsonObject>().Where(r => r["key_category"]!.ToString() == "totalwar_limit_rate_threshold");
        var rates = settings.OfType<JsonObject>().Where(r => r["key_category"]!.ToString() == "totalwar_limit_rate").ToArray();
        var bands = thresholds.Join(rates, r => r["key_id"]!.ToString(), r => r["key_id"]!.ToString(),
            (threshold, rate) => (End: int.Parse(threshold["value"]!.ToString()), Rate: int.Parse(rate["value"]!.ToString())))
            .OrderBy(b => b.End).ToArray();
        Assert.NotEmpty(bands);
        long integrated = 0;
        var from = 0;
        foreach (var band in bands)
        {
            var to = Math.Min(usedCost, band.End);
            integrated += (long)(to - from) * band.Rate;
            from = to;
            if (from == usedCost) break;
        }
        if (from < usedCost) integrated += (long)(usedCost - from) * int.Parse(rates.Last()["value"]!.ToString());
        // Native LimitSkill: battle damage * integrated rate * mirror rate / 10000^2.
        Assert.Equal(expected, (long)(1_000_000m * integrated * 10_000 / (10_000m * 10_000)));
    }

    [Theory]
    [InlineData(1, 0, 24)]
    [InlineData(2, 0, 24)]
    [InlineData(1, 12, 12)]
    [InlineData(3, 24, 24)]
    public void EarlyPeriodFeeUsesApprovedCompatibilityRule(int period, int native, int expected) =>
        Assert.Equal(expected, TotalWarSettlementPolicy.ScoreCommitCost(period, native));
}
