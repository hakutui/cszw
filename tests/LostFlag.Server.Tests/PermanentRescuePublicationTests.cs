using LostFlag.Server.Configuration;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class PermanentRescuePublicationTests
{
    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(120)]
    public void OptedInRescuePublishesGameplayAndBothNativeGatesIndependentlyOfMonthlyWindow(int monthsAfterEnd)
    {
        var start = new DateTimeOffset(2026, 10, 5, 16, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = start, EndsAtUtc = start.AddMonths(1),
            EnableRescue = true, EnablePermanentRescue = true
        };
        var now = options.EndsAtUtc.AddMonths(monthsAfterEnd);
        Assert.True(options.HasOneMonthWindow());
        Assert.True(options.IsPublished(GameplayMode.Rescue, now));
        Assert.True(options.AllowsRequest(GameplayMode.Rescue, now));
        var settings = FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, now);
        foreach (var gate in new[] { "rescue_start_date", "rescue_category_start_date" })
            Assert.Single(settings, row => row!["key_category"]!.ToString() == gate);
        foreach (var mode in new[] { GameplayMode.Ruin, GameplayMode.Raid, GameplayMode.TotalWar, GameplayMode.Conquest })
            Assert.False(options.IsPublished(mode, now));
        options.EnableRescue = false;
        Assert.False(options.IsPublished(GameplayMode.Rescue, now));
        Assert.False(options.AllowsRequest(GameplayMode.Rescue, now));
        Assert.DoesNotContain(FeatureStartDateGameSettingsProjectionPolicy.BuildGameSettings(options, now),
            row => row!["key_category"]!.ToString() is "rescue_start_date" or "rescue_category_start_date");
    }

    [Fact]
    public void AbsentOptInRetainsExpiryAndDoesNotChangeLegacyUnconfiguredBehavior()
    {
        var end = new DateTimeOffset(2026, 11, 5, 16, 0, 0, TimeSpan.Zero);
        var options = new GameplayPublicationOptions
        {
            EnforceWindow = true, StartsAtUtc = end.AddMonths(-1), EndsAtUtc = end, EnableRescue = true
        };
        Assert.True(options.IsPublished(GameplayMode.Rescue, end.AddTicks(-1)));
        Assert.False(options.IsPublished(GameplayMode.Rescue, end));
        options.EnablePermanentRescue = true;
        Assert.True(options.IsPublished(GameplayMode.Rescue, end.AddYears(10)));
        options.EnforceWindow = false;
        Assert.False(options.IsPublished(GameplayMode.Rescue, end));
        Assert.True(options.AllowsRequest(GameplayMode.Rescue, end));
    }
}
