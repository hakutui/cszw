using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Configuration;
using LostFlag.Server.Resources;
using LostFlag.Server.Storage;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class EquipmentProtocolProjectionTests
{
    private static readonly IHostEnvironment Environment = new CatalogEnvironment();
    private static readonly EquipmentCatalogService Catalog = new(Environment,
        new ResourceCatalog(Environment, Options.Create(new ResourceCatalogOptions()),
            NullLogger<ResourceCatalog>.Instance));
    private static readonly EquipmentProgressionCatalog Progression =
        EquipmentProgressionCatalog.LoadFromContentRoot(Environment.ContentRootPath);
    private static readonly EquipmentProtocolProjection Projection = new(Catalog, Progression);

    [Theory]
    [InlineData(11001, 1, 1274, 54)]
    [InlineData(21001, 25, 10800, 119)]
    [InlineData(31001, 1, 7456, 186)]
    [InlineData(31001, 25, 13600, 339)]
    [InlineData(31001, 50, 20000, 500)]
    [InlineData(31001, 51, 20256, 506)]
    [InlineData(31001, 100, 32800, 819)]
    [InlineData(31001, 250, 71200, 1780)]
    [InlineData(31379, 50, 25000, 0)]
    [InlineData(31381, 50, 0, 2500)]
    public void MirrorParametersMatchNativeFloat32Growth(int id, int level, int hp, int attack)
    {
        var owned = new PlayerEquipmentRecord(17, id, 0, level, 0, 0, DateTimeOffset.UnixEpoch);
        var row = Projection.Build(owned);
        Assert.Equal(hp.ToString(CultureInfo.InvariantCulture), row["additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal(attack.ToString(CultureInfo.InvariantCulture), row["additional_parameters"]!["attack"]!.GetValue<string>());
        Assert.Equal("0", row["equipment_additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal("0", row["equipment_additional_parameters"]!["attack"]!.GetValue<string>());
        var warehouse = Assert.Single(Projection.BuildWarehouse(42, 1, [owned]));
        var delta = Assert.Single(Projection.BuildDelta(owned, []));
        Assert.True(JsonNode.DeepEquals(row["additional_parameters"], warehouse!["additional_parameters"]));
        Assert.True(JsonNode.DeepEquals(row["additional_parameters"], delta!["additional_parameters"]));
    }

    [Fact]
    public void NativeAutomaticFormationRanksActualMirrorStrengthAfterEnhancement()
    {
        var weak = new PlayerEquipmentRecord(1, 11001, 0, 1, 0, 0, DateTimeOffset.UnixEpoch);
        var strong = new PlayerEquipmentRecord(900, 31001, 0, 50, 0, 4, DateTimeOffset.UnixEpoch);
        static int NativeCombat(JsonNode row)
        {
            var parameters = row["additional_parameters"]!;
            return int.Parse(parameters["attack"]!.GetValue<string>(), CultureInfo.InvariantCulture) +
                (int)MathF.Floor(int.Parse(parameters["max_hp"]!.GetValue<string>(), CultureInfo.InvariantCulture) * 0.1f);
        }
        var inventory = Projection.Build([strong, weak]);
        Assert.Equal("1", inventory[0]!["auth_id"]!.GetValue<string>());
        Assert.Equal("900", inventory.OrderByDescending(row => NativeCombat(row!)).First()!["auth_id"]!.GetValue<string>());
        var before = NativeCombat(Projection.Build(strong with { Level = 1 }));
        var refreshed = Assert.Single(Projection.BuildDelta(strong, []));
        Assert.True(NativeCombat(refreshed!) > before);
        foreach (var mirror in Progression.Equipments)
        {
            var row = Projection.Build(weak with { EquipmentId = mirror.EquipmentId });
            Assert.True(NativeCombat(row) > 0, $"Mirror {mirror.EquipmentId} has no sort strength.");
        }
    }

    [Fact]
    public void EveryOrdinaryMirrorDisplaysMasterTraitsAtItsActualBreakthroughLevels()
    {
        var projection = Projection;
        var catalog = Catalog;
        var progression = Progression;
        foreach (var equipment in progression.Equipments)
        {
            var ids = catalog.FindBattleMasterItem(equipment.EquipmentId)!.SkillIds;
            Assert.InRange(ids.Count, 1, 2);
            foreach (var step in progression.ExtendSteps.Where(step => step.Rarity == equipment.Rarity))
            {
                var owned = new PlayerEquipmentRecord(1, equipment.EquipmentId, 0, 1, 0,
                    step.ExtendedCount, DateTimeOffset.UnixEpoch);
                var row = projection.Build(owned);
                var skills = row["skills"]!.AsArray();
                Assert.Equal(ids.Count, skills.Count);
                for (var index = 0; index < ids.Count; index++)
                {
                    Assert.Equal((index + 1).ToString(CultureInfo.InvariantCulture),
                        skills[index]!["slot"]!.GetValue<string>());
                    Assert.Equal(ids[index].ToString(CultureInfo.InvariantCulture),
                        skills[index]!["skill_id"]!.GetValue<string>());
                    Assert.Equal((index == 0 ? step.SkillLevel1 : step.SkillLevel2)
                        .ToString(CultureInfo.InvariantCulture), skills[index]!["skill_level"]!.GetValue<string>());
                }
                Assert.Equal("1", row["level"]!.GetValue<string>());
                Assert.Equal(step.ExtendedCount.ToString(CultureInfo.InvariantCulture),
                    row["extended_count"]!.GetValue<string>());
                var warehouse = Assert.Single(projection.BuildWarehouse(42, 1, [owned]));
                Assert.True(JsonNode.DeepEquals(skills, warehouse!["skills"]));
            }
        }
    }

    [Fact]
    public void LockedTraitKeepsItsMasterIdAndDoesNotBypassBreakthroughValidation()
    {
        var projection = Projection;
        var equipment = new PlayerEquipmentRecord(1, 21001, 0, 1, 0, 0, DateTimeOffset.UnixEpoch);
        var skills = projection.Build(equipment)["skills"]!.AsArray();
        Assert.Equal("302100102", skills[1]!["skill_id"]!.GetValue<string>());
        Assert.Equal("0", skills[1]!["skill_level"]!.GetValue<string>());
        Assert.Equal("0", projection.Build(equipment)["extended_count"]!.GetValue<string>());
        Assert.Throws<InvalidOperationException>(() => projection.Build(equipment with { ExtendedCount = 6 }));
        Assert.Empty(projection.Build(equipment with { EquipmentId = 12001 })["skills"]!.AsArray());
    }

    [Fact]
    public void ReportedMirror31018DisplaysBothUnlockedTraits()
    {
        var row = Projection.Build(new PlayerEquipmentRecord(1, 31018, 0, 1, 0, 0,
            DateTimeOffset.UnixEpoch));
        var skills = row["skills"]!.AsArray();
        Assert.Equal(2, skills.Count);
        Assert.Equal("33101801", skills[0]!["skill_id"]!.GetValue<string>());
        Assert.Equal("33101802", skills[1]!["skill_id"]!.GetValue<string>());
        Assert.All(skills, skill => Assert.Equal("1", skill!["skill_level"]!.GetValue<string>()));
    }

    [Fact]
    public void MaximumEnhancementDeltaWithTraitSlotsFitsTheFrozenResponseBound()
    {
        var projection = Projection;
        var target = new PlayerEquipmentRecord(int.MaxValue, 31001, 0, 250, int.MaxValue, 5,
            DateTimeOffset.UnixEpoch);
        var removed = Enumerable.Range(1, PlayerEquipmentBatchLimits.MaximumInstances)
            .Select(index => target with { AuthId = int.MaxValue - index }).ToArray();
        var response = new JsonObject
        {
            ["user_equipments"] = projection.BuildDelta(target, removed),
            ["user_ornaments"] = new JsonArray(),
            ["user_growth_equipments"] = PlayerGrowthEquipmentProtocolProjection.Build(
                new[] { 12001, 22001, 32001, 13001, 23001, 33001 }
                    .Select(id => new PlayerGrowthEquipmentRecord(id, int.MaxValue)).ToArray())
        };
        Assert.Equal(501, response["user_equipments"]!.AsArray().Count);
        Assert.InRange(response.ToJsonString().Length, 1, 262144);
        EquipmentProtocolAssertions.AssertDeleted(response, removed.Select(item => item.AuthId));
    }

    private sealed class CatalogEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "LostFlag.Server";
        public string ContentRootPath { get; set; } = FindContentRoot();
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        private static string FindContentRoot()
        {
            var configured = System.Environment.GetEnvironmentVariable("LOSTFLAG_TEST_REPOSITORY_PATH");
            for (var directory = new DirectoryInfo(configured ?? AppContext.BaseDirectory);
                 directory is not null; directory = directory.Parent)
            {
                var path = Path.Combine(directory.FullName, "src", "LostFlag.Server");
                if (File.Exists(Path.Combine(path, "Content", EquipmentProgressionCatalog.FileName)))
                    return path;
            }
            throw new DirectoryNotFoundException("Could not locate equipment content.");
        }
    }
}
