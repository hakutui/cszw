using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class LaunchEventMissionCatalogTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void WeeklyWindowOpensEveryMissionBeforeExpiryAndRetainsMonthlyOffsets(int group)
    {
        var start = new DateTimeOffset(2026, 10, 1, 15, 52, 43, TimeSpan.Zero);
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), group,
            start, start.AddDays(7), start, null, null);
        var profile = EventActivityProfileCatalog.Default.GetRequired(group);
        var monthly = deployment with { EndsAtUtc = start.AddSeconds(profile.SourceDurationSeconds) };
        foreach (var mission in LaunchEventMissionCatalog.Load().Missions.Where(m => m.EventGroupId == group))
        {
            var offset = profile.ScaleDelay(deployment, TimeSpan.FromSeconds(mission.StartsAfterSeconds));
            Assert.True(offset < TimeSpan.FromDays(7));
            Assert.True(LaunchEventMissionCatalog.IsAvailable(mission, deployment, start + offset));
            Assert.False(LaunchEventMissionCatalog.IsAvailable(mission, deployment, deployment.EndsAtUtc));
            Assert.Equal(TimeSpan.FromSeconds(mission.StartsAfterSeconds),
                profile.ScaleDelay(monthly, TimeSpan.FromSeconds(mission.StartsAfterSeconds)));
        }
        var bonuses = LaunchEventLoginBonusCatalog.Load().Bonuses.Where(b => b.EventGroupId == group).ToArray();
        Assert.Contains(bonuses, b => b.Id == group * 1000 + 1);
        foreach (var bonus in bonuses.Where(b => !b.Loop))
            Assert.True(bonus.StartsAfterFor(deployment) + TimeSpan.FromDays(bonus.Rewards.Count) <= TimeSpan.FromDays(7));
    }

    [Fact]
    public void MasterCatalogRetainsTheClosedLaunchMissionScopeAndConcreteRewardPaths()
    {
        var catalog = LaunchEventMissionCatalog.Load();

        Assert.Equal("lostflag-launch-event-missions-master57201/v1", LaunchEventMissionCatalog.Revision);
        Assert.Equal("lostflag-mission-launch-events/v5", LaunchEventMissionCatalog.ReleaseRevision);
        Assert.Equal(2186, catalog.Missions.Count);
        Assert.Equal(
            [(1, 27), (2, 43), (3, 33), (4, 47), (5, 35),
             (7, 25), (8, 35), (9, 57), (11, 50), (13, 19), (14, 57),
             (15, 34), (17, 49), (19, 43), (21, 47), (23, 44), (25, 47),
             (27, 44), (29, 81), (31, 56), (33, 56), (35, 53), (37, 49),
             (39, 53), (41, 49), (43, 50), (45, 57), (47, 62), (49, 62),
             (51, 34), (53, 34), (55, 34), (57, 34), (59, 35), (61, 35),
             (63, 35), (65, 35), (69, 35), (71, 37), (72, 35), (75, 35),
             (77, 31), (78, 35), (80, 36), (81, 35), (83, 32), (84, 36),
             (85, 37), (87, 31), (88, 34), (91, 31), (92, 37), (93, 29)],
            catalog.Missions
                .GroupBy(mission => mission.EventGroupId)
                .OrderBy(group => group.Key)
                .Select(group => (group.Key, group.Count())));

        Assert.Equal(catalog.Missions.Count, catalog.Missions.Select(mission => mission.MissionId).Distinct().Count());
        Assert.All(catalog.Missions, mission =>
        {
            Assert.Contains(mission.ConditionType, new[] { 1, 203, 204, 301, 302, 311, 601, 1012 });
            Assert.True(mission.ConditionTarget > 0);
            Assert.Contains(mission.ResetType, new[] { 0, 1 });
            Assert.True(mission.StartsAfterSeconds >= 0);
            Assert.True(mission.EndsAfterSeconds >= mission.StartsAfterSeconds);
            Assert.NotEmpty(mission.Rewards);
            Assert.All(mission.Rewards, reward =>
            {
                Assert.Contains(reward.AnyType, new[] { 1002, 1030, 1101, 2201, 2202, 2501, 2601, 4204 });
                Assert.True(reward.Amount > 0);
            });
            if (mission.PrerequisiteMissionId is int prerequisite)
            {
                Assert.True(catalog.TryGet(prerequisite, out _));
            }

            if (mission.ConditionType == 302)
            {
                Assert.NotEmpty(mission.ConditionStageIds);
            }
        });

        foreach (var condition in new[] { 1, 203, 204, 301, 302, 311, 601, 1012 })
        {
            Assert.Contains(catalog.Missions, mission => mission.ConditionType == condition);
        }

        var stageMission = Assert.Single(catalog.Missions, mission =>
            mission.MissionId == 500110101 &&
            mission.ConditionType == 301 &&
            mission.ConditionId == 5001107 &&
            mission.ConditionTarget == 1 &&
            mission.PrerequisiteMissionId is null);
        Assert.Contains(stageMission.Rewards, reward => reward is { AnyType: 1002, Amount: 300 });

        var pointAward = Assert.Single(catalog.Missions, mission =>
            mission.MissionId == 500110104 &&
            mission.ConditionType == 301 &&
            mission.ConditionTarget == 3 &&
            mission.PrerequisiteMissionId is null);
        Assert.Contains(pointAward.Rewards, reward => reward is { AnyType: 1030, AnyId: 1, Amount: 200 });

        var pointThreshold = Assert.Single(catalog.Missions, mission =>
            mission.MissionId == 500110112 &&
            mission.ConditionType == 1012 &&
            mission.ConditionTarget == 100 &&
            mission.PrerequisiteMissionId is null);
        Assert.True(pointAward.Rewards.Single(reward => reward.AnyType == 1030).Amount >= pointThreshold.ConditionTarget);

        var dailyExpedition = Assert.Single(catalog.Missions, mission =>
            mission.MissionId == 500110301 &&
            mission.ConditionType == 302 &&
            mission.ResetType == 1);
        Assert.Equal([5001113, 5001114, 5001115], dailyExpedition.ConditionStageIds);
        Assert.Contains(dailyExpedition.Rewards, reward => reward is { AnyType: 2202, AnyId: 13000003, Amount: 1 });

        var fifthGroupEpisodes = catalog.Missions
            .Where(mission => mission.EventGroupId == 5 && mission.Rewards.Any(reward => reward.AnyType == 4204))
            .OrderBy(mission => mission.MissionId)
            .ToArray();
        Assert.Equal([500510306, 500510307, 500510308], fifthGroupEpisodes.Select(mission => mission.MissionId));
        Assert.Equal([30050021, 30050023, 30050025], fifthGroupEpisodes.Select(mission => mission.UnlocksEpisodeId));
        Assert.Contains(fifthGroupEpisodes[0].Rewards, reward => reward is { AnyType: 1002, AnyId: 0, Amount: 1000 });
        Assert.All(fifthGroupEpisodes, mission => Assert.Contains(
            mission.Rewards,
            reward => reward is { AnyType: 4204, AnyId: 0, Amount: 1 }));
    }

    [Fact]
    public void TokyoFiveAmDefinesDailyMissionClaimScope()
    {
        var beforeReset = new DateTimeOffset(2026, 1, 2, 4, 59, 59, TimeSpan.FromHours(9));
        var atReset = new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.FromHours(9));
        var catalog = LaunchEventMissionCatalog.Load();
        var daily = Assert.Single(catalog.Missions, mission => mission.MissionId == 500110301);
        var permanent = Assert.Single(catalog.Missions, mission => mission.MissionId == 500110101);

        Assert.Equal(new DateOnly(2026, 1, 1), LaunchEventMissionCatalog.BusinessDate(beforeReset));
        Assert.Equal(new DateOnly(2026, 1, 2), LaunchEventMissionCatalog.BusinessDate(atReset));
        Assert.Equal(
            new DateTimeOffset(2026, 1, 1, 5, 0, 0, TimeSpan.FromHours(9)),
            LaunchEventMissionCatalog.BusinessDayStart(beforeReset));
        Assert.Equal(
            new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.FromHours(9)),
            LaunchEventMissionCatalog.BusinessDayStart(atReset));

        Assert.Equal(new DateOnly(2026, 1, 1), LaunchEventMissionCatalog.ClaimDate(daily, beforeReset));
        Assert.Equal(new DateOnly(2026, 1, 2), LaunchEventMissionCatalog.ClaimDate(daily, atReset));
        Assert.Equal(new DateOnly(1970, 1, 1), LaunchEventMissionCatalog.ClaimDate(permanent, beforeReset));
        Assert.Equal(new DateOnly(1970, 1, 1), LaunchEventMissionCatalog.ClaimDate(permanent, atReset));
    }

    [Fact]
    public void LostCountryRerunUsesSwordSlaveMissionAndPointFamily()
    {
        var start = new DateTimeOffset(2020, 6, 16, 11, 0, 0, TimeSpan.Zero);
        var deployment = new EventReleaseDeployment(
            Guid.NewGuid(), Guid.NewGuid(), 8, start, start.AddDays(14), start, null, null);
        var catalog = LaunchEventMissionCatalog.Load();
        var missions = catalog.Missions.Where(mission => mission.EventGroupId == 8).ToArray();

        Assert.Equal(7, LaunchEventMissionCatalog.ResolveMissionFamily(8));
        Assert.Equal(35, missions.Length);
        Assert.Contains(missions, mission => LaunchEventMissionCatalog.IsAvailable(mission, deployment, start));
        Assert.Contains(missions, mission => mission.ConditionStageIds.Contains(5007207));
        var hardClear = Assert.Single(missions, mission => mission.MissionId == 500720102);
        Assert.Equal(301, hardClear.ConditionType);
        Assert.Equal(new[] { 5007212 }, hardClear.ConditionStageIds);
        // The first half's VH daily mission cannot be revived during the last
        // business day of the second half, despite sharing the point family.
        var firstDaily = Assert.Single(catalog.Missions, mission => mission.MissionId == 500710301);
        Assert.False(LaunchEventMissionCatalog.IsAvailable(firstDaily, deployment, start.AddDays(12)));
        var secondDaily = Assert.Single(catalog.Missions, mission => mission.MissionId == 500720301);
        Assert.True(LaunchEventMissionCatalog.IsAvailable(secondDaily, deployment, start));
    }

    [Fact]
    public void BusinessDateUsesTheSharedCalendarAroundTheResetBoundary()
    {
        var instants = new[]
        {
            new DateTimeOffset(2026, 1, 2, 4, 59, 59, TimeSpan.FromHours(9)),
            new DateTimeOffset(2026, 1, 2, 5, 0, 0, TimeSpan.FromHours(9)),
            new DateTimeOffset(2026, 1, 2, 16, 59, 59, TimeSpan.FromHours(9)),
            new DateTimeOffset(2026, 1, 2, 17, 0, 0, TimeSpan.FromHours(9))
        };

        Assert.All(instants, instant => Assert.Equal(
            GameBusinessCalendar.GetBusinessDate(instant),
            LaunchEventMissionCatalog.BusinessDate(instant)));
    }
}
