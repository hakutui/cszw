using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class SharedRerunEventBonusTests
{
    [Theory]
    [InlineData(1, 7)]
    [InlineData(3, 8)]
    [InlineData(5, 19)]
    [InlineData(9, 23)]
    [InlineData(11, 27)]
    [InlineData(21, 35)]
    [InlineData(25, 39)]
    [InlineData(29, 43)]
    [InlineData(57, 71)]
    [InlineData(75, 85)]
    [InlineData(78, 92)]
    public void EachStorySharesEveryAssetAndEffectInBothDirections(int original, int rerun)
    {
        var catalog = FollowupEventBonusCatalog.Default;
        Assert.True(catalog.TryGetGroup(original, out var first));
        Assert.True(catalog.TryGetGroup(rerun, out var second));
        Assert.Equal(first!.Effects.Select(Key), second!.Effects.Select(Key));
        var start = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        foreach (var group in new[] { first, second })
        foreach (var effect in group.Effects)
        {
            var member = effect.AnyType == 10
                ? new BattleDeckPositionSnapshot(1, effect.AnyId)
                : new BattleDeckPositionSnapshot(1, 0)
                {
                    Equipments = [new BattleDeckEquipmentSnapshot(1, 1) { EquipmentId = effect.AnyId }]
                };
            var expected = effect.EffectType == 30 ? effect.Value / 10000 : (effect.Value - 10000) / 100;
            foreach (var days in new[] { 7, 62 })
            {
                var end = start.AddDays(days);
                Assert.Equal(0, group.Calculate([member], effect.EffectType, start, end, start.AddTicks(-1)));
                Assert.Equal(expected, group.Calculate([member], effect.EffectType, start, end, start));
                Assert.Equal(expected, group.Calculate([member], effect.EffectType, start, end, end));
                Assert.Equal(0, group.Calculate([member], effect.EffectType, start, end, end.AddTicks(1)));
            }
        }
        static (int, int, int, int) Key(FollowupEventBonusEffect effect) =>
            (effect.AnyType, effect.AnyId, effect.EffectType, effect.Value);
    }

    [Fact]
    public void ExistingRerunWeakBonusesUseTheOriginalStrongValueOnce()
    {
        var profiles = EventActivityProfileCatalog.Default;
        foreach (var group in new[] { 9, 23 })
            Assert.Equal(50, profiles.GetRequired(group).ResolvePointBonusPercent([new(1, 4502)]));
        foreach (var group in new[] { 5, 19 })
        {
            Assert.Equal(50, profiles.GetRequired(group).ResolvePointBonusPercent([new(1, 5601)]));
            Assert.Equal(50, profiles.GetRequired(group).ResolvePointBonusPercent([new(1, 10301)]));
        }
        foreach (var group in new[] { 1, 7 })
            Assert.Equal(50, profiles.GetRequired(group).ResolvePointBonusPercent([new(1, 0)
            {
                Equipments = [new BattleDeckEquipmentSnapshot(1, 1) { EquipmentId = 31006 }]
            }]));
    }

    [Fact]
    public void SplitRerunsAndUnrelatedActivitiesStaySeparate()
    {
        var profiles = EventActivityProfileCatalog.Default;
        foreach (var group in new[] { 1, 7 })
            Assert.Equal(0, profiles.GetRequired(group).ResolvePointBonusPercent([new(1, 6601)]));
        foreach (var group in new[] { 3, 8 })
            Assert.Equal(0, profiles.GetRequired(group).ResolvePointBonusPercent([new(1, 901)]));
        Assert.Equal(0, profiles.GetRequired(2).ResolvePointBonusPercent([new(1, 10301)]));
        Assert.Equal(0, profiles.GetRequired(5).ResolvePointBonusPercent([new(1, 6503)]));
        Assert.Equal(0, profiles.GetRequired(19).ResolvePointBonusPercent([new(1, 6503)]));
        Assert.Equal(22, FollowupEventBonusCatalog.Default.SharedGroups.Count);
    }

    [Theory]
    [InlineData(1, 1401, 7601)]
    [InlineData(3, 5801, 6601)]
    [InlineData(5, 5601, 10301)]
    public void OriginalStagesActuallyAwardBothGenerationsAndKeepFrozenSnapshots(int groupId, int original, int rerun)
    {
        var bonuses = FollowupEventBonusCatalog.Default;
        var catalog = LoadDropCatalog();
        var service = new EventBattleDropRollService(catalog, new ZeroRandom());
        var start = DateTimeOffset.Parse("2030-01-01T00:00:00Z");
        var stages = bonuses.Stages.Where(stage => stage.EventGroupId == groupId).ToArray();
        Assert.Equal(15, stages.Length);
        foreach (var stage in stages)
        {
            var legacy = service.Roll(stage.StageId);
            Assert.Null(legacy.EventBonus);
            Assert.True(EventBattleDropSnapshotPolicy.IsComplete(legacy, stage.StageId, catalog));
            foreach (var units in new[] { new[] { original }, new[] { rerun }, new[] { original, rerun } })
            {
                var deck = units.Select((id, index) => new BattleDeckPositionSnapshot(index + 1, id)).ToArray();
                var snapshot = service.Roll(stage.StageId, deck, start, start.AddDays(7), start);
                Assert.Equal(units.Length, snapshot.EventBonus!.DrawCount);
                var grants = snapshot.Grants.Where(grant => grant.EventBonusDrawOrdinal > 0).ToArray();
                Assert.Equal(units.Length, grants.Length);
                Assert.All(grants, grant => Assert.Equal(stage.DropBoxId, grant.BoxId));
                Assert.True(EventBattleDropSnapshotPolicy.IsComplete(snapshot, stage.StageId, catalog));
                var frozen = EventBattleDropSnapshotPolicy.Clone(snapshot);
                Assert.Equal(snapshot.EventBonus, frozen.EventBonus);
                Assert.Equal(snapshot.Grants, frozen.Grants);
                Assert.False(EventBattleDropSnapshotPolicy.IsComplete(snapshot with
                {
                    EventBonus = snapshot.EventBonus with { DrawCount = units.Length - 1 }
                }, stage.StageId, catalog));
            }
            var expired = service.Roll(stage.StageId, [new BattleDeckPositionSnapshot(1, rerun)],
                start, start.AddDays(7), start.AddDays(8));
            Assert.Equal(0, expired.EventBonus!.DrawCount);
        }
    }

    private static EventBattleDropCatalog LoadDropCatalog()
    {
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
