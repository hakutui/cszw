using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class UnitExpItemProgressionPolicyTests
{
    [Fact]
    public void AppliesAllFourBooksToAnyOwnedUnitUsingTheFrozenGrowthCurve()
    {
        var catalog = LoadCatalog();
        var command = Command(
            unitId: CompatibilityPlayerDefaults.FirstStarterUnitId,
            playerRankLimit: 150,
            items:
            [
                new UnitExpItemUseLine(3000001, 1),
                new UnitExpItemUseLine(3000002, 1),
                new UnitExpItemUseLine(3000003, 1),
                new UnitExpItemUseLine(3000004, 1)
            ]);
        var before = StarterUnit(command.UnitId);

        var applied = UnitExpItemProgressionPolicy.TryApply(
            command,
            before,
            catalog,
            out var after,
            out var creditedExperience);

        Assert.True(applied);
        Assert.Equal(10_690, creditedExperience);
        Assert.Equal(10_690, after.Exp);
        Assert.Equal(
            catalog.UnitLevels.Last(level => level.CumulativeExp <= after.Exp).Level,
            after.Level);
    }

    [Fact]
    public void CapsExperienceAtThePlayerRankBoundaryWithoutDebitingAtCap()
    {
        var catalog = LoadCatalog();
        var command = Command(
            unitId: CompatibilityPlayerDefaults.FavoriteUnitId,
            playerRankLimit: 2,
            items: [new UnitExpItemUseLine(3000004, 1)]);

        Assert.True(UnitExpItemProgressionPolicy.TryApply(
            command,
            StarterUnit(command.UnitId),
            catalog,
            out var capped,
            out var creditedExperience));
        Assert.Equal(2, capped.Level);
        Assert.Equal(47, capped.Exp);
        Assert.Equal(47, creditedExperience);

        Assert.False(UnitExpItemProgressionPolicy.TryApply(
            command with { OperationId = "unit-exp-policy-cap-2" },
            capped,
            catalog,
            out var unchanged,
            out creditedExperience));
        Assert.Equal(capped, unchanged);
        Assert.Equal(0, creditedExperience);
    }

    [Fact]
    public void RejectsDuplicateUnsupportedAndUnboundedItemLines()
    {
        Assert.Throws<ArgumentException>(() => UnitExpItemProgressionPolicy.Validate(
            Command(
                201,
                2,
                [new UnitExpItemUseLine(3000001, 1), new UnitExpItemUseLine(3000001, 2)])));
        Assert.Throws<ArgumentException>(() => UnitExpItemProgressionPolicy.Validate(
            Command(201, 2, [new UnitExpItemUseLine(3000999, 1)])));
        Assert.Throws<ArgumentException>(() => UnitExpItemProgressionPolicy.Validate(
            Command(201, 2, [new UnitExpItemUseLine(3000001, 0)])));
    }

    private static UnitExpItemUseCommand Command(
        int unitId,
        int playerRankLimit,
        IReadOnlyList<UnitExpItemUseLine> items) =>
        new(
            UserId: 1,
            AccessToken: "access",
            SessionId: "session",
            DeviceUuid: "device",
            UnitId: unitId,
            Items: items,
            PlayerRankLimit: playerRankLimit,
            OperationId: "unit-exp-policy-1",
            RequestFingerprint: "fingerprint",
            RequestedAtUtc: new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero));

    private static PlayerUnitRecord StarterUnit(int unitId) =>
        new(
            unitId,
            new DateTimeOffset(2026, 9, 1, 0, 0, 0, TimeSpan.Zero),
            Level: 1,
            Exp: 0,
            PromotionLevel: 0,
            UnitRank: 1,
            SkillMaxStep: 3,
            IsViewPromotion: false,
            SynonymMaxHp: 0,
            SynonymAttack: 0);

    private static BattleGrowthCatalog LoadCatalog() =>
        BattleGrowthCatalog.Load(
            Path.Combine(
                AppContext.BaseDirectory,
                "Content",
                BattleGrowthCatalog.FileName));
}
