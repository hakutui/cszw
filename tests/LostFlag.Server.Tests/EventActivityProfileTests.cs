using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EventActivityProfileTests
{
    [Fact]
    public void ContentProfileLoadsEveryPublishableGroupAndBindsItsShop()
    {
        var catalog = EventActivityProfileCatalog.LoadFromContentRoot(
            Path.Combine(FindServerRoot(), "Content"));

        Assert.Equal(
            new[] { 1, 2, 3, 4, 5 }.Concat(
                catalog.Profiles.Select(profile => profile.EventGroupId).Where(id => id >= 7)),
            catalog.Profiles.Select(profile => profile.EventGroupId));
        Assert.Equal(EventShopPolicy.LaunchEvent4SharedV2, catalog.GetRequired(4).ShopConfigVersion);
        Assert.Equal(50, catalog.GetRequired(4).UnitPointBonusPercent[5701]);
        Assert.Equal(50, catalog.GetRequired(4).UnitPointBonusPercent[5301]);
        Assert.Equal(50, catalog.GetRequired(2).UnitPointBonusPercent[6101]);
        Assert.Equal(50, catalog.GetRequired(3).UnitPointBonusPercent[5801]);
        Assert.Equal(50, catalog.GetRequired(5).UnitPointBonusPercent[5601]);
        Assert.Equal(20, catalog.GetRequired(4).EquipmentPointBonusPercent[31024]);
        Assert.Equal(
            EventShopPolicy.LaunchEvent1SharedV2,
            catalog.GetRequired(1).ShopConfigVersion);
        Assert.Equal(50, catalog.GetRequired(1).UnitPointBonusPercent[901]);
        Assert.Equal(50, catalog.GetRequired(1).EquipmentPointBonusPercent[31006]);
        Assert.True(catalog.GetRequired(2).ReleaseStaminaOnDefeat);
        Assert.False(catalog.GetRequired(2).GrantVictoryRewardsOnDefeat);
        foreach (var profile in catalog.Profiles)
        {
            var embedded = EventActivityProfileCatalog.Default.GetRequired(profile.EventGroupId);
            Assert.Equal(profile.ShopConfigVersion, embedded.ShopConfigVersion);
            Assert.Equal(profile.UnitPointBonusPercent, embedded.UnitPointBonusPercent);
            Assert.Equal(profile.EquipmentPointBonusPercent, embedded.EquipmentPointBonusPercent);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    public void InvalidSafetyRulesAreRejected(bool releaseStamina, bool grantRewards, bool freezeSnapshot)
    {
        var profile = EventActivityProfileCatalog.Default.GetRequired(1) with
        {
            ReleaseStaminaOnDefeat = releaseStamina,
            GrantVictoryRewardsOnDefeat = grantRewards,
            FreezeBattleSnapshot = freezeSnapshot
        };
        Assert.Throws<InvalidDataException>(() => new EventActivityProfileCatalog([profile]));
    }

    [Fact]
    public void PointBonusUsesTheSelectedProfileInsteadOfAnEventGroupSwitch()
    {
        var rule = new RecoveredEventPointRule(1, 5001101, 15, 42, 1000, 40, 10);
        var deck = new[]
        {
            new BattleDeckPositionSnapshot(1, 901)
            {
                Equipments = [new BattleDeckEquipmentSnapshot(1, 1) { EquipmentId = 31006 }]
            }
        };

        var profile = EventActivityProfileCatalog.Default.GetRequired(1);
        Assert.Equal(30, EventPointBonusPolicy.Calculate(rule, deck, EventActivityProfileCatalog.Default));
        var breakdown = EventPointBonusPolicy.CalculateBreakdown(
            rule,
            deck,
            EventActivityProfileCatalog.Default);
        Assert.Equal(15, breakdown.BaseReward);
        Assert.Equal(15, breakdown.BonusReward);
        Assert.Equal(30, breakdown.TotalReward);
        Assert.Equal(15, EventPointBonusPolicy.Calculate(
            rule,
            deck,
            new EventActivityProfileCatalog([
                profile with
            {
                UnitPointBonusPercent = new Dictionary<int, int>(),
                EquipmentPointBonusPercent = new Dictionary<long, int>()
            }])));
    }

    private static string FindServerRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null &&
               !File.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
        {
            directory = directory.Parent;
        }

        return directory is null
            ? throw new DirectoryNotFoundException("LostFlag server root was not found.")
            : Path.Combine(directory.FullName, "src", "LostFlag.Server");
    }

}
