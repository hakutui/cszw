using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class RuinExplorationClockTests
{
    [Theory]
    [InlineData(10000, 0)] [InlineData(10101, 10101101)] [InlineData(10201, 101)] [InlineData(2602, 21000002)]
    public void RuinAssetsUseTypedBalancesAndPreserveUnrelatedAssets(int type, long id)
    {
        var initial = new PlayerAssetBalances(30, 40, 50, [new PlayerAssetItemBalance(30000006, 2)]);
        var owned = PlayerAssetPolicy.ApplyMutations(initial, [new(type, id, 3)]);
        var remaining = PlayerAssetPolicy.ApplyMutations(owned, [new(type, id, -1)]);
        Assert.Equal(2, Assert.Single(remaining.RuinAssets).Amount);
        Assert.Equal(initial.Items, remaining.Items);
        Assert.Equal(initial.FreeCoin, remaining.FreeCoin);
        Assert.Throws<InvalidOperationException>(() => PlayerAssetPolicy.ApplyMutations(remaining, [new(type, id, -3)]));
        Assert.Throws<InvalidOperationException>(() => PlayerAssetPolicy.ApplyMutations(remaining, [new(type, id, int.MaxValue)]));
    }

    [Fact]
    public void ScheduleUsesExclusiveStartInclusiveEndAndMasterCap()
    {
        var start = DateTimeOffset.Parse("2026-09-06T04:59:59+09:00");
        Assert.Equal(0, RuinExplorationClock.Stacks(start, start, 6));
        Assert.Equal(1, RuinExplorationClock.Stacks(start, start.AddSeconds(1), 6));
        Assert.Equal(0, RuinExplorationClock.Stacks(start.AddSeconds(1), start.AddHours(12), 6));
        Assert.Equal(2, RuinExplorationClock.Stacks(start, start.AddHours(12).AddSeconds(1), 6));
        Assert.Equal(6, RuinExplorationClock.Stacks(start, start.AddYears(2), 6));
        Assert.Equal(0, RuinExplorationClock.Stacks(start, start.AddDays(-1), 6));
        Assert.Equal(2, RuinExplorationClock.Stacks(start.ToUniversalTime(), start.AddDays(1).ToUniversalTime(), 6));
    }

    [Fact]
    public void OffsetlessNativeHeaderAndRunningTimesUseTheSameWallClock()
    {
        var legacyProfile = DateTimeOffset.Parse("2030-05-06T03:00:00+00:00");
        var japanProfile = DateTimeOffset.Parse("2030-05-06T03:00:00+09:00");
        Assert.Equal(RuinExplorationClock.FromProtocol(japanProfile), RuinExplorationClock.FromProtocol(legacyProfile));
        Assert.StartsWith("2030-05-06 03:00:00", RuinExplorationClock.Format(RuinExplorationClock.FromProtocol(legacyProfile)));
        // 03:00 -> 05:00 Japan time crosses the JST 05:00 daily reset boundary exactly once.
        Assert.Equal(1, RuinExplorationClock.Stacks(RuinExplorationClock.FromProtocol(legacyProfile),
            RuinExplorationClock.FromProtocol(legacyProfile.AddHours(2)), 6));
    }

    [Fact]
    public void NativeClientGetsTwoOffsetsAndTokyoReset()
    {
        var settings = RuinExplorationClock.GameSettings();
        Assert.Equal("daily_reset_time", settings[0]!["key_category"]!.GetValue<string>());
        Assert.Equal("18000", settings[0]!["value"]!.GetValue<string>());
        Assert.Equal("0", settings[1]!["key_id"]!.GetValue<string>());
        Assert.Equal("0", settings[1]!["value"]!.GetValue<string>());
        Assert.Equal("1", settings[2]!["key_id"]!.GetValue<string>());
        Assert.Equal("43200", settings[2]!["value"]!.GetValue<string>());
    }
}
