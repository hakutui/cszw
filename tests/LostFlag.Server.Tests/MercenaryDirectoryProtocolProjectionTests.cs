using System.Globalization;
using System.Text.Json.Nodes;
using LostFlag.Server.Application;
using LostFlag.Server.Storage;
using Xunit;

namespace LostFlag.Server.Tests;

public sealed class MercenaryDirectoryProtocolProjectionTests
{
    [Fact]
    public void BuildInfoProjectsOnlyNativeInfoFieldsAndActualSnapshotState()
    {
        var fixture = CreateFixture();

        var info = MercenaryDirectoryProtocolProjection.BuildInfo(fixture.Support, 9_001);

        AssertKeys(info,
        [
            "total_power", "unit_id", "level", "unit_rank", "promotion_level",
            "is_view_promotion", "skill_level_sum", "skill_max_step", "synonym_max_hp",
            "synonym_attack", "equipments", "skills", "synonyms"
        ]);
        Assert.All(info.Where(property => property.Key is not "equipments" and not "skills" and not "synonyms"),
            property => AssertString(property.Value));
        Assert.Equal("9001", info["total_power"]!.GetValue<string>());
        Assert.Equal("201", info["unit_id"]!.GetValue<string>());
        Assert.Equal("72", info["level"]!.GetValue<string>());
        Assert.Equal("4", info["unit_rank"]!.GetValue<string>());
        Assert.Equal("15", info["promotion_level"]!.GetValue<string>());
        Assert.Equal("1", info["is_view_promotion"]!.GetValue<string>());
        Assert.Equal("16", info["skill_level_sum"]!.GetValue<string>());
        Assert.Equal("8", info["skill_max_step"]!.GetValue<string>());
        Assert.Equal("123", info["synonym_max_hp"]!.GetValue<string>());
        Assert.Equal("45", info["synonym_attack"]!.GetValue<string>());
        Assert.Empty(info["synonyms"]!.AsArray());

        var skills = info["skills"]!.AsArray();
        Assert.Equal(["1", "2", "3"], skills.Select(skill => skill!["slot"]!.GetValue<string>()));
        Assert.Equal(["400020101", "100020101", TestCatalogLookup.RankPassive(201).ToString()],
            skills.Select(skill => skill!["skill_id"]!.GetValue<string>()));
        Assert.Equal(["5", "7", "9"], skills.Select(skill => skill!["skill_level"]!.GetValue<string>()));
        Assert.All(skills, skill =>
        {
            AssertKeys(skill!.AsObject(), ["slot", "skill_id", "skill_level"]);
            Assert.All(skill.AsObject(), property => AssertString(property.Value));
        });

        var equipments = info["equipments"]!.AsArray();
        Assert.Equal(["1", "2", "3", "4"], equipments.Select(equipment => equipment!["slot"]!.GetValue<string>()));
        Assert.Equal(["0", "11002", "0", "11004"], equipments.Select(equipment => equipment!["equipment_id"]!.GetValue<string>()));
        Assert.All(equipments, equipment =>
        {
            var projectedEquipment = equipment!.AsObject();
            AssertKeys(projectedEquipment,
                ["slot", "equipment_id", "level", "extended_count", "additional_parameters", "skills"]);
            Assert.All(projectedEquipment.Where(property => property.Key is not "additional_parameters" and not "skills"),
                property => AssertString(property.Value));
            AssertKeys(projectedEquipment["additional_parameters"]!.AsObject(), ["max_hp", "attack"]);
            Assert.All(projectedEquipment["additional_parameters"]!.AsObject(),
                property => AssertString(property.Value));
            Assert.Empty(projectedEquipment["skills"]!.AsArray());
        });
        var lockedGear = equipments[3]!.AsObject();
        Assert.Equal("11004", lockedGear["equipment_id"]!.GetValue<string>());
        Assert.Equal("6", lockedGear["level"]!.GetValue<string>());
        Assert.Equal("4", lockedGear["extended_count"]!.GetValue<string>());
        AssertKeys(lockedGear["additional_parameters"]!.AsObject(), ["max_hp", "attack"]);
        Assert.Equal("0", lockedGear["additional_parameters"]!["max_hp"]!.GetValue<string>());
        Assert.Equal("0", lockedGear["additional_parameters"]!["attack"]!.GetValue<string>());
        Assert.Empty(lockedGear["skills"]!.AsArray());
        Assert.False(info.ToJsonString().Contains("auth_id", StringComparison.Ordinal));
        Assert.False(info.ToJsonString().Contains("exp", StringComparison.Ordinal));
        Assert.False(info.ToJsonString().Contains("status", StringComparison.Ordinal));
        Assert.False(info.ToJsonString().Contains("got_date", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildInfoPreservesNativeEmptyAndSecondMirrorPositions()
    {
        foreach (var mirrors in new IReadOnlyList<MercenaryEquipmentSnapshot>[]
                 { [], [new(2, Equipment(EquipmentId: 11002))] })
        {
            var info = MercenaryDirectoryProtocolProjection.BuildInfo(CreateFixture(equipments: mirrors).Support, 1);
            var rows = info["equipments"]!.AsArray();
            Assert.Equal(2, rows.Count);
            Assert.Equal("0", rows[0]!["equipment_id"]!.GetValue<string>());
            Assert.Equal(mirrors.Count == 0 ? "0" : "11002", rows[1]!["equipment_id"]!.GetValue<string>());
            foreach (var empty in rows.Where(row => row!["equipment_id"]!.GetValue<string>() == "0"))
            {
                Assert.Equal("0", empty!["level"]!.GetValue<string>());
                Assert.Equal("0", empty["extended_count"]!.GetValue<string>());
                Assert.Empty(empty["skills"]!.AsArray());
            }
            Assert.Equal(mirrors.Count, rows.Count(row => row!["equipment_id"]!.GetValue<string>() != "0"));
        }
    }

    [Theory]
    [InlineData(122, 1, 4)]
    [InlineData(122, 5, 4)]
    [InlineData(8906, 5, 4)]
    [InlineData(8907, 5, 4)]
    [InlineData(201, 1, 2)]
    [InlineData(201, 5, 2)]
    public void BuildInfoIncludesEveryNativeMirrorPositionIncludingEmptyExtraSlots(
        int unitId, int unitRank, int expectedSlots)
    {
        // Native UserFriendMercenaryData.Init uses the unit's maximum slot
        // count, independent of rank. Missing trailing rows use a different
        // constructor that leaves UserEquipmentData._masterData uninitialized.
        for (var mask = 0; mask < 1 << expectedSlots; mask++)
        {
            var mirrors = Enumerable.Range(1, expectedSlots)
                .Where(slot => (mask & (1 << (slot - 1))) != 0)
                .Select(slot => new MercenaryEquipmentSnapshot(slot,
                    Equipment(AuthId: 54021 + slot, EquipmentId: 31049 + slot,
                        Level: slot, ExtendedCount: slot - 1)))
                .Reverse().ToArray();
            var fixture = CreateFixture(skills: [], equipments: mirrors);
            var support = fixture.Support with
            {
                Unit = fixture.Support.Unit with { UnitId = unitId, UnitRank = unitRank }
            };
            var before = mirrors.ToArray();

            var info = MercenaryDirectoryProtocolProjection.BuildInfo(support, 6900);
            var rows = info["equipments"]!.AsArray();

            Assert.Equal(expectedSlots, rows.Count);
            Assert.Equal(before, mirrors);
            Assert.Equal("6900", info["total_power"]!.GetValue<string>());
            for (var slot = 1; slot <= expectedSlots; slot++)
            {
                var gear = mirrors.SingleOrDefault(item => item.Slot == slot)?.Equipment;
                var row = rows[slot - 1]!.AsObject();
                Assert.Equal(slot.ToString(CultureInfo.InvariantCulture), row["slot"]!.GetValue<string>());
                Assert.Equal((gear?.EquipmentId ?? 0).ToString(CultureInfo.InvariantCulture), row["equipment_id"]!.GetValue<string>());
                Assert.Equal((gear?.Level ?? 0).ToString(CultureInfo.InvariantCulture), row["level"]!.GetValue<string>());
                Assert.Equal((gear?.ExtendedCount ?? 0).ToString(CultureInfo.InvariantCulture), row["extended_count"]!.GetValue<string>());
                Assert.Equal("0", row["additional_parameters"]!["max_hp"]!.GetValue<string>());
                Assert.Equal("0", row["additional_parameters"]!["attack"]!.GetValue<string>());
                Assert.Empty(row["skills"]!.AsArray());
            }
        }
    }

    [Fact]
    public void BuildInfoDoesNotMutateSourceListsAndReturnsIndependentJson()
    {
        var fixture = CreateFixture();

        var first = MercenaryDirectoryProtocolProjection.BuildInfo(fixture.Support, 9_001);
        first["skills"]![0]!["skill_level"] = "changed";
        first["equipments"]![0]!["level"] = "changed";
        var second = MercenaryDirectoryProtocolProjection.BuildInfo(fixture.Support, 9_001);

        Assert.Equal([3, 1, 2], fixture.Skills.Select(skill => skill.SkillSlot));
        Assert.Equal([4, 2], fixture.Equipments.Select(equipment => equipment.Slot));
        Assert.Equal("5", second["skills"]![0]!["skill_level"]!.GetValue<string>());
        Assert.Equal("3", second["equipments"]![1]!["level"]!.GetValue<string>());
    }

    [Theory]
    [MemberData(nameof(MalformedSkills))]
    public void BuildInfoRejectsMalformedSkills(IReadOnlyList<PlayerUnitSkillRecord> skills)
    {
        Assert.Throws<ArgumentException>(
            () => MercenaryDirectoryProtocolProjection.BuildInfo(CreateFixture(skills: skills).Support, 1));
    }

    [Theory]
    [MemberData(nameof(MalformedEquipments))]
    public void BuildInfoRejectsMalformedEquipment(object value)
    {
        var equipments = Assert.IsAssignableFrom<IReadOnlyList<MercenaryEquipmentSnapshot>>(value);
        Assert.Throws<ArgumentException>(
            () => MercenaryDirectoryProtocolProjection.BuildInfo(CreateFixture(equipments: equipments).Support, 1));
    }

    [Fact]
    public void BuildInfoRejectsZeroPowerAndUsesInvariantNumericStrings()
    {
        var previousCulture = CultureInfo.CurrentCulture;
        var previousUiCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("fr-FR");

            var info = MercenaryDirectoryProtocolProjection.BuildInfo(CreateFixture().Support, 9_001);

            Assert.Equal("9001", info["total_power"]!.GetValue<string>());
            Assert.Equal("123", info["synonym_max_hp"]!.GetValue<string>());
            Assert.Equal("11002", info["equipments"]![1]!["equipment_id"]!.GetValue<string>());
            Assert.Throws<ArgumentNullException>(
                () => MercenaryDirectoryProtocolProjection.BuildInfo(null!, 1));
            Assert.Throws<ArgumentException>(
                () => MercenaryDirectoryProtocolProjection.BuildInfo(CreateFixture().Support, 0));
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
            CultureInfo.CurrentUICulture = previousUiCulture;
        }
    }

    [Fact]
    public void BuildInfoChecksPassiveSkillLevelSum()
    {
        var skills = new[]
        {
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.BasePassiveSlot, 100020101, int.MaxValue),
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.RankPassiveSlot, TestCatalogLookup.RankPassive(201), 1)
        };

        Assert.Throws<OverflowException>(
            () => MercenaryDirectoryProtocolProjection.BuildInfo(CreateFixture(skills: skills).Support, 1));
    }

    public static IEnumerable<object[]> MalformedSkills() =>
    [
        new object[] { new[] { new PlayerUnitSkillRecord(202, UnitSkillLevelUpCatalog.LearningType,
            UnitSkillLevelUpCatalog.ActiveSlot, 400020101, 1) } },
        new object[] { new[] { new PlayerUnitSkillRecord(201, 1,
            UnitSkillLevelUpCatalog.ActiveSlot, 400020101, 1) } },
        new object[] { new[] { new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
            4, 400020101, 1) } },
        new object[] { new[] { new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
            UnitSkillLevelUpCatalog.ActiveSlot, 0, 1) } },
        new object[] { new[] { new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
            UnitSkillLevelUpCatalog.ActiveSlot, 400020101, 0) } },
        new object[] { new[]
        {
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.ActiveSlot, 400020101, 1),
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.ActiveSlot, 400020199, 2)
        } }
    ];

    public static IEnumerable<object[]> MalformedEquipments() =>
    [
        new object[] { new[] { new MercenaryEquipmentSnapshot(0, Equipment()) } },
        new object[] { new[] { new MercenaryEquipmentSnapshot(1, Equipment(EquipmentId: 0)) } },
        new object[] { new[] { new MercenaryEquipmentSnapshot(1, Equipment(Level: 0)) } },
        new object[] { new[] { new MercenaryEquipmentSnapshot(1, Equipment(ExtendedCount: -1)) } },
        new object[] { new[]
        {
            new MercenaryEquipmentSnapshot(1, Equipment()),
            new MercenaryEquipmentSnapshot(1, Equipment(EquipmentId: 11002))
        } }
    ];

    private static Fixture CreateFixture(
        IReadOnlyList<PlayerUnitSkillRecord>? skills = null,
        IReadOnlyList<MercenaryEquipmentSnapshot>? equipments = null)
    {
        var persistedSkills = skills?.ToList() ??
        [
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.RankPassiveSlot, TestCatalogLookup.RankPassive(201), 9),
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.ActiveSlot, 400020101, 5),
            new PlayerUnitSkillRecord(201, UnitSkillLevelUpCatalog.LearningType,
                UnitSkillLevelUpCatalog.BasePassiveSlot, 100020101, 7)
        ];
        var persistedEquipments = equipments?.ToList() ??
        [
            new MercenaryEquipmentSnapshot(4, Equipment(AuthId: 444, EquipmentId: 11004,
                Status: 1, Level: 6, Exp: 99, ExtendedCount: 4)),
            new MercenaryEquipmentSnapshot(2, Equipment(AuthId: 222, EquipmentId: 11002,
                Status: 0, Level: 3, Exp: 55, ExtendedCount: 1))
        ];
        var unit = new PlayerUnitRecord(
            UnitId: 201,
            GotAt: DateTimeOffset.UnixEpoch,
            Level: 72,
            Exp: 4_321,
            PromotionLevel: 15,
            UnitRank: 4,
            SkillMaxStep: 8,
            IsViewPromotion: true,
            SynonymMaxHp: 123,
            SynonymAttack: 45);
        return new Fixture(
            new MercenaryUnitSnapshot(31, 2, 48, unit, persistedSkills, persistedEquipments),
            persistedSkills,
            persistedEquipments);
    }

    private static PlayerEquipmentRecord Equipment(
        int AuthId = 1,
        int EquipmentId = 11001,
        int Status = 0,
        int Level = 1,
        int Exp = 0,
        int ExtendedCount = 0) =>
        new(AuthId, EquipmentId, Status, Level, Exp, ExtendedCount, DateTimeOffset.UnixEpoch);

    private static void AssertKeys(JsonObject value, IReadOnlyList<string> expected) =>
        Assert.Equal(expected.Order(), value.Select(property => property.Key).Order());

    private static void AssertString(JsonNode? value) =>
        Assert.IsAssignableFrom<JsonValue>(value).GetValue<string>();

    private sealed record Fixture(
        MercenaryUnitSnapshot Support,
        List<PlayerUnitSkillRecord> Skills,
        List<MercenaryEquipmentSnapshot> Equipments);
}
