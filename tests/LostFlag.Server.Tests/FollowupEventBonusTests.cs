using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class FollowupEventBonusTests
{
    [Fact]
    public void ApprovedCatalogClosesEveryOrdinaryStageAndKeepsUniqueRulePrecedence()
    {
        var catalog = FollowupEventBonusCatalog.Default;
        Assert.Equal(48, catalog.Groups.Count);
        Assert.Equal(1411, catalog.Groups.Sum(group => group.Effects.Count));
        Assert.Equal(631, catalog.Stages.Count);
        Assert.Equal(399, catalog.Stages.Count(stage => stage.SourceTable == "event_stage_unique_add_rewards"));
        Assert.Equal(218, catalog.Stages.Count(stage => stage.SourceTable == "event_stage_add_rewards"));
        Assert.Equal(14, catalog.Stages.Count(stage => stage.DropBoxId == 0));
        Assert.True(catalog.TryGetGroup(1, out _));
        Assert.False(catalog.TryGetGroup(70, out _));
        Assert.True(catalog.TryGetStage(5019115, out var unique));
        Assert.Equal("event_stage_unique_add_rewards", unique!.SourceTable);
        Assert.Equal(500511101, unique.DropBoxId);
        foreach (var stage in catalog.Stages.Where(stage => stage.DropBoxId > 0))
        {
            var box = catalog.GetBox(stage.DropBoxId);
            Assert.Equal(0, box.Probability);
            Assert.NotEmpty(catalog.GetElementGroup(box.DropElementGroupId).Elements);
        }
    }

    [Fact]
    public void ProfileUsesExactMemberAndGuestEquipmentBonusesAndKeepsFirstFive()
    {
        var profiles = EventActivityProfileCatalog.Default;
        Assert.Equal(50, profiles.GetRequired(1).UnitPointBonusPercent[901]);
        Assert.Equal(50, profiles.GetRequired(1).EquipmentPointBonusPercent[31006]);
        var profile = profiles.GetRequired(19);
        var owned = new BattleDeckPositionSnapshot(1, 6501);
        var guest = new BattleDeckPositionSnapshot(2, 10301)
        {
            Mercenary = new BattleMercenaryIdentitySnapshot(999, 1, 1, "validated"),
            Equipments = [new BattleDeckEquipmentSnapshot(1, 1) { EquipmentId = 31068 }]
        };
        Assert.Equal(120, profile.ResolvePointBonusPercent([owned, guest]));
        Assert.Equal(20, profile.ResolvePointBonusPercent([owned]));
        Assert.Equal(0, profile.ResolvePointBonusPercent([new BattleDeckPositionSnapshot(1, 901)]));
    }

    [Fact]
    public void LogicalSecondHalfUsesNativeGroupSevenEffectsAtItsOwnSourceStart()
    {
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var end = start.AddDays(13);
        var deck = new[] { new BattleDeckPositionSnapshot(1, 6601) };
        Assert.Equal(0, EventActivityProfileCatalog.Default.GetRequired(7)
            .ResolvePointBonusPercent(deck, start, end, start));
        Assert.Equal(50, EventActivityProfileCatalog.Default.GetRequired(8)
            .ResolvePointBonusPercent(deck, start, end, start));
        Assert.Equal(0, EventActivityProfileCatalog.Default.GetRequired(8)
            .ResolvePointBonusPercent(deck, start, end, end.AddSeconds(1)));
    }

    [Fact]
    public void AdditionalSlotsDrawZeroProbabilitySourceBoxesAndRemainFrozen()
    {
        var catalog = LoadDropCatalog();
        var service = new EventBattleDropRollService(catalog, new ZeroRandom());
        var start = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        var snapshot = service.Roll(5019115,
            [new BattleDeckPositionSnapshot(1, 10301), new BattleDeckPositionSnapshot(2, 6506)],
            start, start.AddDays(29), start);
        Assert.Equal(2, snapshot.EventBonus!.DrawCount);
        Assert.Equal(2, snapshot.Grants.Count(grant => grant.EventBonusDrawOrdinal > 0));
        Assert.All(snapshot.Grants.Where(grant => grant.EventBonusDrawOrdinal > 0), grant => Assert.Equal(500511101, grant.BoxId));
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, 5019115, catalog));
        var clone = EventBattleDropSnapshotPolicy.Clone(snapshot);
        Assert.Equal(snapshot.EventBonus, clone.EventBonus);
        Assert.Equal(snapshot.Grants, clone.Grants);
        Assert.Equal(2, QuestBattleFinishFlowService.BuildGrantedBattleRewards([], snapshot)
            .Count(reward => reward!["reward_type"]!.GetValue<string>() == "60"));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot with
        {
            EventBonus = snapshot.EventBonus with { DrawCount = 1 }
        }, 5019115, catalog));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(62)]
    public void LaterCharacterBonusesStartAtOpeningWhenDeploymentIsShortenedOrExtended(int days)
    {
        var start = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var deployment = new EventReleaseDeployment(Guid.NewGuid(), Guid.NewGuid(), 14,
            start, start.AddDays(days), start, null, null);
        var profile = EventActivityProfileCatalog.Default.GetRequired(14);
        var sourceOffset = DateTimeOffset.Parse("2020-12-12T14:00:00Z") -
            DateTimeOffset.Parse("2020-12-07T14:00:00Z");
        var boundary = start + profile.ScaleDelay(deployment, sourceOffset);
        var deck = new[] { new BattleDeckPositionSnapshot(1, 9001) };
        Assert.Equal(50, profile.ResolvePointBonusPercent(deck, start, deployment.EndsAtUtc, start));
        Assert.Equal(50, profile.ResolvePointBonusPercent(deck, start, deployment.EndsAtUtc, boundary.AddTicks(-1)));
        Assert.Equal(50, profile.ResolvePointBonusPercent(deck, start, deployment.EndsAtUtc, boundary));
        Assert.Equal(1, profile.NativeBonus!.Calculate(deck, 30, start, deployment.EndsAtUtc, start));
        Assert.Equal(1, profile.NativeBonus.Calculate(deck, 30, start, deployment.EndsAtUtc, boundary.AddTicks(-1)));
        Assert.Equal(1, profile.NativeBonus.Calculate(deck, 30, start, deployment.EndsAtUtc, boundary));
        Assert.Equal(0, profile.ResolvePointBonusPercent(deck, start, deployment.EndsAtUtc, deployment.EndsAtUtc.AddSeconds(1)));
    }

    [Fact]
    public void EveryOrdinaryCharacterAndMirrorBonusCoversTheWholeActivity()
    {
        var catalog = FollowupEventBonusCatalog.Default;
        var start = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var end = start.AddDays(7);
        foreach (var id in catalog.Groups.Concat(catalog.SharedGroups).Select(g => g.EventGroupId).Distinct())
        {
            Assert.True(catalog.TryGetGroup(id, out var group));
            foreach (var effect in group!.Effects)
            {
                var member = effect.AnyType == 10
                    ? new BattleDeckPositionSnapshot(1, effect.AnyId)
                    : new BattleDeckPositionSnapshot(1, 0)
                    { Equipments = [new BattleDeckEquipmentSnapshot(1, 1) { EquipmentId = effect.AnyId }] };
                var deck = new[] { member };
                var expected = group.Calculate(deck, effect.EffectType, null, null, null);
                Assert.True(expected > 0);
                foreach (var at in new[] { start, start.AddDays(3), end })
                    Assert.Equal(expected, group.Calculate(deck, effect.EffectType, start, end, at));
                Assert.Equal(0, group.Calculate(deck, effect.EffectType, start, end, start.AddTicks(-1)));
                Assert.Equal(0, group.Calculate(deck, effect.EffectType, start, end, end.AddTicks(1)));
            }
        }
    }

    [Fact]
    public void ChristmasThreeSpecialCharactersGiveThreeExtraDrawsAtOpening()
    {
        var start = DateTimeOffset.Parse("2026-11-12T16:00:00Z");
        var end = start.AddDays(7);
        var profile = EventActivityProfileCatalog.Default.GetRequired(14);
        var deck = new[] { new BattleDeckPositionSnapshot(1, 5702),
            new BattleDeckPositionSnapshot(2, 9001), new BattleDeckPositionSnapshot(3, 9301) };
        Assert.Equal(150, profile.ResolvePointBonusPercent(deck, start, end, start));
        Assert.Equal(3, profile.NativeBonus!.Calculate(deck, 30, start, end, start));
        Assert.Equal(150, profile.NativeBonus.Calculate(deck, 40, start, end, start));
        Assert.Equal(150, profile.NativeBonus.Calculate(deck, 50, start, end, start));
        var snapshot = new EventBattleDropRollService(LoadDropCatalog(), new ZeroRandom())
            .Roll(5014105, deck, start, end, start);
        Assert.Equal(3, snapshot.EventBonus!.DrawCount);
        Assert.Equal(3, snapshot.Grants.Count(grant => grant.EventBonusDrawOrdinal > 0));
    }

    [Fact]
    public void OriginalTreasureSlotBanksTypedInventoryAndRejectsForeignAssets()
    {
        var bonuses = FollowupEventBonusCatalog.Default;
        var stage = bonuses.Stages.First(stage => stage.DropBoxId > 0 &&
            bonuses.GetElementGroup(bonuses.GetBox(stage.DropBoxId).DropElementGroupId).Elements
                .Any(element => element.ElementType == 10201));
        var box = bonuses.GetBox(stage.DropBoxId);
        var treasure = bonuses.GetElementGroup(box.DropElementGroupId).Elements.First(element => element.ElementType == 10201);
        var catalog = LoadDropCatalog();
        var basic = new EventBattleDropRollService(catalog, new ZeroRandom()).Roll(stage.StageId);
        var grant = new OrdinaryBattleDropGrant(basic.Grants.Count + 1, box.BoxId, treasure.ElementId,
            treasure.ElementType, treasure.AssetId, treasure.Amount, null) { EventBonusDrawOrdinal = 1 };
        var snapshot = basic with
        {
            EventBonus = new EventBattleBonusDropSnapshot(FollowupEventBonusCatalog.Revision, stage.SourceRuleId, 1),
            Grants = basic.Grants.Append(grant).ToArray()
        };
        Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, stage.StageId, catalog));
        var entries = PlayerAssetPolicy.ToOrdinaryBattleDropLedgerEntries(Guid.NewGuid(), 999, snapshot, DateTimeOffset.UtcNow);
        var after = PlayerAssetPolicy.Apply(new PlayerAssetBalances(0, 0, 0, []), entries);
        Assert.Contains(after.RuinAssets, asset => asset.AssortmentType == 10201 && asset.AssetId == treasure.AssetId && asset.Amount == treasure.Amount);
        Assert.NotEmpty(RuinInventoryProtocolProjection.BuildUserTreasures(after));
        Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot with
        {
            Grants = basic.Grants.Append(grant with { AnyId = 999999999 }).ToArray()
        }, stage.StageId, catalog));
    }

    private static EventBattleDropCatalog LoadDropCatalog()
    {
        if (Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") is { Length: > 0 } repository)
            return EventBattleDropCatalog.LoadFromContentRoot(Path.Combine(repository, "src", "LostFlag.Server"));
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "src", "LostFlag.Server", "LostFlag.Server.csproj")))
                return EventBattleDropCatalog.LoadFromContentRoot(Path.Combine(directory.FullName, "src", "LostFlag.Server"));
        throw new DirectoryNotFoundException("Lost Flag project root was not found.");
    }

    private sealed class ZeroRandom : IEventBattleDropRandomSource
    {
        public int GetInt32(int exclusiveUpperBound) => 0;
    }
}
