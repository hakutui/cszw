using LostFlag.Server.Configuration;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenaryDailyBorrowLimitTests
{
    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void TwoHourBoundaryUsesElapsedTimeAndPreservesEachModeHistory(int seconds, bool locked)
    {
        var used = new DateTimeOffset(2026, 10, 30, 4, 59, 59, TimeSpan.FromHours(9));
        var now = used.AddHours(2).AddSeconds(seconds);
        var clientNow = new DateTimeOffset(2020, 1, 1, 6, 0, 0, TimeSpan.FromHours(9));
        var use = new MercenaryUseCount(2, 1, 10, 6)
        { LastRaidAt = used, LastRuinAt = used, LastExpeditionAt = used };
        var response = MercenaryRewardPolicy.ProjectUse(1, use, now, clientNow);
        foreach (var field in new[] { "last_use_time_raid", "last_use_time_ruin", "last_use_time_expedition" })
            Assert.Equal(locked ? "2020-01-01 06:00:00" : "", response[field]!.ToString());
        Assert.Equal(used, use.LastRaidAt);
        Assert.Equal(used, use.LastRuinAt);
        Assert.Equal(used, use.LastExpeditionAt);
        Assert.Equal("6", response["use_count"]!.ToString());
    }

    [Fact]
    public void CrossingDailyResetDoesNotReleaseCooldownAndModesExpireIndependently()
    {
        var used = new DateTimeOffset(2026, 10, 30, 4, 59, 59, TimeSpan.FromHours(9));
        var now = used.AddSeconds(1);
        var use = new MercenaryUseCount(2, 1, 10, 6)
        { LastRaidAt = used, LastRuinAt = now.AddHours(-2) };
        var result = MercenaryRewardPolicy.ProjectUse(1, use, now, now);
        Assert.Equal("2026-10-30 05:00:00", result["last_use_time_raid"]!.ToString());
        Assert.Equal("", result["last_use_time_ruin"]!.ToString());
        Assert.Equal("", result["last_use_time_expedition"]!.ToString());
    }

    [Fact]
    public void LegacyGameplayClocksUseTheirOwnElapsedTimeButProjectHeaderClock()
    {
        var realNow = DateTimeOffset.Parse("2026-10-30T12:00:00Z");
        var raidNow = DateTimeOffset.Parse("2020-02-02T12:00:00Z");
        var ruinNow = DateTimeOffset.Parse("2020-02-02T03:00:00Z");
        var clientNow = ruinNow;
        var use = new MercenaryUseCount(2, 1, 10, 6)
        { LastRaidAt = raidNow.AddHours(-1), LastRuinAt = ruinNow.AddHours(-2), LastExpeditionAt = realNow.AddHours(-1) };
        var result = MercenaryRewardPolicy.ProjectUse(1, use, realNow, clientNow, true, raidNow, ruinNow);
        Assert.Equal("2020-02-02 12:00:00", result["last_use_time_raid"]!.ToString());
        Assert.Equal("", result["last_use_time_ruin"]!.ToString());
        Assert.Equal("2020-02-02 12:00:00", result["last_use_time_expedition"]!.ToString());
    }

    [Fact]
    public void SwitchDefaultsToExistingLimitAndOnlySuppressesClientCooldownDates()
    {
        Assert.True(new MercenaryOptions().EnableDailyBorrowLimit);
        var time = new DateTimeOffset(2026, 10, 13, 1, 0, 0, TimeSpan.Zero);
        var use = new MercenaryUseCount(1183, 1, 7, 12)
        {
            LastRaidAt = time, LastRuinAt = time, LastExpeditionAt = time
        };

        var enabled = MercenaryRewardPolicy.ProjectUse(1, use, time, time);
        var disabled = MercenaryRewardPolicy.ProjectUse(1, use, time, time, enableDailyBorrowLimit: false);
        foreach (var field in new[] { "last_use_time_raid", "last_use_time_ruin", "last_use_time_expedition" })
        {
            Assert.NotEmpty(enabled[field]!.GetValue<string>());
            Assert.Equal("", disabled[field]!.GetValue<string>());
        }
        Assert.Equal("12", disabled["use_count"]!.GetValue<string>());
        Assert.Equal("1183", disabled["owner_user_id"]!.GetValue<string>());
        Assert.Equal(time, use.LastRaidAt);
        Assert.Equal(time, use.LastRuinAt);
        Assert.Equal(time, use.LastExpeditionAt);
    }
}
