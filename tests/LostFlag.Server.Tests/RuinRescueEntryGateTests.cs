using System.Text.Json.Nodes;
using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinRescueEntryGateTests
{
    [Theory]
    [InlineData(true, true, true, true, true)]
    [InlineData(false, true, true, true, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, true, false)]
    [InlineData(true, true, true, false, false)]
    public void NativeCategoryThreeOpensOnlyForPublishedRuinRescue(
        bool rescue, bool ruin, bool enabled, bool store, bool expected)
    {
        var start = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1),
            EnableRescue = rescue, EnableRuin = ruin, EnableRescueRuin = enabled
        };
        var settings = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, start, store);
        Assert.Equal(expected, settings.Any(IsNativeRuinGate));
        if (expected)
        {
            var row = Assert.Single(settings, IsNativeRuinGate)!;
            Assert.Equal("9811", row["id"]!.GetValue<string>());
            Assert.Equal("1", row["value"]!.GetValue<string>());
        }
        Assert.Equal(rescue, settings.Any(row => IsCategory(row, "0")));
        Assert.Equal(settings.Count, settings.Select(row => row!["id"]!.GetValue<string>()).Distinct().Count());
        Assert.Equal(settings.Count, settings.Select(row => (row!["key_category"]!.GetValue<string>(),
            row["key_id"]!.GetValue<string>())).Distinct().Count());
        Assert.DoesNotContain(settings, row => IsCategory(row, "1") || IsCategory(row, "2"));
        Assert.DoesNotContain(FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(
            options, start.AddSeconds(-1), store), IsNativeRuinGate);
        Assert.DoesNotContain(FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(
            options, start.AddMonths(1), store), IsNativeRuinGate);
    }

    [Fact]
    public void PermanentPublicationRetainsRuinCategoryAfterMonthlyWindow()
    {
        var start = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1),
            EnableRescue = true, EnableRuin = true, EnableRescueRuin = true,
            EnablePermanentRescue = true, EnablePermanentRuin = true
        };
        var settings = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(
            options, start.AddYears(10), true);
        Assert.Single(settings, IsNativeRuinGate);
        Assert.Single(settings, row => IsCategory(row, "0"));
    }

    private static bool IsNativeRuinGate(JsonNode? row) => IsCategory(row, "3");
    private static bool IsCategory(JsonNode? row, string keyId) =>
        row?["key_category"]?.GetValue<string>() == "rescue_category_start_date" &&
        row["key_id"]?.GetValue<string>() == keyId;
}
