using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventLoginBonusCatalogTests
{
    [Fact]
    public void EventBonusesKeepOriginalMasterIdentityLoopFlagsAndTicketIds()
    {
        var bonuses = LaunchEventLoginBonusCatalog.Load().Bonuses;
        Assert.Equal("lostflag-launch-event-login-bonuses/v1", LaunchEventLoginBonusCatalog.Revision);
        Assert.Equal(102, bonuses.Count);
        Assert.Equal(new[] { 1001, 2001, 3001, 4001, 5001, 5004 },
            bonuses.Where(bonus => bonus.EventGroupId <= 5).Select(bonus => bonus.Id).Order());
        Assert.False(bonuses.Single(bonus => bonus.Id == 13001).Loop);
        Assert.True(bonuses.Single(bonus => bonus.Id == 15001).Loop);
        Assert.False(bonuses.Single(bonus => bonus.Id == 17001).Loop);
        Assert.Equal(1, bonuses.Single(bonus => bonus.Id == 17001).StepCount);
        Assert.Equal(new LaunchMissionReward(2201, 5000022, 1),
            bonuses.Single(bonus => bonus.Id == 15001).RewardDays[0].Single());
        Assert.Equal(new LaunchMissionReward(2201, 5000023, 1),
            bonuses.Single(bonus => bonus.Id == 17002).RewardDays[0].Single());
        Assert.DoesNotContain(bonuses, bonus => bonus.Id is 8001 or 9001 or 9002 or 9003 or 15005);
    }

    [Theory]
    [InlineData(7)]
    [InlineData(42)]
    [InlineData(60)]
    public void RetrospectiveBonusesKeep28DaysAndClosingRewardUsesOnlyTheExchangeWindow(int durationDays)
    {
        var bonuses = LaunchEventLoginBonusCatalog.Load().Bonuses;
        foreach (var id in new[] { 93001, 93002 })
        {
            var bonus = bonuses.Single(b => b.Id == id);
            Assert.False(bonus.Loop);
            Assert.Equal(28, bonus.StepCount);
            Assert.Equal(56, bonus.Rewards.Count);
        }
        var closing = bonuses.Single(b => b.Id == 93003);
        Assert.Equal(new[] { new LaunchMissionReward(2501, 31383, 1), new LaunchMissionReward(2501, 31384, 1) }, closing.RewardDays.Single());
        var start = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), 93,
            start, start.AddDays(durationDays), start, null, null);
        Assert.False(closing.IsAvailableAt(deployment, deployment.EndsAtUtc.AddTicks(-1)));
        Assert.True(closing.IsAvailableAt(deployment, deployment.EndsAtUtc));
        Assert.True(closing.IsAvailableAt(deployment, deployment.EndsAtUtc.AddDays(11).AddTicks(-1)));
        Assert.False(closing.IsAvailableAt(deployment, deployment.EndsAtUtc.AddDays(11)));
        Assert.False(closing.IsAvailableAt(deployment with { RetiredAtUtc = start.AddDays(20) }, deployment.EndsAtUtc));
        Assert.False(closing.IsAvailableAt(deployment with { EventGroupId = 91 }, deployment.EndsAtUtc));
    }

    [Fact]
    public void MasterAssortmentRetainsBothRewardsOnOneLoginDay()
    {
        var bonus = LaunchEventLoginBonusCatalog.Load().Bonuses.Single(bonus => bonus.Id == 65002);
        Assert.False(bonus.Loop);
        Assert.Equal(1, bonus.StepCount);
        Assert.Equal(new[] { new LaunchMissionReward(1002, 0, 1000),
                new LaunchMissionReward(2201, 24010107, 2) }, bonus.RewardDays.Single());
    }

    [Theory]
    [InlineData(604800)]
    [InlineData(1200000)]
    [InlineData(4800000)]
    public void RevivedFirstAndSecondHalfBonusesUseTheirOwnRootWindows(int durationSeconds)
    {
        var start = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
        var duration = TimeSpan.FromSeconds(durationSeconds);
        var firstDeployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), 7,
            start, start + duration, start, null, null);
        var secondDeployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), 8,
            start + duration, start + duration + duration, start, null, null);
        var bonuses = LaunchEventLoginBonusCatalog.Load().Bonuses;
        var first = bonuses.Single(bonus => bonus.Id == 7001);
        var second = bonuses.Single(bonus => bonus.Id == 7003);
        var once = bonuses.Single(bonus => bonus.Id == 7002);
        Assert.Equal(TimeSpan.Zero, first.StartsAfterFor(firstDeployment));
        Assert.Equal(TimeSpan.Zero, second.StartsAfterFor(secondDeployment));
        Assert.True(first.IsAvailableAt(firstDeployment, start));
        Assert.True(first.IsAvailableAt(firstDeployment, firstDeployment.EndsAtUtc.AddTicks(-1)));
        Assert.False(first.IsAvailableAt(firstDeployment, firstDeployment.EndsAtUtc));
        Assert.False(second.IsAvailableAt(firstDeployment, firstDeployment.EndsAtUtc.AddTicks(-1)));
        Assert.False(first.IsAvailableAt(secondDeployment, secondDeployment.StartsAtUtc));
        Assert.True(second.IsAvailableAt(secondDeployment, secondDeployment.StartsAtUtc));
        Assert.True(second.IsAvailableAt(secondDeployment, secondDeployment.EndsAtUtc.AddTicks(-1)));
        Assert.False(second.IsAvailableAt(secondDeployment, secondDeployment.EndsAtUtc));
        Assert.True(once.IsAvailableAt(firstDeployment, firstDeployment.StartsAtUtc));
        Assert.True(once.IsAvailableAt(secondDeployment, secondDeployment.StartsAtUtc));
    }
}
