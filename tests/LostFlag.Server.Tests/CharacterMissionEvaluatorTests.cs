using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CharacterMissionEvaluatorTests
{
    [Fact]
    public void LoadsSchemaShapedFixtureAndIndexesGroupsByUnit()
    {
        var catalog = CharacterMissionCatalog.LoadJson(
            """
            {
              "revision": "lf-character-missions-v1",
              "sourcePackageMetadata": { "fixture": "unit-test" },
              "groups": [
                {
                  "groupId": 4020101,
                  "unitId": 201,
                  "priority": 0,
                  "resetType": 0,
                  "missions": [
                    {
                      "missionId": 402010101,
                      "sortNo": 1,
                      "description": "测试任务一",
                      "conditionType": 311,
                      "conditionId": 201,
                      "subConditionType": 0,
                      "subCondition": "",
                      "conditionValue": 5,
                      "rewardType": 101,
                      "rewardId": 10014,
                      "rewardNum": 1,
                      "unlockConditionType": 0,
                      "unlockConditionId": 0,
                      "unlockConditionValue": 0
                    },
                    {
                      "missionId": 402010102,
                      "sortNo": 1,
                      "description": "同序号测试任务",
                      "conditionType": 202,
                      "conditionId": 201,
                      "subConditionType": 0,
                      "subCondition": "",
                      "conditionValue": 1,
                      "rewardType": 101,
                      "rewardId": 10014,
                      "rewardNum": 1,
                      "unlockConditionType": 0,
                      "unlockConditionId": 0,
                      "unlockConditionValue": 0
                    }
                  ]
                }
              ],
              "assortments": [
                {
                  "id": 114812,
                  "assortmentGroupId": 10014,
                  "anyType": 2201,
                  "anyId": 30000006,
                  "anyNum": 1
                }
              ]
            }
            """);

        var group = Assert.Single(catalog.GetGroupsForUnit(201));
        var missions = catalog.GetMissionsForUnit(201);
        Assert.Equal(2, missions.Count);
        Assert.Equal(4020101, group.GroupId);
        Assert.Equal(402010101, missions[0].MissionId);
        Assert.Equal(402010102, missions[1].MissionId);
        var mission = missions[0];
        Assert.Equal(402010101, mission.MissionId);
        Assert.True(catalog.TryGetMission(mission.MissionId, out var indexed));
        Assert.Equal(mission, indexed);
        Assert.Empty(catalog.GetMissionsForUnit(999));
    }

    [Fact]
    public void ResolvesAllNineConditionTypesFromTheirContractSources()
    {
        var unit = new PlayerUnitRecord(
            UnitId: 201,
            GotAt: DateTimeOffset.UnixEpoch,
            Level: 12,
            Exp: 0,
            PromotionLevel: 3,
            UnitRank: 4,
            SkillMaxStep: 9,
            IsViewPromotion: false,
            SynonymMaxHp: 0,
            SynonymAttack: 0);
        var counters = new CharacterMissionCounters(
            UnitBattleWins: 7,
            KoikoiWins: 8,
            KoikoiYaku: new HashSet<int> { 42 });

        var expected = new Dictionary<int, long>
        {
            [204] = 3,
            [202] = 12,
            [1202] = 8,
            [311] = 7,
            [206] = 0,
            [207] = 0,
            [1204] = 1,
            [205] = 0,
            [203] = 4
        };

        foreach (var pair in expected)
        {
            var mission = pair.Key == 1204
                ? Mission(1204, conditionId: 999, conditionValue: 99,
                    subConditionType: 5, subCondition: "42")
                : Mission(pair.Key, conditionId: 201, conditionValue: 99);
            Assert.Equal(
                pair.Value,
                CharacterMissionEvaluator.ResolveProgress(
                    mission, unit, counters));
        }

        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(1204, conditionId: 43, conditionValue: 1), unit, counters));
        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(999, conditionId: 201, conditionValue: 1), unit, counters));
    }

    [Fact]
    public void KoikoiSpecialConditionsUseSubConditionAndWinningPointBonus()
    {
        var unit = new PlayerUnitRecord(201, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 9, false, 0, 0);
        var counters = new CharacterMissionCounters(
            UnitBattleWins: 0,
            KoikoiWins: 12,
            KoikoiYaku: new HashSet<int> { 42 })
        {
            KoikoiBestWinningPoint = 90
        };

        Assert.Equal(
            1,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(1204, conditionId: 999, conditionValue: 1,
                    subConditionType: 5, subCondition: "42"),
                unit,
                counters));
        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(1204, conditionId: 42, conditionValue: 1,
                    subConditionType: 5, subCondition: "not-an-id"),
                unit,
                counters));

        var ninetyPointMission = Mission(
            1202, conditionId: 201, conditionValue: 1,
            subConditionType: 4, subCondition: "90");
        Assert.Equal(
            1,
            CharacterMissionEvaluator.ResolveProgress(ninetyPointMission, unit, counters));
        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(
                ninetyPointMission,
                unit,
                counters with { KoikoiBestWinningPoint = 89 }));
        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(
                ninetyPointMission,
                unit,
                counters with { KoikoiBestWinningPoint = 0 }));
        Assert.Equal(
            12,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(1202, 201, 20), unit, counters));
        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(1202, 201, 1, subConditionType: 7, subCondition: "90"),
                unit,
                counters));
    }

    [Fact]
    public void AchievementThresholdIsInclusiveAndUnavailableSkillProgressFailsClosed()
    {
        var unit = new PlayerUnitRecord(201, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 9, false, 0, 0);
        var counters = new CharacterMissionCounters(0, 0, new HashSet<int>());
        var threshold = Mission(311, conditionId: 201, conditionValue: 3);

        Assert.False(CharacterMissionEvaluator.IsAchieved(threshold, 2));
        Assert.True(CharacterMissionEvaluator.IsAchieved(threshold, 3));
        Assert.True(CharacterMissionEvaluator.IsAchieved(threshold, 4));

        var unavailableSkillMission = Mission(205, conditionId: 201, conditionValue: 1);
        Assert.Equal(
            0,
            CharacterMissionEvaluator.ResolveProgress(unavailableSkillMission, unit, counters));
        Assert.False(CharacterMissionEvaluator.IsAchieved(unavailableSkillMission, 0));
        Assert.True(CharacterMissionEvaluator.IsAchieved(Mission(205, 201, 0), 0));
    }

    [Theory]
    [InlineData(205, UnitSkillLevelUpCatalog.ActiveSlot)]
    [InlineData(206, UnitSkillLevelUpCatalog.BasePassiveSlot)]
    [InlineData(207, UnitSkillLevelUpCatalog.RankPassiveSlot)]
    public void SkillMissionProgressReturnsTheCurrentLevel(int conditionType, int skillSlot)
    {
        var unit = new PlayerUnitRecord(205, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 9, false, 0, 0);
        var mission = Mission(conditionType, conditionId: 205, conditionValue: 3);
        var counters = SkillCounters(skillSlot, skillLevel: 8);

        var progress = CharacterMissionEvaluator.ResolveProgress(mission, unit, counters);

        Assert.Equal(8L, progress);
        Assert.True(CharacterMissionEvaluator.IsAchieved(mission, progress));
    }

    [Theory]
    [InlineData(205, UnitSkillLevelUpCatalog.ActiveSlot)]
    [InlineData(206, UnitSkillLevelUpCatalog.BasePassiveSlot)]
    [InlineData(207, UnitSkillLevelUpCatalog.RankPassiveSlot)]
    public void SkillMissionProgressUsesTheDefaultWhenItsReaderRowIsMissing(
        int conditionType,
        int skillSlot)
    {
        var unit = new PlayerUnitRecord(205, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 9, false, 0, 0);
        var otherSlot = skillSlot == UnitSkillLevelUpCatalog.ActiveSlot
            ? UnitSkillLevelUpCatalog.BasePassiveSlot
            : UnitSkillLevelUpCatalog.ActiveSlot;
        var counters = new CharacterMissionCounters(0, 0, new HashSet<int>())
        {
            UnitSkillLevelsByTypeAndSlot = new Dictionary<(int LearningType, int SkillSlot), int>
            {
                [(UnitSkillLevelUpCatalog.LearningType, otherSlot)] = 9,
                [(UnitSkillLevelUpCatalog.LearningType + 1, skillSlot)] = 10
            }
        };
        var mission = Mission(conditionType, conditionId: 205, conditionValue: 1);

        var progress = CharacterMissionEvaluator.ResolveProgress(mission, unit, counters);

        var expectedDefaultLevel = skillSlot == UnitSkillLevelUpCatalog.RankPassiveSlot ? 0 : 1;
        Assert.Equal((long)expectedDefaultLevel, progress);
        Assert.Equal(
            expectedDefaultLevel >= mission.ConditionValue,
            CharacterMissionEvaluator.IsAchieved(mission, progress));
    }

    [Theory]
    [InlineData(205, 1)]
    [InlineData(206, 1)]
    [InlineData(207, 0)]
    public void SkillMissionProgressUsesVerifiedBaselineForAnAvailableEmptyReader(
        int conditionType,
        int expectedProgress)
    {
        var unit = new PlayerUnitRecord(205, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 9, false, 0, 0);
        var counters = new CharacterMissionCounters(0, 0, new HashSet<int>())
        {
            UnitSkillLevelsByTypeAndSlot = new Dictionary<(int LearningType, int SkillSlot), int>()
        };

        Assert.Equal(
            (long)expectedProgress,
            CharacterMissionEvaluator.ResolveProgress(
                Mission(conditionType, 205, 1), unit, counters));
    }

    [Theory]
    [InlineData(205, UnitSkillLevelUpCatalog.ActiveSlot)]
    [InlineData(206, UnitSkillLevelUpCatalog.BasePassiveSlot)]
    [InlineData(207, UnitSkillLevelUpCatalog.RankPassiveSlot)]
    public void SkillMissionProgressAchievesAtTheExactRequiredLevel(int conditionType, int skillSlot)
    {
        var unit = new PlayerUnitRecord(205, DateTimeOffset.UnixEpoch, 1, 0, 0, 1, 9, false, 0, 0);
        var mission = Mission(conditionType, conditionId: 205, conditionValue: 5);
        var counters = SkillCounters(skillSlot, skillLevel: 5);

        var progress = CharacterMissionEvaluator.ResolveProgress(mission, unit, counters);

        Assert.Equal(5L, progress);
        Assert.True(CharacterMissionEvaluator.IsAchieved(mission, progress));
    }

    [Fact]
    public void CatalogRejectsWrongRevisionAndDuplicateMissionIds()
    {
        Assert.Throws<InvalidDataException>(() =>
            CharacterMissionCatalog.LoadJson("""
                { "revision": "wrong", "groups": [] }
                """));

        var duplicate = """
            {
              "revision": "lf-character-missions-v1",
              "groups": [
                {
                  "groupId": 1,
                  "unitId": 201,
                  "priority": 0,
                  "resetType": 0,
                  "missions": [
                    {
                      "missionId": 1,
                      "sortNo": 1,
                      "description": "first",
                      "conditionType": 202,
                      "conditionId": 201,
                      "subConditionType": 0,
                      "subCondition": "",
                      "conditionValue": 1,
                      "rewardType": 101,
                      "rewardId": 1,
                      "rewardNum": 1,
                      "unlockConditionType": 0,
                      "unlockConditionId": 0,
                      "unlockConditionValue": 0
                    },
                    {
                      "missionId": 1,
                      "sortNo": 2,
                      "description": "duplicate",
                      "conditionType": 202,
                      "conditionId": 201,
                      "subConditionType": 0,
                      "subCondition": "",
                      "conditionValue": 2,
                      "rewardType": 101,
                      "rewardId": 1,
                      "rewardNum": 1,
                      "unlockConditionType": 0,
                      "unlockConditionId": 0,
                      "unlockConditionValue": 0
                    }
                  ]
                }
              ]
            }
            """;

        Assert.Throws<InvalidDataException>(() => CharacterMissionCatalog.LoadJson(duplicate));
    }

    private static CharacterMissionCounters SkillCounters(int skillSlot, int skillLevel) =>
        new(0, 0, new HashSet<int>())
        {
            UnitSkillLevelsByTypeAndSlot = new Dictionary<(int LearningType, int SkillSlot), int>
            {
                [(UnitSkillLevelUpCatalog.LearningType, skillSlot)] = skillLevel
            }
        };

    private static CharacterMissionDefinition Mission(
        int conditionType,
        int conditionId,
        long conditionValue,
        int subConditionType = 0,
        string subCondition = "") =>
        new(
            MissionId: conditionType * 1000 + conditionId,
            SortNo: 1,
            Description: "fixture",
            ConditionType: conditionType,
            ConditionId: conditionId,
            SubConditionType: subConditionType,
            SubCondition: subCondition,
            ConditionValue: conditionValue,
            RewardType: 101,
            RewardId: 1,
            RewardNum: 1,
            UnlockConditionType: 0,
            UnlockConditionId: 0,
            UnlockConditionValue: 0);
}
