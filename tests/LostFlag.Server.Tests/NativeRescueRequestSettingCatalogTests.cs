using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class NativeRescueRequestSettingCatalogTests
{
    [Fact]
    public void RuinCompatibilityCoversEveryPlayableLevelWithoutChangingExistingIdentities()
    {
        var catalog = NativeRescueRequestSettingCatalog.Instance;
        var all = catalog.PublishedSettings(true, includeRuin: true).ToArray();
        Assert.Equal(552, all.Length);
        Assert.Equal(552, all.Select(row => row.Id).Distinct().Count());
        Assert.Equal(44, NativeRescueRequestSettingCatalog.RuinCompatibilityInstance.Settings.Count);
        var root = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(Path.Combine(
            AppContext.BaseDirectory, "Content", RecoveredRuinExplorationCatalog.FileName)))!.AsObject();
        var ruins = new RecoveredRuinExplorationCatalog(root);
        Assert.Equal(28, ruins.Ruins.Count);
        var levels = 0;
        foreach (var ruin in ruins.Ruins)
        {
            var id = int.Parse(ruin["id"]!.ToString());
            var eventId = int.Parse(ruin["event_id"]!.ToString());
            for (var level = 1; level <= ruins.MaximumLevel(id); level++)
            {
                var setting = Assert.Single(all, row => row.Matches(eventId, 3, id, level));
                Assert.True(catalog.TryResolvePublishedTarget(false, 3, id, level, out var resolved, includeRuin: true));
                Assert.Equal(setting, resolved);
                Assert.NotNull(ruins.Resolve(id, level));
                levels++;
            }
            Assert.False(catalog.TryResolvePublishedTarget(true, 3, id, 0, out _, includeRuin: true));
            Assert.False(catalog.TryResolvePublishedTarget(true, 3, id, ruins.MaximumLevel(id) + 1, out _, includeRuin: true));
        }
        Assert.Equal(2240, levels);
        Assert.All(NativeRescueRequestSettingCatalog.RuinCompatibilityInstance.Settings, row =>
        {
            Assert.False(catalog.TryGetPublished(true, row.Id, out _));
            Assert.True(catalog.TryGetPublished(false, row.Id, out var published, includeRuin: true));
            Assert.Equal(row, published);
            Assert.Equal(91_000_000 + row.BattleId * 100 + (row.LevelMax / 10), row.Id);
        });
        Assert.Equal(catalog.PublishedSettings(true), all.Take(508));
    }

    [Fact]
    public void CompatibilityTargetsPreserveOldIdentitiesAndCoverEveryRecoveredBoss()
    {
        var native = NativeRescueRequestSettingCatalog.Instance;
        var local = NativeRescueRequestSettingCatalog.CompatibilityInstance.Settings;
        Assert.Equal(508, native.PublishedSettings(true).Count());
        Assert.Equal(326, native.PublishedSettings(false).Count());
        var oldStages = new[] { 1, 3, 5 }.SelectMany(group => new[] { 7, 12, 15 }.Select(number => 5000000 + group * 1000 + 100 + number))
            .Concat(new[] { 2, 4 }.SelectMany(group => Enumerable.Range(1, 9).Select(number => 5000000 + group * 1000 + 100 + number)))
            .ToHashSet();
        var content = Path.Combine(AppContext.BaseDirectory, "Content");
        var groups = new[] { "recovered-events-740-master-candidate-v2.json", "recovered-followup-events-740.json" }
            .SelectMany(name => RecoveredEventCatalog.LoadFromContentRoot(content, name).Groups)
            .GroupBy(group => group.EventGroupId).Select(group => group.Last()).ToArray();
        var bosses = groups.SelectMany(group => group.Stages.Where(stage => stage.StageType == 2)
            .Select(stage => (EventId: group.RootEvent.EventId, stage.StageId))).ToArray();
        Assert.Equal(285, bosses.Length);
        foreach (var boss in bosses)
        {
            var setting = Assert.Single(native.PublishedSettings(true), row => row.Matches(boss.EventId, 1, boss.StageId, 0));
            Assert.True(native.TryResolvePublishedTarget(true, 1, boss.StageId, 0, out var resolved));
            Assert.Equal(setting, resolved);
        }
        Assert.Equal(182, local.Count);
        Assert.Equal(53, local.Select(row => row.EventId).Distinct().Count());
        Assert.All(local, row =>
        {
            Assert.False(native.TryGetPublished(false, row.Id, out _));
            Assert.True(native.TryGetPublished(true, row.Id, out _));
            Assert.Equal(90_000_000 + row.BattleId, row.Id);
            Assert.Equal(0, row.RequestLimitCount);
            var group = Assert.Single(groups, group => group.RootEvent.EventId == row.EventId);
            var stage = Assert.Single(group.Stages, stage => stage.StageId == row.BattleId);
            Assert.True(stage.StageType == 2 || oldStages.Contains(row.BattleId));
            Assert.DoesNotContain(native.Settings, item => item.Matches(row.EventId, 1, row.BattleId, 0));
        });
        Assert.All(oldStages, stage => Assert.Contains(local, row => row.BattleId == stage));
        Assert.True(native.TryResolvePublishedTarget(true, 1, 5007207, 0, out var special));
        Assert.Equal(72, special!.EventId); // Group8 has a non-formula root identity.
        Assert.All(new[] { 5009107, 5009112, 5009115, 5009116, 5009117 }, stage =>
            Assert.Contains(local, row => row.EventId == 91 && row.BattleId == stage));
    }

    [Fact]
    public void NativeSettingsContainStageAndExplorationTargetsWithNoInventedRaidIdentity()
    {
        var catalog = NativeRescueRequestSettingCatalog.Instance;
        Assert.Equal(326, catalog.Settings.Count);
        Assert.Equal(146, catalog.Settings.Count(row => row.BattleCategory == 1));
        Assert.Equal(180, catalog.Settings.Count(row => row.BattleCategory == 3));
        Assert.Equal(7, catalog.Settings.Count(row => row.RequestLimitCount == 1));
        Assert.DoesNotContain(catalog.Settings, row => row.BattleCategory == 2);
        Assert.False(catalog.TryGet(int.MaxValue, out _));
        Assert.True(catalog.TryGet(100003, out var stage));
        Assert.True(stage!.Matches(471, 1, 5047109, 1));
        Assert.False(stage.Matches(471, 2, 5047109, 1));
        Assert.False(stage.Matches(491, 1, 5047109, 1));
        Assert.False(stage.Matches(471, 1, 5047108, 1));
    }

    [Fact]
    public void NativeExplorationLevelBandsAreInclusive()
    {
        Assert.True(NativeRescueRequestSettingCatalog.Instance.TryGet(100016, out var first));
        Assert.True(first!.Matches(531, 3, 103, 1));
        Assert.True(first.Matches(531, 3, 103, 10));
        Assert.False(first.Matches(531, 3, 103, 0));
        Assert.False(first.Matches(531, 3, 103, 11));
        Assert.True(NativeRescueRequestSettingCatalog.Instance.TryGet(100017, out var second));
        Assert.True(second!.Matches(531, 3, 103, 11));
    }
}
