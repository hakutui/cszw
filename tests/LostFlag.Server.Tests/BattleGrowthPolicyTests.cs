using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class BattleGrowthPolicyTests
{
    private static readonly BattleGrowthCatalog Catalog = BattleGrowthCatalog.LoadFromContentRoot(
        Path.Combine(FindProjectRoot(), "src", "LostFlag.Server"));

    [Theory]
    [InlineData(150, 151, 338)]
    [InlineData(151, 152, 339)]
    [InlineData(152, 153, 339)]
    public void BattleCrossesOriginalCapWithoutRaisingUnitLevel(int start, int end, int stamina)
    {
        var threshold = checked((int)Catalog.PlayerRanks[end - 1].CumulativeExp);
        var player = CreatePlayer() with
        {
            UserRank = start, UserExp = threshold - 1,
            Units = [CreatePlayer().Units[0] with { Level = 150, Exp = 34_066_483 }]
        };
        var result = BattleGrowthPolicy.Apply(player, [101], new(24, 0, 24, 0),
            false, BattleGrowthCatalog.RevisionId, Catalog)!;
        Assert.Equal(new BattlePlayerGrowthState(end, threshold + 23, stamina), result.AfterPlayer);
        Assert.Equal(player.Units[0], Assert.Single(result.Units).After);
    }

    [Fact]
    public void ExtendedRanksKeepUnitCapAndClampBeforeIntAddition()
    {
        var player = CreatePlayer() with
        {
            UserRank = 998, UserExp = 2_062_383_999,
            Units = [CreatePlayer().Units[0] with { Level = 149, Exp = 34_066_482 }]
        };
        var result = BattleGrowthPolicy.Apply(player, [101], new(100_000_000, 0, 24, 0),
            false, BattleGrowthCatalog.RevisionId, Catalog)!;
        Assert.Equal(new BattlePlayerGrowthState(999, 2_062_384_000, 762), result.AfterPlayer);
        Assert.Equal(150, Assert.Single(result.Units).After.Level);
        var capped = player with { UserRank = 999, UserExp = result.AfterPlayer.Exp };
        Assert.Equal("999", PlayerProtocolProjection.BuildUserStatus(capped, DateTimeOffset.UnixEpoch)["rank"]!.ToString());
        Assert.Equal(result.AfterPlayer, BattleGrowthPolicy.Apply(capped, [101], new(24, 0, 24, 0),
            false, BattleGrowthCatalog.RevisionId, Catalog)!.AfterPlayer);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PlayerProtocolProjection.BuildUserStatus(capped with { UserRank = 1000 }, DateTimeOffset.UnixEpoch));
    }

    [Fact]
    public void ExtendedRankCostsAndStaminaMatchEveryThreshold()
    {
        int[] costs = [158, 168, 178, 188, 198, 208, 218, 228, 238, 240];
        Assert.Equal(999, Catalog.PlayerRanks.Count);
        Assert.Equal(150, Catalog.UnitLevels.Count);
        foreach (var row in Catalog.PlayerRanks.Skip(150))
        {
            Assert.Equal(costs[Math.Min(9, (row.Rank - 151) / 10)] * 10_000L,
                row.CumulativeExp - Catalog.PlayerRanks[row.Rank - 2].CumulativeExp);
            Assert.Equal(338 + (row.Rank - 150) / 2, row.MaxStamina);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HakuDoublesBattleExperienceForPlayerAndEveryOwnedParticipant(bool firstClear)
    {
        var player = CreatePlayer() with
        {
            UserRank = 31, UserExp = 145000,
            Units = [CreatePlayer().Units[0], CreatePlayer().Units[1],
                CreatePlayer().Units[0] with { UnitId = 8901 }]
        };
        var result = BattleGrowthPolicy.Apply(player, [101, 8901, 101],
            new(24, 1000, 24, 24), firstClear, BattleGrowthCatalog.RevisionId, Catalog)!;
        Assert.Equal(firstClear ? 1048 : 48, result.RewardUserExperience);
        Assert.Equal(24, result.BoostUserExperience);
        Assert.Equal(48, result.RewardUnitExperience);
        Assert.Equal(24, result.BoostUnitExperience);
        Assert.Equal(player.UserExp + result.RewardUserExperience, result.AfterPlayer.Exp);
        Assert.All(result.Units, unit => Assert.Equal(48, unit.CreditedExperience));
        Assert.Equal(player.Units[1], result.AfterUnits.Single(unit => unit.UnitId == 201));
    }

    [Theory]
    [InlineData(201)]
    [InlineData(8903)]
    [InlineData(8907)]
    public void OwningHakuOrDeployingADifferentVariantDoesNotActivateHisPassive(int participant)
    {
        var player = CreatePlayer() with
        {
            Units = [CreatePlayer().Units[0] with { UnitId = participant },
                CreatePlayer().Units[1] with { UnitId = 8901 }]
        };
        var result = BattleGrowthPolicy.Apply(player, [participant], new(24, 1000, 24, 24),
            true, BattleGrowthCatalog.RevisionId, Catalog)!;
        Assert.Equal(1024, result.RewardUserExperience);
        Assert.Equal(0, result.BoostUserExperience);
        Assert.Equal(24, result.RewardUnitExperience);
        Assert.Equal(0, result.BoostUnitExperience);
    }

    [Fact]
    public void FrozenGuestHakuBoostsOwnedParticipantsWithoutCreditingTheGuestVariant()
    {
        var player = CreatePlayer() with { UserRank = 31, UserExp = 145000 };
        var result = BattleGrowthPolicy.Apply(player, [101], new(24, 0, 24, 24),
            false, BattleGrowthCatalog.RevisionId, Catalog, [101, 8901])!;
        Assert.Equal(48, result.RewardUserExperience);
        Assert.Equal(48, Assert.Single(result.Units).CreditedExperience);
        Assert.DoesNotContain(result.Units, unit => unit.After.UnitId == 8901);
    }

    [Fact]
    public void HakuBonusStillRespectsTheUnitLevelCap()
    {
        var player = CreatePlayer() with
        {
            UserRank = 2, UserExp = 1024,
            Units = [CreatePlayer().Units[0] with { UnitId = 8901, Level = 2, Exp = 24 }]
        };
        var result = BattleGrowthPolicy.Apply(player, [8901], new(0, 0, 24, 0),
            false, BattleGrowthCatalog.RevisionId, Catalog)!;
        Assert.Equal(48, result.RewardUnitExperience);
        Assert.Equal(47, Assert.Single(result.Units).After.Exp);
        Assert.Equal(23, Assert.Single(result.Units).CreditedExperience);
    }

    [Fact]
    public void ZeroUnitExperienceLeavesUnitStateUntouchedWhilePlayerCanGrow()
    {
        var player = CreatePlayer();
        var result = BattleGrowthPolicy.Apply(player, [101],
            new BattleStageRewardSnapshot(1024, 0, 0, 0), false,
            BattleGrowthCatalog.RevisionId, Catalog)!;

        Assert.Equal(2, result.AfterPlayer.Rank);
        var unit = Assert.Single(result.Units);
        Assert.Equal(player.Units.Single(row => row.UnitId == 101), unit.After);
        Assert.Equal(0, unit.CreditedExperience);
    }

    [Fact]
    public void FirstClearRanksUpPlayerBeforeApplyingTheUnitLevelCap()
    {
        var result = BattleGrowthPolicy.Apply(
            CreatePlayer(),
            [101, 201],
            new BattleStageRewardSnapshot(24, 1000, 24, 24),
            isFirstClear: true,
            BattleGrowthCatalog.RevisionId,
            Catalog);

        Assert.NotNull(result);
        Assert.Equal(1024, result.RewardUserExperience);
        Assert.Equal(new BattlePlayerGrowthState(1, 0, 40), result.BeforePlayer);
        Assert.Equal(new BattlePlayerGrowthState(2, 1024, 42), result.AfterPlayer);
        Assert.Equal(2, result.Units.Count);
        Assert.All(result.Units, change =>
        {
            Assert.Equal(1, change.Before.Level);
            Assert.Equal(0, change.Before.Exp);
            Assert.Equal(2, change.After.Level);
            Assert.Equal(24, change.After.Exp);
            Assert.Equal(24, change.CreditedExperience);
        });
    }

    [Fact]
    public void SettlementCarriesCompleteUnitSnapshotsAndOnlyChangesRecipients()
    {
        var player = CreatePlayer() with
        {
            Units =
            [
                CreatePlayer().Units[0],
                CreatePlayer().Units[1] with { Level = 5, Exp = 168 }
            ]
        };

        var result = BattleGrowthPolicy.Apply(
            player,
            [101],
            new BattleStageRewardSnapshot(24, 1000, 24, 24),
            isFirstClear: true,
            BattleGrowthCatalog.RevisionId,
            Catalog)!;

        Assert.Equal(player.Units, result.BeforeUnits);
        Assert.Equal(2, result.AfterUnits.Count);
        Assert.Equal(
            new[] { (101, 2, 24), (201, 5, 168) },
            result.AfterUnits.Select(unit => (unit.UnitId, unit.Level, unit.Exp)));
        Assert.Single(result.Units);
    }

    [Fact]
    public void UnitExperienceStopsImmediatelyBelowTheNextPlayerRankLevel()
    {
        var player = CreatePlayer() with
        {
            UserRank = 2,
            UserExp = 1024,
            Units = CreatePlayer().Units
                .Select(unit => unit with { Level = 2, Exp = 24 })
                .ToArray()
        };

        var result = BattleGrowthPolicy.Apply(
            player,
            [201],
            new BattleStageRewardSnapshot(24, 1000, 24, 24),
            isFirstClear: false,
            BattleGrowthCatalog.RevisionId,
            Catalog)!;

        var unit = Assert.Single(result.Units);
        Assert.Equal(2, unit.After.Level);
        Assert.Equal(47, unit.After.Exp);
        Assert.Equal(23, unit.CreditedExperience);
    }

    [Fact]
    public void ExistingUnitAbovePlayerRankIsNeverDowngraded()
    {
        var player = CreatePlayer() with
        {
            Units =
            [
                CreatePlayer().Units[0] with { Level = 5, Exp = 168 },
                CreatePlayer().Units[1]
            ]
        };

        var result = BattleGrowthPolicy.Apply(
            player,
            [101],
            new BattleStageRewardSnapshot(1, 1000, 24, 1),
            isFirstClear: false,
            BattleGrowthCatalog.RevisionId,
            Catalog)!;

        var unit = Assert.Single(result.Units);
        Assert.Equal(5, unit.After.Level);
        Assert.Equal(192, unit.After.Exp);
    }

    [Fact]
    public void HistoricalTicketWithoutGrowthRevisionKeepsExperienceDisabled()
    {
        Assert.Null(BattleGrowthPolicy.Apply(
            CreatePlayer(),
            [101],
            new BattleStageRewardSnapshot(24, 1000, 24, 24),
            isFirstClear: true,
            growthRevision: null,
            Catalog));
    }

    [Fact]
    public void UnknownGrowthRevisionFailsClosed()
    {
        Assert.Throws<InvalidOperationException>(() => BattleGrowthPolicy.Apply(
            CreatePlayer(),
            [101],
            new BattleStageRewardSnapshot(24, 1000, 24, 24),
            isFirstClear: true,
            "battle-growth-unknown",
            Catalog));
    }

    private static PlayerRecord CreatePlayer()
    {
        var gotAt = DateTimeOffset.UnixEpoch;
        return new PlayerRecord(
            UserId: 1,
            DeviceUuid: "device",
            AliasId: "alias",
            UserName: "player",
            CryptoKey: "crypto",
            AccessToken: "access",
            SessionId: "session",
            IsCreated: true,
            TotalLoginCount: 1,
            LastLoginAt: null,
            IntroductionCheckpoint: 20,
            TutorialGachaPlayed: true,
            CheckedFunctionIds: [])
        {
            UserRank = 1,
            UserExp = 0,
            Units = CompatibilityPlayerDefaults.CreateStarterUnits(gotAt)
        };
    }

    private static string FindProjectRoot([System.Runtime.CompilerServices.CallerFilePath] string sourcePath = "")
    {
        foreach (var startingDirectory in new[]
                 {
                     Path.GetDirectoryName(sourcePath)!,
                     AppContext.BaseDirectory,
                     Directory.GetCurrentDirectory()
                 })
        {
            for (var directory = new DirectoryInfo(startingDirectory);
                 directory is not null;
                 directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(
                        directory.FullName,
                        "src",
                        "LostFlag.Server",
                        "LostFlag.Server.csproj")))
                {
                    return directory.FullName;
                }
            }
        }

        throw new DirectoryNotFoundException("Could not locate the Lost Flag project root.");
    }
}
