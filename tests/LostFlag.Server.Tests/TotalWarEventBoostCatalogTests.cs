using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class TotalWarEventBoostCatalogTests
{
    [Theory]
    [InlineData(1, 16004)]
    [InlineData(2, 14004)]
    [InlineData(3, 11905)]
    [InlineData(4, 409)]
    [InlineData(5, 11404)]
    public void NativeSuperiorUnitAddsHalfContributionAndOneBoxButCombatUsesSeparateStats(int period, int unit)
    {
        var catalog = TotalWarEventBoostCatalog.Load();
        Assert.Equal(5000, catalog.ContributionBasisPoints(period, [unit], [], 1));
        Assert.Equal(150, TotalWarEventBoostCatalog.ApplyContribution(100, 5000));
        Assert.Equal(1, catalog.ExtraDrops(period, [unit], []));
        Assert.Equal(151, catalog.ApplyStat(period, 10, unit, 50, 101, true));
        Assert.Equal(109, catalog.ApplyStat(period, 10, unit, 40, 73, true));
        Assert.Equal(0, catalog.ExtraDrops(period % 5 + 1, [unit], []));
    }

    [Fact]
    public void ContributionsAreAdditiveAndEquipmentInstancesRespectTheNativeFieldLimit()
    {
        var catalog = TotalWarEventBoostCatalog.Load();
        var basis = catalog.ContributionBasisPoints(1, [16004, 15802, 17002], [], 2);
        Assert.Equal(15000, basis);
        Assert.Equal(250, TotalWarEventBoostCatalog.ApplyContribution(100, basis));
        // First-period weak mirror 21059 contributes 20%, at most 10+2
        // eligible instances for one committed field.
        Assert.Equal(24000, catalog.ContributionBasisPoints(1, [], Enumerable.Repeat(21059, 20), 1));
        Assert.Equal(28000, catalog.ContributionBasisPoints(1, [], Enumerable.Repeat(21059, 20), 1, 2));
        Assert.Equal(0, catalog.ExtraDrops(1, [], Enumerable.Repeat(21059, 20)));
        Assert.Equal(4, TotalWarEventBoostCatalog.ApplyContribution(3, 5000));
        Assert.Equal(123456789012L, catalog.ApplyStat(1, 10, 101, 50, 123456789012L, true));
    }

    [Fact]
    public void BorrowedUnitAndEquipmentContributeWithinNativeLimits()
    {
        var catalog = TotalWarEventBoostCatalog.Load();
        Assert.Equal(5000, catalog.ContributionBasisPoints(1, [], [], 1, guestUnit: 16004));
        Assert.Equal(2000, catalog.ContributionBasisPoints(1, [], [], 1,
            guestEquipments: [21059]));
        Assert.Equal(24000, catalog.ContributionBasisPoints(1, [], Enumerable.Repeat(21059, 20), 1,
            guestEquipments: [21059]));
    }
}
