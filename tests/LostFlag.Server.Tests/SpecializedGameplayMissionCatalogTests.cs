using System.Globalization;
using System.Numerics;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Protocol;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SpecializedGameplayMissionCatalogTests
{
    private readonly SpecializedGameplayMissionCatalog catalog = SpecializedGameplayMissionCatalog.Load();

    [Fact]
    public void NativeCatalogHasOnlySupportedGameplayConditionsAndExpandedRewards()
    {
        Assert.Equal(1945, catalog.Missions.Count);
        Assert.Equal(391, catalog.Missions.Count(m => m.Mode == GameplayMode.Raid));
        Assert.Equal(391, catalog.Missions.Count(m => m.Mode == GameplayMode.TotalWar));
        Assert.Equal(1145, catalog.Missions.Count(m => m.Mode == GameplayMode.Ruin));
        Assert.Equal(18, catalog.Missions.Count(m => m.Mode == GameplayMode.Rescue));
        Assert.Equal(36, catalog.Missions.Count(m => m.Category == 3 && m.EventTotalWarId == 1));
        Assert.Equal(1, catalog.Missions.Count(m => m.ConditionType == 601 && m.ConditionId == 30700012));
        Assert.All(catalog.Missions, m =>
        {
            Assert.True(m.Target > 0);
            Assert.DoesNotContain(m.Rewards, r => r.AnyType == 101);
            if (m.PrerequisiteMissionId is int prior) Assert.True(catalog.TryGet(prior, out _));
        });
        Assert.Equal(BigInteger.Parse("100000000000", CultureInfo.InvariantCulture), Mission(808210526).Target);
    }

    [Theory]
    [InlineData(1, 37, 6, 15802, 16004, 17002)]
    [InlineData(2, 36, 6, 14004, 15203, 20101)]
    [InlineData(3, 39, 9, 11905, 14203, 20201)]
    [InlineData(4, 36, 6, 409, 11003, 20501)]
    [InlineData(5, 33, 3, 11404, 16806, 20301)]
    public void EachPeriodRetainsNativeFeaturedCharacterConditions(int period, int count, int contracts,
        int first, int second, int third)
    {
        var missions = catalog.Missions.Where(m => m.EventTotalWarId == period).ToArray();
        Assert.Equal(count, missions.Length);
        Assert.Equal(3, missions.Count(m => m.ConditionType == 203));
        Assert.Equal(contracts, missions.Count(m => m.ConditionType == 204));
        Assert.Equal(27, missions.Count(m => m.ConditionType == 311));
        Assert.Equal(new[] { first, second, third }, missions.Where(m => m.ConditionType == 311)
            .Select(m => m.SubCondition).Distinct().Order());
        Assert.All(missions.Where(m => m.ConditionType == 311), m =>
        {
            Assert.Equal(0, m.ConditionId);
            Assert.Equal(2, m.SubConditionType);
        });
        Assert.Equal(period == 1 ? 1 : 0, missions.Count(m => m.ConditionType == 601));
        Assert.All(missions, m => Assert.Equal(GameplayMode.TotalWar, m.Mode));
    }

    [Theory]
    [InlineData(707310203, 2, 259200, 2505599, 2592000, 4000903, 2)]
    [InlineData(707610603, 3, 1504800, 2073599, 2160000, 4001003, 1)]
    [InlineData(707910110, 4, 0, 2591999, 2678400, 4001003, 1)]
    [InlineData(708210403, 5, 691200, 2505599, 2592000, 3000003, 15)]
    public void RestoredPeriodsRetainNativeDelayedWindowsAndRewards(int missionId, int period,
        long starts, long ends, long window, int rewardId, long amount)
    {
        var mission = Mission(missionId);
        Assert.Equal(period, mission.EventTotalWarId);
        Assert.Equal(starts, mission.StartsAfterSeconds);
        Assert.Equal(ends, mission.EndsAfterSeconds);
        Assert.Equal(window, mission.PeriodWindowSeconds);
        Assert.Null(mission.PrerequisiteMissionId);
        var reward = Assert.Single(mission.Rewards);
        Assert.Equal(2201, reward.AnyType);
        Assert.Equal(rewardId, reward.AnyId);
        Assert.Equal(amount, reward.Amount);
        var options = Options();
        var from = SpecializedGameplayMissionCatalog.AvailableFrom(mission, options);
        Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(mission, options, from.AddTicks(-1)));
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(mission, options, from));
    }

    [Fact]
    public void AllArchivedRuinMissionsKeepTheirNativeLevelsRewardsAndPrerequisiteClosure()
    {
        var missions = catalog.Missions.Where(m => m.ConditionId is >= 101 and <= 122 &&
            m.ConditionType is 1401 or 1411 && m.Mode == GameplayMode.Ruin).ToArray();
        Assert.Equal(890, missions.Length);
        Assert.Equal(42, missions.Select(m => m.MissionGroupId).Distinct().Count());
        Assert.Equal(1537, missions.Sum(m => m.Rewards.Count));
        Assert.Equal(478, missions.Count(m => m.PrerequisiteMissionId.HasValue));
        Assert.Equal(Enumerable.Range(101, 22), missions.Select(m => m.ConditionId).Distinct().Order());
        for (var ruin = 107; ruin <= 122; ruin++)
        {
            var mission = Assert.Single(missions, m => m.ConditionId == ruin && m.ConditionType == 1401 &&
                m.SubCondition == 50 && m.Rewards.Any(r => r.AnyType == 10101 && r.AnyId == 71701101 + ruin - 107));
            Assert.Equal(BigInteger.One, mission.Target);
            Assert.Equal(9, mission.SubConditionType);
            Assert.False(mission.IsEvent);
        }
        Assert.All(missions, m => Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(m, Options(), Options().StartsAtUtc)));
    }

    [Fact]
    public void RaidLoginMissionRetainsNativeRewardAndDailyResetAcrossPublicationWindow()
    {
        var mission = Mission(109310102);
        Assert.Equal(1093101, mission.MissionGroupId);
        Assert.Equal(1, mission.ResetType);
        Assert.Equal(1, mission.ConditionType);
        Assert.Equal(BigInteger.One, mission.Target);
        Assert.Equal(new LaunchMissionReward(2201, 19000941, 3), Assert.Single(mission.Rewards));
        var options = Options();
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(mission, options, options.StartsAtUtc));
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(mission, options, options.EndsAtUtc.AddSeconds(-1)));
        Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(mission, options, options.EndsAtUtc));
        options.RaidId = 1;
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(mission, options, options.StartsAtUtc));
    }

    [Fact]
    public void EventOffsetsScaleToPublicationMonthAndUseExclusiveEnd()
    {
        var options = Options();
        var delayed = catalog.Missions.First(m => m.MissionGroupId == 8082102);
        var start = SpecializedGameplayMissionCatalog.AvailableFrom(delayed, options);
        Assert.Equal(options.StartsAtUtc.AddTicks(options.EndsAtUtc.Subtract(options.StartsAtUtc).Ticks * 2 / 15), start);
        Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(delayed, options, start.AddTicks(-1)));
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(delayed, options, start));
        Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(delayed, options, options.EndsAtUtc));
        var raid = catalog.Missions.First(m => m.Mode == GameplayMode.Raid);
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(raid, options, options.EndsAtUtc.AddTicks(-1)));
        options.RaidId = 1;
        Assert.True(SpecializedGameplayMissionCatalog.IsAvailable(raid, options, options.StartsAtUtc));
        options.EnforceWindow = false;
        Assert.False(SpecializedGameplayMissionCatalog.IsAvailable(Mission(90030001), options, options.StartsAtUtc));
    }

    [Fact]
    public void DailyAndWeeklyClaimDatesUseJstFiveAmWhilePermanentScopeSurvivesNewWindow()
    {
        var before = new DateTimeOffset(2026, 10, 11, 19, 59, 59, TimeSpan.Zero);
        var after = before.AddSeconds(1);
        Assert.Equal(new DateOnly(2026, 10, 11), SpecializedGameplayMissionCatalog.ClaimDate(Mission(608210101), before));
        Assert.Equal(new DateOnly(2026, 10, 12), SpecializedGameplayMissionCatalog.ClaimDate(Mission(608210101), after));
        Assert.Equal(new DateOnly(2026, 10, 5), SpecializedGameplayMissionCatalog.ClaimDate(Mission(70000101), before));
        Assert.Equal(new DateOnly(2026, 10, 12), SpecializedGameplayMissionCatalog.ClaimDate(Mission(70000101), after));
        Assert.Equal(new DateOnly(1970, 1, 1), SpecializedGameplayMissionCatalog.ClaimDate(Mission(90030001), after));
        var current = Options();
        var next = Options(); next.StartsAtUtc = current.StartsAtUtc.AddMonths(1); next.EndsAtUtc = next.StartsAtUtc.AddMonths(1);
        Assert.Equal(SpecializedGameplayMissionCatalog.ScopeKey(Mission(90030001), current),
            SpecializedGameplayMissionCatalog.ScopeKey(Mission(90030001), next));
        Assert.NotEqual(SpecializedGameplayMissionCatalog.ScopeKey(Mission(808210116), current),
            SpecializedGameplayMissionCatalog.ScopeKey(Mission(808210116), next));
    }

    [Fact]
    public void BulkClaimRequiresClaimedPrerequisitesAndOrdersSelectedChain()
    {
        var ordered = SpecializedGameplayMissionService.OrderClaims(
            [Mission(90020021), Mission(90020020), Mission(90020019), Mission(90020018)], new HashSet<int>());
        Assert.Equal(new[] { 90020018, 90020019, 90020020, 90020021 }, ordered.Select(m => m.MissionId));
        Assert.Equal("mission_not_completed", Assert.Throws<ProtocolException>(() =>
            SpecializedGameplayMissionService.OrderClaims([Mission(90020019)], new HashSet<int>())).Code);
        Assert.Equal("mission_already_claimed", Assert.Throws<ProtocolException>(() =>
            SpecializedGameplayMissionService.OrderClaims([Mission(90020018)], new HashSet<int> { 90020018 })).Code);
    }

    [Fact]
    public void BulkCandidatesSkipPaidUnfinishedAndBlockedRowsWithoutMutatingPriorClaims()
    {
        var prior = new HashSet<int> { 90020018 };
        var ordered = SpecializedGameplayMissionService.OrderClaims(
            [Mission(90020021), Mission(90020020), Mission(90020019), Mission(90020018)], prior,
            new HashSet<int> { 90020018, 90020019, 90020021 });
        Assert.Equal(new[] { 90020019 }, ordered.Select(m => m.MissionId));
        Assert.Equal(new[] { 90020018 }, prior);
        Assert.Empty(SpecializedGameplayMissionService.OrderClaims(
            [Mission(90020018)], prior, new HashSet<int> { 90020018 }, isBulkClaim: true));
        Assert.Equal("mission_not_completed", Assert.Throws<ProtocolException>(() =>
            SpecializedGameplayMissionService.OrderClaims([Mission(90020019)], prior, new HashSet<int>())).Code);
    }

    [Fact]
    public void LegacyBulkReceiptChangesOnlyForNewAchievementOrClaimScope()
    {
        var missions = new[] { Mission(90020018), Mission(90020019), Mission(109310102) };
        var now = new DateTimeOffset(2026, 10, 6, 0, 0, 0, TimeSpan.Zero);
        var first = SpecializedGameplayMissionService.BuildLegacyOperationId(missions, Options(), now, [90020018]);
        Assert.True(PlayerOperationIdPolicy.IsValid(first));
        Assert.Equal(first, SpecializedGameplayMissionService.BuildLegacyOperationId(
            missions.Reverse().ToArray(), Options(), now.AddHours(1), [90020018]));
        Assert.NotEqual(first, SpecializedGameplayMissionService.BuildLegacyOperationId(missions, Options(), now, [90020018, 90020019]));
        Assert.NotEqual(first, SpecializedGameplayMissionService.BuildLegacyOperationId(missions, Options(), now.AddDays(1), [90020018]));
    }

    [Fact]
    public void HugeProgressUsesThreeDecimalChunksAndSaturatesLegacyLongField()
    {
        var score = BigInteger.Parse("123456789012345678901234567890123456", CultureInfo.InvariantCulture);
        var projected = SpecializedGameplayMissionService.Project(new(Mission(808210526), score, false));
        Assert.Equal(long.MaxValue.ToString(CultureInfo.InvariantCulture), projected["progress"]!.GetValue<string>());
        var chunks = projected["chunked_huge_int_progress"]!;
        Assert.Equal("123456789012", chunks["progress_36_25"]!.GetValue<string>());
        Assert.Equal("345678901234", chunks["progress_24_13"]!.GetValue<string>());
        Assert.Equal("567890123456", chunks["progress_12_1"]!.GetValue<string>());
        Assert.Equal("2", projected["status"]!.GetValue<string>());
    }

    private SpecializedGameplayMission Mission(int id)
    {
        Assert.True(catalog.TryGet(id, out var mission));
        return mission!;
    }

    internal static GameplayPublicationOptions Options() => new()
    {
        EnforceWindow = true, StartsAtUtc = new(2026, 10, 1, 0, 0, 0, TimeSpan.Zero),
        EndsAtUtc = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero), EnableRaid = true,
        EnableRuin = true, EnableTotalWar = true, EnableRescue = true, RaidId = 17, TotalWarId = 5
    };
}
