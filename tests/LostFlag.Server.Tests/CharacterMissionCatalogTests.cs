using System.Text.Json;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CharacterMissionCatalogTests
{
    private static readonly JsonSerializerOptions FixtureJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    [Fact]
    public void EmbeddedCatalogHasFullMissionSetAndExpandsSupportedRewardRows()
    {
        var catalog = CharacterMissionCatalog.Load();
        var missions = catalog.Groups.SelectMany(group => group.Missions).ToArray();

        Assert.Equal(249, catalog.Groups.Count);
        Assert.Equal(13192, missions.Length);
        Assert.Equal(61, catalog.MaxMissionsPerUnit);

        var skippedTypes = catalog.Assortments
            .Where(row => !PlayerAssetPolicy.IsSupported(row.AnyType, row.AnyId))
            .Select(row => row.AnyType)
            .Distinct()
            .Order()
            .ToArray();
        Assert.Equal([2111, 4203], skippedTypes);
        var grants = missions.SelectMany(catalog.GetRewardGrants).ToArray();
        Assert.All(missions, mission => Assert.NotEmpty(catalog.GetRewardGrants(mission)));
        Assert.All(grants, grant => Assert.True(PlayerAssetPolicy.IsSupported(grant.AnyType, grant.AnyId)));

        var fiveLightMission = Assert.Single(missions, mission => mission.MissionId == 413801147);
        Assert.Contains(
            new CharacterMissionRewardGrant(2601, 161001, 1, 11481, 114812),
            catalog.GetRewardGrants(fiveLightMission));
    }

    [Fact]
    public void DirectRewardProducesOneGrantWithoutAssortmentIds()
    {
        var catalog = CharacterMissionCatalog.LoadJson(CreateFixture(
            rewardType: 2201,
            rewardId: 12345,
            assortmentRows: []));
        var mission = Assert.Single(catalog.Groups.Single().Missions);

        Assert.Equal(
            new CharacterMissionRewardGrant(2201, 12345, 2, 0, 0),
            Assert.Single(catalog.GetRewardGrants(mission)));
    }

    [Fact]
    public void RewardPackageMustExist()
    {
        var json = CreateFixture(assortmentRows: []);

        Assert.Throws<InvalidDataException>(() => CharacterMissionCatalog.LoadJson(json));
    }

    [Fact]
    public void EveryAssortmentRowMustHavePositiveAmount()
    {
        var json = CreateFixture(
            assortmentRows: [new CharacterMissionAssortmentRow(10, 500, 2201, 12345, 0)]);

        Assert.Throws<InvalidDataException>(() => CharacterMissionCatalog.LoadJson(json));
    }

    [Fact]
    public void RewardPackageMustContainAtLeastOneSupportedRow()
    {
        var json = CreateFixture(
            assortmentRows: [new CharacterMissionAssortmentRow(10, 500, int.MaxValue, 12345, 1)]);

        Assert.Throws<InvalidDataException>(() => CharacterMissionCatalog.LoadJson(json));
    }

    [Fact]
    public void DirectRewardMustBeSupported()
    {
        var json = CreateFixture(
            rewardType: int.MaxValue,
            rewardId: 12345,
            assortmentRows: []);

        Assert.Throws<InvalidDataException>(() => CharacterMissionCatalog.LoadJson(json));
    }

    private static string CreateFixture(
        int rewardType = CharacterMissionCatalog.AssortmentGroupRewardType,
        long rewardId = 500,
        IReadOnlyList<CharacterMissionAssortmentRow>? assortmentRows = null)
    {
        var mission = new CharacterMissionDefinition(
            MissionId: 1001,
            SortNo: 1,
            Description: "test mission",
            ConditionType: 202,
            ConditionId: 0,
            SubConditionType: 0,
            SubCondition: string.Empty,
            ConditionValue: 1,
            RewardType: rewardType,
            RewardId: rewardId,
            RewardNum: 2,
            UnlockConditionType: 0,
            UnlockConditionId: 0,
            UnlockConditionValue: 0);
        var group = new CharacterMissionGroup(
            GroupId: 100,
            UnitId: 10,
            Priority: 0,
            ResetType: 0,
            Missions: [mission]);
        var document = new
        {
            Revision = CharacterMissionCatalog.Revision,
            Groups = new[] { group },
            Assortments = assortmentRows ??
                [new CharacterMissionAssortmentRow(10, 500, 2201, 12345, 1)]
        };

        return JsonSerializer.Serialize(document, FixtureJsonOptions);
    }
}
