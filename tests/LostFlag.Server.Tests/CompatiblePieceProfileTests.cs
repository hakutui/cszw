using System.Text.Json.Nodes;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class CompatiblePieceProfileTests
{
    [Fact]
    public void CompatibilityMakesEveryRandomGeneratorUsableWithoutChangingIdentityOrFixedProfiles()
    {
        var raid = new RecoveredRaidCatalog(LoadRoot(RecoveredRaidCatalog.FileName));
        var totalWar = new RecoveredTotalWarCatalog(LoadRoot(RecoveredTotalWarCatalog.FileName));
        var raidEffects = raid.PieceEffects.ToDictionary(row => Number(row, "id"));
        var totalWarEffects = totalWar.PieceEffects.ToDictionary(row => Number(row, "id"));
        var raidFallbacks = 0;
        var totalWarFallbacks = 0;

        foreach (var row in raid.PieceRandomGenerators)
        {
            var id = Number(row, "id");
            var original = raid.CreatePiece(id, _ => 0);
            var compatible = raid.CreatePiece(id, _ => 0, useCompatibleProfile: true);
            Assert.Equal(Number(row, "raid_id"), compatible.RaidId);
            Assert.Equal(Number(row, "raid_piece_element_id"), compatible.ElementId);
            Assert.Equal(Number(row, "rarity"), compatible.Rarity);
            Assert.True(compatible.EffectId > 0);
            Assert.True(compatible.EffectSize > 0);
            Assert.Equal(compatible.Cost * compatible.EffectSize, compatible.EffectValue);
            if (original.HasOfficialProfile)
            {
                Assert.Equal(original, compatible);
            }
            else
            {
                raidFallbacks++;
                Assert.False(compatible.HasOfficialProfile);
                Assert.Contains(Number(raidEffects[compatible.EffectId], "effect_type"), new[] { 21, 22 });
                if (compatible.Rarity == 5) Assert.Equal(1, compatible.Cost);
            }
        }

        foreach (var row in totalWar.PieceRandomGenerators)
        {
            var id = Number(row, "id");
            var original = totalWar.CreatePiece(id, _ => 0);
            var compatible = totalWar.CreatePiece(id, _ => 0, compatibleStatSource: raid);
            Assert.Equal(Number(row, "totalwar_id"), compatible.TotalWarId);
            Assert.Equal(Number(row, "totalwar_piece_element_id"), compatible.ElementId);
            Assert.Equal(Number(row, "rarity"), compatible.Rarity);
            Assert.True(compatible.EffectId > 0);
            Assert.True(compatible.EffectSize > 0);
            Assert.Equal(compatible.Cost * compatible.EffectSize, compatible.EffectValue);
            if (original.HasOfficialProfile)
            {
                Assert.Equal(original, compatible);
            }
            else
            {
                totalWarFallbacks++;
                Assert.False(compatible.HasOfficialProfile);
                Assert.Contains(compatible.EffectId, new[] { 110001, 110002 });
                Assert.Contains(Number(totalWarEffects[compatible.EffectId], "effect_type"), new[] { 21, 22 });
                if (compatible.Rarity == 5) Assert.Equal(1, compatible.Cost);
            }
        }

        Assert.Equal(1015, raidFallbacks);
        Assert.Equal(329, totalWarFallbacks);
    }

    [Fact]
    public void CompatibilityUsesWholeSameRarityStatSamplesAndScalesOnlyTheMissingOneStar()
    {
        var raid = new RecoveredRaidCatalog(LoadRoot(RecoveredRaidCatalog.FileName));
        var effects = raid.PieceEffects.ToDictionary(row => Number(row, "id"));
        var statRows = raid.PieceFixedGenerators.Where(row =>
            Number(effects[Number(row, "raid_piece_effect_id")], "effect_type") is 21 or 22).ToArray();
        foreach (var group in statRows.GroupBy(row => Number(row, "rarity")))
        {
            var expected = group.ToArray();
            for (var index = 0; index < expected.Length; index++)
            {
                Assert.True(raid.TryCreateCompatibleProfile(group.Key, _ => index, out var profile));
                Assert.Equal(Number(expected[index], "cost"), profile.Cost);
                Assert.Equal(Number(expected[index], "effect_size"), profile.EffectSize);
                Assert.Equal(Number(expected[index], "raid_piece_effect_id"), profile.RaidEffectId);
            }
        }

        var lowest = statRows.Where(row => Number(row, "rarity") == 2).ToArray();
        for (var index = 0; index < lowest.Length; index++)
        {
            Assert.True(raid.TryCreateCompatibleProfile(1, _ => index, out var profile));
            Assert.Equal(Number(lowest[index], "cost"), profile.Cost);
            Assert.Equal(Number(lowest[index], "effect_size") / 2, profile.EffectSize);
            Assert.Equal(Number(lowest[index], "raid_piece_effect_id"), profile.RaidEffectId);
        }
    }

    [Fact]
    public void NativeWeightedDropPlansProduceCompatiblePiecesWithTheDroppedColourAndRarity()
    {
        var raid = new RecoveredRaidCatalog(LoadRoot(RecoveredRaidCatalog.FileName));
        var totalWar = new RecoveredTotalWarCatalog(LoadRoot(RecoveredTotalWarCatalog.FileName));
        var raidPlan = raid.RollDrops(1, 1, 1, _ => 6);
        Assert.Equal(new[] { 101011, 101011 }, raidPlan.PieceGeneratorIds);
        Assert.All(raidPlan.PieceGeneratorIds, generator =>
        {
            var piece = raid.CreatePiece(generator, _ => 0, useCompatibleProfile: true);
            Assert.Equal(101, piece.ElementId);
            Assert.Equal(1, piece.Rarity);
            Assert.Equal(3, piece.Cost);
            Assert.Equal(120, piece.EffectSize);
            Assert.Equal(360, piece.EffectValue);
            Assert.False(piece.HasOfficialProfile);
        });

        var totalWarPlan = totalWar.RollDrops(12, 1, RecoveredTotalWarCatalog.NormalDropType, _ => 0);
        var totalWarPiece = totalWar.CreatePiece(Assert.Single(totalWarPlan.PieceGeneratorIds), _ => 0, raid);
        Assert.Equal(201011, totalWarPiece.GeneratorId);
        Assert.Equal(101, totalWarPiece.ElementId);
        Assert.Equal(1, totalWarPiece.Rarity);
        Assert.Equal(3, totalWarPiece.Cost);
        Assert.Equal(110001, totalWarPiece.EffectId);
        Assert.Equal(360, totalWarPiece.EffectValue);
        Assert.False(totalWarPiece.HasOfficialProfile);
    }

    [Fact]
    public void CompatibilityRejectsAnInvalidChooserAndCannotReuseSkillLevelsAsStatStrength()
    {
        var root = LoadRoot(RecoveredRaidCatalog.FileName);
        var effects = root["piece_effects"]!.AsArray().OfType<JsonObject>().ToDictionary(row => Number(row, "id"));
        var skillRows = root["piece_fixed_generators"]!.AsArray().OfType<JsonObject>().Where(row =>
            Number(effects[Number(row, "raid_piece_effect_id")], "effect_type") == 31).ToArray();
        var resolver = CompatiblePieceProfileResolver.FromRaid(skillRows, effects);
        Assert.False(resolver.TryResolve(1, _ => 0, out _));
        Assert.False(resolver.TryResolve(5, _ => 0, out _));

        var raid = new RecoveredRaidCatalog(root);
        Assert.Throws<InvalidOperationException>(() => raid.CreatePiece(101011, bound => bound, true));
        Assert.Throws<InvalidOperationException>(() => raid.CreatePiece(101011, _ => -1, true));
    }

    private static int Number(JsonObject row, string key) => int.Parse(row[key]!.GetValue<string>());

    private static JsonObject LoadRoot(string name)
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory(),
                     Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH") })
        {
            if (string.IsNullOrWhiteSpace(start)) continue;
            for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, "src", "LostFlag.Server", "Content", name);
                if (File.Exists(path)) return JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            }
        }

        throw new DirectoryNotFoundException("Could not locate the recovered piece snapshot.");
    }
}
